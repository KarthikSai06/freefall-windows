using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Contracts;

namespace Freefall.SystemServices;

/// <summary>
/// Captures microphone audio via winmm.dll for 20 Hz RMS + adaptive noise floor VAD,
/// and runs continuous dictation via Windows SAPI COM (SAPI.SpInprocRecognizer + _ISpeechRecoContextEvents)
/// with partial hypotheses, pause-to-commit VAD, voice hold, and 50-57s task rotation.
/// </summary>
public sealed class SpeechListener : ISpeechListening, IDisposable
{
    public const double MinimumCommitPauseSeconds = 0.25;
    public const double VoiceHoldWindowSeconds = 0.25;
    public const double MaxCommitHoldSeconds = 1.2;
    public const double VoiceMargin = 0.15;
    public const double LevelIntervalSeconds = 0.05;
    public const double RotationAfterSeconds = 50.0;
    public const double ForcedRotationAfterSeconds = 57.0;

    private readonly AppSettings _settings;
    private readonly SynchronizationContext? _uiContext;

    private bool _isListening;
    private int _startToken;
    private int _generation;
    private bool _disposed;

    // Audio level / VAD state (locked by _audioLock; never hold _audioLock across waveInStop/Reset/Close)
    private readonly object _audioLock = new();
    private nint _hWaveIn;
    private volatile bool _waveStopping;
    private Win32WaveNative.WaveInProc? _waveProc;
    private readonly List<WaveBufferSlot> _waveBuffers = new();
    private double _noiseFloor = 0.15;
    private float _smoothedLevel;
    private long _lastVoiceTick;
    private long _lastLevelDispatchTick;

    // SAPI COM state (dedicated STA thread so COM events pump reliably even during non-UI scenarios)
    private Thread? _sapiThread;
    private int _sapiThreadId;
    private CancellationTokenSource? _sessionCts;

    // Transcript state (UI thread / _transcriptLock)
    private readonly object _transcriptLock = new();
    private string _carriedText = "";
    private string _taskText = "";
    private string _lastNormalizedText = "";
    private CancellationTokenSource? _commitCts;
    private long _taskStartedTick;
    private string? _lastCommittedTrimmed;

    public bool IsListening => _isListening;
    public Action<string>? OnPartial { get; set; }
    public Action<string>? OnUtterance { get; set; }
    public Action<float>? OnLevel { get; set; }
    public Action<string>? OnError { get; set; }

    public SpeechListener(AppSettings settings)
    {
        _settings = settings;
        _uiContext = SynchronizationContext.Current;
    }

    public Task StartAsync()
    {
        if (_disposed || _isListening) return Task.CompletedTask;

        if (Win32Native.waveInGetNumDevs() == 0)
            throw new InvalidOperationException("No microphone input device is available.");

        int token = ++_startToken;
        _generation++;
        _isListening = true;
        _sessionCts = new CancellationTokenSource();

        lock (_transcriptLock)
        {
            _carriedText = "";
            _taskText = "";
            _lastNormalizedText = "";
            _lastCommittedTrimmed = null;
        }

        try
        {
            StartWaveInMeter();
            StartSapiLoop(_generation, token);
        }
        catch
        {
            Stop();
            throw;
        }

        return Task.CompletedTask;
    }

    public void Stop()
    {
        _startToken++;
        _generation++;
        if (!_isListening && _hWaveIn == nint.Zero && _sapiThread is null)
            return;

        _isListening = false;
        CancelCommitTimer();

        try { _sessionCts?.Cancel(); } catch { }
        if (_sapiThreadId != 0)
        {
            Win32WaveNative.PostThreadMessageW((uint)_sapiThreadId, Win32WaveNative.WM_QUIT, nint.Zero, nint.Zero);
        }

        StopWaveInMeter();

        lock (_transcriptLock)
        {
            _carriedText = "";
            _taskText = "";
            _lastNormalizedText = "";
        }

        DispatchToUI(() =>
        {
            OnLevel?.Invoke(0f);
            OnPartial?.Invoke("");
        });
    }

