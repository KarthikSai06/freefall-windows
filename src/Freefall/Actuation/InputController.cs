using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Freefall.Contracts;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Actuation;

/// <summary>
/// Synthesizes mouse glides, clicks, drags, scrolls, Unicode text, clipboard paste, and layout-aware
/// keyboard shortcuts via Win32 SendInput stamped with SyntheticInput.EventTag.
/// </summary>
public sealed class InputController
{
    private const int PasteThresholdChars = 400;
    private const int ScrollChunkLines = 3;
    private const int ScrollChunkGapMs = 8;
    private const int ClickPairGapMs = 25;
    private const int KeyPressGapMs = 20;
    private const int TypingChunkGapMs = 32;
    private const int HardwareKeyGapMs = 16;
    private const int UnicodeCharGapMs = 32;
    private const int GlideFrameMs = 8; // ~120 Hz

    private MouseButton? _heldButton;
    private PointD? _lastPostedLocation;
    public PointD MouseLocation
    {
        get
        {
            if (Win32Native.GetCursorPos(out var pt))
                return new PointD(pt.X, pt.Y);
            return _lastPostedLocation ?? PointD.Zero;
        }
    }

    public bool WillPaste(string text) => text.Length > PasteThresholdChars;

    public IReadOnlyList<string> UnknownKeys(IReadOnlyList<KeyCombo> combos)
    {
        ActuationKeyboardLayout.Shared.RefreshIfNeeded();
        var unknown = new List<string>();
        foreach (var combo in combos)
        {
            if (ActuationKeyboardLayout.Shared.Resolve(combo) is null)
                unknown.Add(combo.Key);
        }
        return unknown;
    }

    public async Task MoveMouseAsync(PointD physicalPoint, double durationSeconds, CancellationToken ct)
    {
        var start = MouseLocation;
        if (durationSeconds <= 0 || start.DistanceTo(physicalPoint) < 1.0)
        {
            PostMouseMove(physicalPoint);
            return;
        }
        await GlideAsync(start, physicalPoint, durationSeconds, ct);
    }

    public async Task ClickAsync(PointD physicalPoint, MouseButton button, int count, IReadOnlyList<KeyModifier> modifiers, CancellationToken ct)
    {
        int clicks = Math.Clamp(count, 1, 5);
        PostMouseMove(physicalPoint);

        var (downFlag, upFlag) = button switch
        {
            MouseButton.Right => (Win32Native.MOUSEEVENTF_RIGHTDOWN, Win32Native.MOUSEEVENTF_RIGHTUP),
            MouseButton.Middle => (Win32Native.MOUSEEVENTF_MIDDLEDOWN, Win32Native.MOUSEEVENTF_MIDDLEUP),
            _ => (Win32Native.MOUSEEVENTF_LEFTDOWN, Win32Native.MOUSEEVENTF_LEFTUP)
        };

        var pressedMods = PressModifiers(modifiers);
        try
        {
            for (int n = 1; n <= clicks; n++)
            {
                if (n > 1) await Task.Delay(ClickPairGapMs, ct);
                var (nx, ny) = ToNormalizedVirtualDesktop(physicalPoint);
                var inputs = new[]
                {
                    MakeMouseInput(nx, ny, 0, Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | downFlag),
                    MakeMouseInput(nx, ny, 0, Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | upFlag),
                };
                SendInputs(inputs);
                _lastPostedLocation = physicalPoint;
            }
        }
        finally
        {
            ReleaseModifiers(pressedMods);
        }
    }

    public async Task DragAsync(PointD start, PointD end, double durationSeconds, CancellationToken ct)
    {
        PostMouseMove(start);
        var (sx, sy) = ToNormalizedVirtualDesktop(start);
        SendInputs(new[]
        {
            MakeMouseInput(sx, sy, 0, Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | Win32Native.MOUSEEVENTF_LEFTDOWN)
        });
        _lastPostedLocation = start;
        _heldButton = MouseButton.Left;

        try
        {
            await Task.Delay(50, ct);
            await GlideAsync(start, end, Math.Max(durationSeconds, 0.15), ct);
            await Task.Delay(50, ct);
        }
        finally
        {
            _heldButton = null;
            var releaseAt = ct.IsCancellationRequested ? (_lastPostedLocation ?? end) : end;
            var (ex, ey) = ToNormalizedVirtualDesktop(releaseAt);
            SendInputs(new[]
            {
                MakeMouseInput(ex, ey, 0, Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | Win32Native.MOUSEEVENTF_LEFTUP)
            });
            _lastPostedLocation = releaseAt;
        }
    }

    public async Task ScrollAsync(PointD? physicalPoint, int dx, int dy, CancellationToken ct)
    {
        int remX = Math.Clamp(dx, -1000, 1000);
        int remY = Math.Clamp(dy, -1000, 1000);
        if (remX == 0 && remY == 0) return;

        if (physicalPoint is { } p && MouseLocation.DistanceTo(p) >= 1.0)
        {
            PostMouseMove(p);
            await Task.Delay(ScrollChunkGapMs, ct);
        }

        while (remX != 0 || remY != 0)
        {
            ct.ThrowIfCancellationRequested();
            int stepY = Math.Clamp(remY, -ScrollChunkLines, ScrollChunkLines);
            int stepX = Math.Clamp(remX, -ScrollChunkLines, ScrollChunkLines);
            remY -= stepY;
            remX -= stepX;

            var list = new List<Win32Native.INPUT>(2);
            if (stepY != 0)
            {
                // Freefall: dy > 0 = down; Win32 WHEEL: negative = down, positive = up
                list.Add(MakeMouseInput(0, 0, unchecked((uint)(-stepY * Win32Native.WHEEL_DELTA)), Win32Native.MOUSEEVENTF_WHEEL));
            }
            if (stepX != 0)
            {
                // Freefall: dx > 0 = right; Win32 HWHEEL: positive = right
                list.Add(MakeMouseInput(0, 0, unchecked((uint)(stepX * Win32Native.WHEEL_DELTA)), Win32Native.MOUSEEVENTF_HWHEEL));
            }
            SendInputs(list.ToArray());

            if (remX != 0 || remY != 0)
                await Task.Delay(ScrollChunkGapMs, ct);
        }
    }

    public async Task TypeAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (WillPaste(text))
        {
            await PasteAsync(text, ct);
            return;
        }

        ActuationKeyboardLayout.Shared.RefreshIfNeeded();
        var segments = BuildTypeSegments(text);
        bool prevWasKey = false;