    public void StopAndCommit()
    {
        string pending;
        lock (_transcriptLock)
        {
            pending = UncommittedTextUnsafe.Trim();
        }
        Stop();
        if (pending.Length > 0)
        {
            DispatchToUI(() => OnUtterance?.Invoke(pending));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _sessionCts?.Dispose();
    }

    private string UncommittedTextUnsafe
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_carriedText)) return _taskText.Trim();
            if (string.IsNullOrWhiteSpace(_taskText)) return _carriedText.Trim();
            return $"{_carriedText.Trim()} {_taskText.Trim()}";
        }
    }

    private void StartWaveInMeter()
    {
        lock (_audioLock)
        {
            if (_hWaveIn != nint.Zero) return;
            _waveStopping = false;
            _noiseFloor = 0.15;
            _smoothedLevel = 0f;
            _lastVoiceTick = 0;
            _lastLevelDispatchTick = 0;

            var format = new Win32WaveNative.WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = 1,
                nSamplesPerSec = 16000,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = 32000,
                cbSize = 0
            };

            _waveProc = WaveInCallback;
            int mmr = Win32WaveNative.waveInOpen(
                out nint hWave,
                Win32WaveNative.WAVE_MAPPER,
                ref format,
                _waveProc,
                nint.Zero,
                Win32WaveNative.CALLBACK_FUNCTION);

            if (mmr != 0 || hWave == nint.Zero)
                throw new InvalidOperationException("Microphone input could not be opened. Check Windows microphone privacy settings.");

            _hWaveIn = hWave;
            const int bufferBytes = 1600; // 800 samples @ 16kHz = 50 ms (~20 Hz)
            for (int i = 0; i < 4; i++)
            {
                var slot = new WaveBufferSlot(bufferBytes);
                Win32WaveNative.waveInPrepareHeader(_hWaveIn, slot.HeaderPtr, Marshal.SizeOf<Win32WaveNative.WAVEHDR>());
                Win32WaveNative.waveInAddBuffer(_hWaveIn, slot.HeaderPtr, Marshal.SizeOf<Win32WaveNative.WAVEHDR>());
                _waveBuffers.Add(slot);
            }

            Win32WaveNative.waveInStart(_hWaveIn);
        }
    }

    private void StopWaveInMeter()
    {
        nint h;
        List<WaveBufferSlot> slots;
        Win32WaveNative.WaveInProc? keptProc;

        lock (_audioLock)
        {
            _waveStopping = true;
            h = _hWaveIn;
            _hWaveIn = nint.Zero;
            slots = new List<WaveBufferSlot>(_waveBuffers);
            _waveBuffers.Clear();
            keptProc = _waveProc;
        }

        // Release _audioLock BEFORE calling waveInStop/Reset/Close because WinMM synchronously
        // waits on the WaveInCallback thread, which itself acquires _audioLock.
        if (h != nint.Zero)
        {
            try { Win32WaveNative.waveInStop(h); } catch { }
            try { Win32WaveNative.waveInReset(h); } catch { }
            foreach (var slot in slots)
            {
                try { Win32WaveNative.waveInUnprepareHeader(h, slot.HeaderPtr, Marshal.SizeOf<Win32WaveNative.WAVEHDR>()); } catch { }
                slot.Dispose();
            }
            try { Win32WaveNative.waveInClose(h); } catch { }
        }

        GC.KeepAlive(keptProc);
        lock (_audioLock)
        {
            if (_hWaveIn == nint.Zero)
                _waveProc = null;
        }
    }

    private void WaveInCallback(nint hwi, uint uMsg, nint dwInstance, nint dwParam1, nint dwParam2)
    {
        if (_waveStopping || uMsg != Win32WaveNative.WIM_DATA || dwParam1 == nint.Zero) return;

        var hdr = Marshal.PtrToStructure<Win32WaveNative.WAVEHDR>(dwParam1);
        int recorded = (int)hdr.dwBytesRecorded;
        if (recorded >= 2 && hdr.lpData != nint.Zero)
        {
            int samples = recorded / 2;
            double sumSq = 0;
            for (int i = 0; i < samples; i++)
            {
                short s = Marshal.ReadInt16(hdr.lpData, i * 2);
                double norm = s / 32768.0;
                sumSq += norm * norm;
            }
            double rms = Math.Sqrt(sumSq / samples);
            double dbfs = rms > 1e-9 ? 20.0 * Math.Log10(rms) : -100.0;
            double raw = Math.Clamp((dbfs + 50.0) / 50.0, 0.0, 1.0);

            long now = Stopwatch.GetTimestamp();
            float? emitLevel = null;

            lock (_audioLock)
            {
                if (_waveStopping || _hWaveIn == nint.Zero) return;
                if (raw < _noiseFloor) _noiseFloor = raw;
                else _noiseFloor += (raw - _noiseFloor) * 0.01;

                if (raw > _noiseFloor + VoiceMargin)
                    _lastVoiceTick = now;

                float target = (float)raw;
                _smoothedLevel = target >= _smoothedLevel
                    ? _smoothedLevel * 0.4f + target * 0.6f
                    : _smoothedLevel * 0.75f + target * 0.25f;

                if (_lastLevelDispatchTick == 0 ||
                    Stopwatch.GetElapsedTime(_lastLevelDispatchTick, now).TotalSeconds >= 0.045)
                {
                    _lastLevelDispatchTick = now;
                    emitLevel = _smoothedLevel;
                }
            }

            if (emitLevel is { } lvl)
            {
                DispatchToUI(() => { if (_isListening) OnLevel?.Invoke(lvl); });
            }
        }

        lock (_audioLock)
        {
            if (!_waveStopping && _hWaveIn != nint.Zero && _isListening)
            {
                Win32WaveNative.waveInAddBuffer(_hWaveIn, dwParam1, Marshal.SizeOf<Win32WaveNative.WAVEHDR>());
            }
        }
    }

    private bool IsHearingSpeech()
    {
        lock (_audioLock)
        {
            if (_lastVoiceTick == 0) return false;
            return Stopwatch.GetElapsedTime(_lastVoiceTick).TotalSeconds <= VoiceHoldWindowSeconds;
        }
    }

    private void StartSapiLoop(int gen, int startToken)
    {
        var ct = _sessionCts?.Token ?? CancellationToken.None;
        _sapiThread = new Thread(() => RunSapiThread(gen, startToken, ct))
        {
            IsBackground = true,
            Name = "Freefall.SpeechListener.SAPI"
        };
        _sapiThread.SetApartmentState(ApartmentState.STA);
        _sapiThread.Start();
    }

    private void RunSapiThread(int gen, int startToken, CancellationToken ct)
    {
        _sapiThreadId = (int)Win32WaveNative.GetCurrentThreadId();
        dynamic? recognizer = null;
        dynamic? context = null;
        dynamic? grammar = null;
        IConnectionPoint? connectionPoint = null;
        int cookie = 0;

        try
        {
            var recType = Type.GetTypeFromProgID("SAPI.SpInprocRecognizer");
            if (recType is null)
            {
                ReportFatalError(gen, "Windows Speech Recognition is unavailable on this machine.");
                return;
            }

            recognizer = Activator.CreateInstance(recType);
            if (recognizer is null)
            {
                ReportFatalError(gen, "Could not initialize Windows Speech Recognition.");
                return;
            }

            // Select matching recognizer engine by VoiceLocale if possible
            SelectRecognizerEngine(recognizer);

            dynamic inputs = recognizer.GetAudioInputs("", "");
            if ((int)inputs.Count == 0)
            {
                ReportFatalError(gen, "No microphone input device found for speech recognition.");
                return;
            }
            recognizer.AudioInput = inputs.Item(0);

            context = recognizer.CreateRecoContext();
            var sink = new SapiEventSink(
                onHypothesis: text => HandlePartial(gen, text),
                onRecognition: text => HandleFinalRecognition(gen, text));

            var cpc = (IConnectionPointContainer)context;
            Guid dispIid = new("7B8FCB42-0E9D-4F00-A048-7B04D6179D3D");
            cpc.FindConnectionPoint(ref dispIid, out connectionPoint);
            if (connectionPoint is not null) connectionPoint.Advise(sink, out cookie);

            grammar = context.CreateGrammar(1);
            grammar.DictationLoad("", 0);
            grammar.DictationSetState(1); // SGDSActive
            _taskStartedTick = Stopwatch.GetTimestamp();

            while (!ct.IsCancellationRequested && _isListening && gen == _generation)
            {
                while (Win32WaveNative.PeekMessageW(out var msg, nint.Zero, 0, 0, Win32WaveNative.PM_REMOVE))
                {
                    if (msg.message == Win32WaveNative.WM_QUIT) break;
                    Win32WaveNative.TranslateMessage(ref msg);
                    Win32WaveNative.DispatchMessageW(ref msg);
                }

                // ~50-57s rotation check so long dictation never hits engine buffers
                double age = Stopwatch.GetElapsedTime(_taskStartedTick).TotalSeconds;
                bool shouldRotate;
                lock (_transcriptLock)
                {
                    shouldRotate = age >= ForcedRotationAfterSeconds ||
                                   (age >= RotationAfterSeconds && string.IsNullOrWhiteSpace(UncommittedTextUnsafe) && !IsHearingSpeech());
                }

                if (shouldRotate && grammar is not null)
                {
                    lock (_transcriptLock)
                    {
                        _carriedText = UncommittedTextUnsafe;
                        _taskText = "";
                    }
                    grammar.DictationSetState(0);
                    grammar.DictationSetState(1);
                    _taskStartedTick = Stopwatch.GetTimestamp();
                }

                Win32WaveNative.MsgWaitForMultipleObjects(0, null, false, 100, Win32WaveNative.QS_ALLINPUT);
            }
        }
        catch (Exception ex)
        {
            if (_isListening && gen == _generation && startToken == _startToken)
            {
                ReportFatalError(gen, ex.Message);
            }
        }
        finally
        {
            _sapiThreadId = 0;
            try { grammar?.DictationSetState(0); } catch { }
            try { if (connectionPoint is not null && cookie != 0) connectionPoint.Unadvise(cookie); } catch { }
            ReleaseCom(grammar);
            ReleaseCom(connectionPoint);
            ReleaseCom(context);
            ReleaseCom(recognizer);
        }
    }

    private void SelectRecognizerEngine(dynamic recognizer)
    {
        string targetTag = string.IsNullOrWhiteSpace(_settings.VoiceLocale)
            ? CultureInfo.CurrentUICulture.Name
            : _settings.VoiceLocale.Replace('_', '-');

        try
        {
            int lcid = CultureInfo.GetCultureInfo(targetTag).LCID;
            string hex = lcid.ToString("X", CultureInfo.InvariantCulture);
            dynamic tokens = recognizer.GetRecognizers($"Language={hex}", "");
            if ((int)tokens.Count > 0)
            {
                recognizer.Recognizer = tokens.Item(0);
                return;
            }
            dynamic fallback = recognizer.GetRecognizers("Language=409", ""); // en-US fallback
            if ((int)fallback.Count > 0)
            {
                recognizer.Recognizer = fallback.Item(0);
            }
        }
        catch { }
    }

    private void HandlePartial(int gen, string hypothesis)
    {
        if (!_isListening || gen != _generation) return;
        UpdateTaskText(gen, hypothesis, isFinal: false);
    }

    private void HandleFinalRecognition(int gen, string text)
    {
        if (!_isListening || gen != _generation) return;
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return;

        // Deduplicate if pause-to-commit already committed the exact text right before SAPI emitted Final
        lock (_transcriptLock)
        {
            if (string.Equals(_lastCommittedTrimmed, trimmed, StringComparison.Ordinal))
            {
                _lastCommittedTrimmed = null;
                _taskText = "";
                return;
            }
        }
        UpdateTaskText(gen, trimmed, isFinal: true);
    }

    private void UpdateTaskText(int gen, string newTaskText, bool isFinal)
    {
        string full;
        bool normalizedChanged;
        lock (_transcriptLock)
        {
            _taskText = newTaskText.Trim();
            full = UncommittedTextUnsafe;
            string norm = NormalizeAlphaNumeric(full);
            normalizedChanged = norm != _lastNormalizedText;
            if (normalizedChanged)
                _lastNormalizedText = norm;
        }

        DispatchToUI(() => { if (_isListening && gen == _generation) OnPartial?.Invoke(full); });

        if (isFinal && !string.IsNullOrWhiteSpace(full))
        {
            ScheduleCommit(gen, immediate: false);
        }
        else if (normalizedChanged && !string.IsNullOrWhiteSpace(full))
        {
            ScheduleCommit(gen, immediate: false);
        }
    }

    private async void ScheduleCommit(int gen, bool immediate)
    {
        CancelCommitTimer();
        var cts = new CancellationTokenSource();
        _commitCts = cts;

        try
        {
            if (!immediate)
            {
                double delaySec = Math.Max(MinimumCommitPauseSeconds, _settings.VoiceCommitPause);
                await Task.Delay(TimeSpan.FromSeconds(delaySec), cts.Token);
            }

            long holdStart = Stopwatch.GetTimestamp();
            while (!cts.IsCancellationRequested && IsHearingSpeech() &&
                   Stopwatch.GetElapsedTime(holdStart).TotalSeconds < MaxCommitHoldSeconds)
            {
                await Task.Delay(80, cts.Token);
            }

            if (cts.IsCancellationRequested || !_isListening || gen != _generation) return;

            string textToCommit;
            lock (_transcriptLock)
            {
                textToCommit = UncommittedTextUnsafe.Trim();
                if (textToCommit.Length == 0) return;
                _lastCommittedTrimmed = _taskText.Trim();
                _carriedText = "";
                _taskText = "";
                _lastNormalizedText = "";
            }

            DispatchToUI(() =>
            {
                if (!_isListening || gen != _generation) return;
                OnPartial?.Invoke("");
                OnUtterance?.Invoke(textToCommit);
            });
        }
        catch (OperationCanceledException) { }
    }

    private void CancelCommitTimer()
    {
        try { _commitCts?.Cancel(); } catch { }
        _commitCts?.Dispose();
        _commitCts = null;
    }

    private void ReportFatalError(int gen, string message)
    {
        DispatchToUI(() =>
        {
            if (gen != _generation) return;
            Stop();
            OnError?.Invoke(message);
        });
    }

    private void DispatchToUI(Action action) => UiThreadDispatch.Run(_uiContext, action);

    private static string NormalizeAlphaNumeric(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class SapiEventSink : Win32WaveNative.ISpeechRecoContextEventsDisp
    {
        private readonly Action<string> _onHypothesis;
        private readonly Action<string> _onRecognition;

        public SapiEventSink(Action<string> onHypothesis, Action<string> onRecognition)
        {
            _onHypothesis = onHypothesis;
            _onRecognition = onRecognition;
        }

        public void Hypothesis(int streamNumber, object streamPosition, object result)
        {
            try
            {
                dynamic res = result;
                string text = res.PhraseInfo.GetText(0, -1, true);
                if (!string.IsNullOrEmpty(text)) _onHypothesis(text);
            }
            catch { }
        }

        public void Recognition(int streamNumber, object streamPosition, int recognitionType, object result)
        {
            try
            {
                dynamic res = result;
                string text = res.PhraseInfo.GetText(0, -1, true);
                if (!string.IsNullOrEmpty(text)) _onRecognition(text);
            }
            catch { }
        }
    }

    private sealed class WaveBufferSlot : IDisposable
    {
        private readonly GCHandle _dataHandle;
        private readonly GCHandle _hdrHandle;
        public nint HeaderPtr { get; }

        public WaveBufferSlot(int size)
        {
            byte[] buf = new byte[size];
            _dataHandle = GCHandle.Alloc(buf, GCHandleType.Pinned);
            var hdr = new Win32WaveNative.WAVEHDR
            {
                lpData = _dataHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)size
            };
            _hdrHandle = GCHandle.Alloc(hdr, GCHandleType.Pinned);
            HeaderPtr = _hdrHandle.AddrOfPinnedObject();
        }

        public void Dispose()
        {
            if (_hdrHandle.IsAllocated) _hdrHandle.Free();
            if (_dataHandle.IsAllocated) _dataHandle.Free();
        }
    }
}