        foreach (var seg in segments)
        {
            ct.ThrowIfCancellationRequested();
            if (seg.IsKey || prevWasKey)
                await Task.Delay(KeyPressGapMs, ct);
            else
                await Task.Delay(TypingChunkGapMs, ct);

            if (seg.IsKey)
            {
                await PressOnceAsync(new KeyCombo(seg.KeyName!), ct);
                prevWasKey = true;
            }
            else
            {
                await PostUnicodeStringAsync(seg.Text!, ct);
                prevWasKey = false;
            }
        }
    }

    public async Task PressAsync(IReadOnlyList<KeyCombo> combos, CancellationToken ct)
    {
        ActuationKeyboardLayout.Shared.RefreshIfNeeded();
        bool first = true;
        foreach (var combo in combos)
        {
            int count = Math.Max(1, combo.RepeatCount);
            for (int i = 0; i < count; i++)
            {
                if (!first) await Task.Delay(KeyPressGapMs, ct);
                ct.ThrowIfCancellationRequested();
                await PressOnceAsync(combo, ct);
                first = false;
            }
        }
    }

    private async Task PressOnceAsync(KeyCombo combo, CancellationToken ct)
    {
        var resolved = ActuationKeyboardLayout.Shared.Resolve(combo);
        if (resolved is null) return;
        var r = resolved.Value;

        var mods = new List<KeyModifier>(combo.Modifiers);
        if (r.AddShift && !mods.Contains(KeyModifier.Shift))
            mods.Add(KeyModifier.Shift);

        var pressedMods = PressModifiers(mods);
        try
        {
            if (pressedMods.Count > 0)
                await Task.Delay(2, ct);
            uint flags = r.IsExtended ? Win32Native.KEYEVENTF_EXTENDEDKEY : 0;
            SendInputs(new[] { MakeKeyInput(r.VirtualKey, r.ScanCode, flags) });
            try { await Task.Delay(2, ct); }
            finally { SendInputs(new[] { MakeKeyInput(r.VirtualKey, r.ScanCode, flags | Win32Native.KEYEVENTF_KEYUP) }); }
        }
        finally
        {
            ReleaseModifiers(pressedMods);
        }
    }

    private async Task PasteAsync(string text, CancellationToken ct)
    {
        var probe = await ActuationAX.FocusedTextProbeAsync();
        ct.ThrowIfCancellationRequested();

        ClipboardSnapshot? snapshot = null;
        uint sequence = 0;
        RunOnSta(() =>
        {
            snapshot = ClipboardSnapshot.Capture()
                ?? throw new InvalidOperationException("The clipboard is busy. Try again.");
            Clipboard.SetText(text);
            sequence = Win32Native.GetClipboardSequenceNumber();
        });

        try
        {
            ActuationKeyboardLayout.Shared.RefreshIfNeeded();
            await PressOnceAsync(new KeyCombo(new[] { KeyModifier.Control }, "v"), ct);
            if (probe is not null)
                await ActuationAX.WaitForInsertionAsync(text.Length, probe, TimeSpan.FromSeconds(2)).WaitAsync(ct);
            else
                await Task.Delay(500, ct);
        }
        finally
        {
            // Finish restoration before the next action or CLI shutdown. Respect newer copies by the user.
            RunOnSta(() =>
            {
                if (Win32Native.GetClipboardSequenceNumber() == sequence) snapshot!.Restore();
            });
        }
    }

    private async Task GlideAsync(PointD start, PointD end, double durationSeconds, CancellationToken ct)
    {
        long startTick = Stopwatch.GetTimestamp();
        while (!ct.IsCancellationRequested)
        {
            double elapsed = Stopwatch.GetElapsedTime(startTick).TotalSeconds;
            double progress = Math.Min(1.0, elapsed / durationSeconds);
            double eased = 1.0 - Math.Pow(1.0 - progress, 3.0);
            var pt = new PointD(
                start.X + (end.X - start.X) * eased,
                start.Y + (end.Y - start.Y) * eased);

            PostMouseMove(pt);
            if (progress >= 1.0) break;
            await Task.Delay(GlideFrameMs, ct);
        }
    }

    private void PostMouseMove(PointD physicalPoint)
    {
        var (nx, ny) = ToNormalizedVirtualDesktop(physicalPoint);
        SendInputs(new[]
        {
            MakeMouseInput(nx, ny, 0, Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK)
        });
        _lastPostedLocation = physicalPoint;
    }

    private static Task PostUnicodeStringAsync(string s, CancellationToken ct) =>
        Task.Run(async () =>
        {
            // Hybrid strategy per character off the UI dispatcher:
            // - Unshifted layout keys use real VK+ScanCode (no VK_PACKET collision with adjacent chars).
            // - Shifted keys, dead keys, AltGr, CapsLock letters, and non-layout/surrogate chars use
            //   KEYEVENTF_UNICODE so WinUI/TSF stalls never race VK_SHIFT release (Shift -> lowercase).
            for (int i = 0; i < s.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                char ch = s[i];
                bool isSurrogate = char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);

                if (!isSurrogate &&
                    ActuationKeyboardLayout.Shared.TryResolvePrintable(
                        ch, out ushort vk, out ushort sc, out bool needShift, out _) &&
                    !needShift)
                {
                    SendInputs(new[]
                    {
                        MakeKeyInput(vk, sc, 0),
                        MakeKeyInput(vk, sc, Win32Native.KEYEVENTF_KEYUP)
                    });

                    if (i + 1 < s.Length)
                        await Task.Delay(HardwareKeyGapMs, ct).ConfigureAwait(false);
                    continue;
                }

                if (isSurrogate)
                {
                    char low = s[++i];
                    SendInputs(new[]
                    {
                        MakeKeyInput(0, ch, Win32Native.KEYEVENTF_UNICODE),
                        MakeKeyInput(0, low, Win32Native.KEYEVENTF_UNICODE),
                        MakeKeyInput(0, ch, Win32Native.KEYEVENTF_UNICODE | Win32Native.KEYEVENTF_KEYUP),
                        MakeKeyInput(0, low, Win32Native.KEYEVENTF_UNICODE | Win32Native.KEYEVENTF_KEYUP)
                    });
                }
                else
                {
                    SendInputs(new[]
                    {
                        MakeKeyInput(0, ch, Win32Native.KEYEVENTF_UNICODE),
                        MakeKeyInput(0, ch, Win32Native.KEYEVENTF_UNICODE | Win32Native.KEYEVENTF_KEYUP)
                    });
                }

                if (i + 1 < s.Length)
                    await Task.Delay(UnicodeCharGapMs, ct).ConfigureAwait(false);
            }
        }, ct);

    private static List<(ushort Vk, bool Extended)> PressModifiers(IReadOnlyList<KeyModifier> modifiers)
    {
        var order = new[] { KeyModifier.Control, KeyModifier.Alt, KeyModifier.Shift, KeyModifier.Win };
        var pressed = new List<(ushort Vk, bool Extended)>(4);
        var inputs = new List<Win32Native.INPUT>(4);

        foreach (var mod in order)
        {
            bool has = false;
            foreach (var m in modifiers)
            {
                if (m == mod) { has = true; break; }
            }
            if (!has) continue;

            (ushort vk, bool ext) = mod switch
            {
                KeyModifier.Control => ((ushort)0x11 /* VK_CONTROL */, false),
                KeyModifier.Alt => ((ushort)0x12 /* VK_MENU */, false),
                KeyModifier.Shift => ((ushort)0x10 /* VK_SHIFT */, false),
                KeyModifier.Win => ((ushort)0x5B /* VK_LWIN */, true),
                _ => ((ushort)0, false)
            };
            if (vk == 0) continue;
            pressed.Add((vk, ext));
            uint flags = ext ? Win32Native.KEYEVENTF_EXTENDEDKEY : 0;
            ushort sc = (ushort)Win32Native.MapVirtualKeyExW(vk, Win32Native.MAPVK_VK_TO_VSC, nint.Zero);
            inputs.Add(MakeKeyInput(vk, sc, flags));
        }

        if (inputs.Count > 0) SendInputs(inputs.ToArray());
        return pressed;
    }

    private static void ReleaseModifiers(List<(ushort Vk, bool Extended)> pressed)
    {
        if (pressed.Count == 0) return;
        var inputs = new List<Win32Native.INPUT>(pressed.Count);
        for (int i = pressed.Count - 1; i >= 0; i--)
        {
            var (vk, ext) = pressed[i];
            uint flags = Win32Native.KEYEVENTF_KEYUP | (ext ? Win32Native.KEYEVENTF_EXTENDEDKEY : 0);
            ushort sc = (ushort)Win32Native.MapVirtualKeyExW(vk, Win32Native.MAPVK_VK_TO_VSC, nint.Zero);
            inputs.Add(MakeKeyInput(vk, sc, flags));
        }
        SendInputs(inputs.ToArray());
    }

    private static (int Nx, int Ny) ToNormalizedVirtualDesktop(PointD physicalPoint)
    {
        int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
        int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));

        int nx = (int)Math.Floor(((physicalPoint.X - vx) + 0.5) * 65536.0 / vw);
        int ny = (int)Math.Floor(((physicalPoint.Y - vy) + 0.5) * 65536.0 / vh);
        return (Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535));
    }

    private static Win32Native.INPUT MakeMouseInput(int dx, int dy, uint mouseData, uint flags) => new()
    {
        Type = Win32Native.INPUT_MOUSE,
        Union = new Win32Native.INPUTUNION
        {
            Mouse = new Win32Native.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = mouseData,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = SyntheticInput.EventTag
            }
        }
    };

    private static Win32Native.INPUT MakeKeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        Type = Win32Native.INPUT_KEYBOARD,
        Union = new Win32Native.INPUTUNION
        {
            Keyboard = new Win32Native.KEYBDINPUT
            {
                wVk = vk,
                wScan = scan,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = SyntheticInput.EventTag
            }
        }
    };

    private static void SendInputs(Win32Native.INPUT[] inputs)
    {
        SyntheticInput.LastPostTickMs = Environment.TickCount64;
        uint sent = Win32Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32Native.INPUT>());
        if (sent != inputs.Length)
            throw new InvalidOperationException("Windows blocked input. Check the target window and its administrator privileges.");
    }

    private readonly record struct TypeSegment(bool IsKey, string? KeyName, string? Text);

    private static List<TypeSegment> BuildTypeSegments(string text)
    {
        var list = new List<TypeSegment>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\r' or '\n' or '\t')
            {
                if (i > start)
                    AddUnicodeChunks(list, text[start..i]);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                list.Add(new TypeSegment(true, c == '\t' ? "tab" : "return", null));
                start = i + 1;
            }
        }
        if (start < text.Length)
            AddUnicodeChunks(list, text[start..]);
        return list;
    }

    private static void AddUnicodeChunks(List<TypeSegment> list, string run)
    {
        const int maxChunk = 16;
        int idx = 0;
        while (idx < run.Length)
        {
            int len = Math.Min(maxChunk, run.Length - idx);
            if (idx + len < run.Length && char.IsHighSurrogate(run[idx + len - 1]))
                len = Math.Max(1, len - 1);
            list.Add(new TypeSegment(false, null, run.Substring(idx, len)));
            idx += len;
        }
    }

    private static void RunOnSta(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is not null && !disp.CheckAccess())
        {
            disp.Invoke(action);
            return;
        }
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }
        using var done = new ManualResetEventSlim(false);
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        done.Wait();
        if (error is not null) throw new InvalidOperationException("Cannot access the clipboard.", error);
    }

    private sealed class ClipboardSnapshot
    {
        private readonly Dictionary<string, object?> _formats = new(StringComparer.Ordinal);

        public static ClipboardSnapshot? Capture()
        {
            try
            {
                var dataObj = Clipboard.GetDataObject();
                var snap = new ClipboardSnapshot();
                if (dataObj is null) return snap;
                foreach (string fmt in dataObj.GetFormats(autoConvert: false))
                {
                    object? value = dataObj.GetData(fmt, autoConvert: false);
                    if (value is null) return null;
                    snap._formats[fmt] = value;
                }
                return snap;
            }
            catch
            {
                return null;
            }
        }

        public void Restore()
        {
            try
            {
                if (_formats.Count == 0)
                {
                    Clipboard.Clear();
                    return;
                }
                var data = new DataObject();
                foreach (var (fmt, val) in _formats)
                {
                    if (val is not null) data.SetData(fmt, val, autoConvert: false);
                }
                Clipboard.SetDataObject(data, copy: true);
            }
            catch { }
        }
    }
}