internal static class Win32WaveNative
{
    public const int WAVE_MAPPER = -1;
    public const uint CALLBACK_FUNCTION = 0x00030000;
    public const uint WIM_DATA = 0x3C0;
    public const uint WM_QUIT = 0x0012;
    public const uint PM_REMOVE = 0x0001;
    public const uint QS_ALLINPUT = 0x04FF;

    public delegate void WaveInProc(nint hwi, uint uMsg, nint dwInstance, nint dwParam1, nint dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nint reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public Win32Native.POINT pt;
    }

    [ComImport]
    [Guid("7B8FCB42-0E9D-4F00-A048-7B04D6179D3D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface ISpeechRecoContextEventsDisp
    {
        [DispId(8)]
        void Hypothesis(int streamNumber, object streamPosition, [MarshalAs(UnmanagedType.IDispatch)] object result);

        [DispId(7)]
        void Recognition(int streamNumber, object streamPosition, int recognitionType, [MarshalAs(UnmanagedType.IDispatch)] object result);
    }

    [DllImport("winmm.dll")]
    public static extern int waveInOpen(out nint phwi, int uDeviceID, ref WAVEFORMATEX lpFormat, WaveInProc? dwCallback, nint dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    public static extern int waveInPrepareHeader(nint hwi, nint pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveInUnprepareHeader(nint hwi, nint pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveInAddBuffer(nint hwi, nint pwh, int cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveInStart(nint hwi);

    [DllImport("winmm.dll")]
    public static extern int waveInStop(nint hwi);

    [DllImport("winmm.dll")]
    public static extern int waveInReset(nint hwi);

    [DllImport("winmm.dll")]
    public static extern int waveInClose(nint hwi);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessageW(uint idThread, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern uint MsgWaitForMultipleObjects(uint nCount, nint[]? pHandles, [MarshalAs(UnmanagedType.Bool)] bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);
}
