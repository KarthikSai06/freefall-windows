using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore;

/// <summary>
/// Long-lived <c>claude -p --input-format stream-json</c> backend process manager with an
/// optional pre-warmed standby process for near-instant restarts.
///
/// Captures <see cref="SynchronizationContext.Current"/> at construction and dispatches
/// <see cref="EventHandler"/> and <see cref="TerminationHandler"/> strictly in FIFO order.
/// Stdin serialization (including JPEG base64 encoding) and stdout/stderr reading happen on
/// dedicated background threads.
/// </summary>
public sealed class ClaudeSession : IClaudeSessioning, IDisposable
{
    private readonly Func<ClaudeLaunchConfig?> _configProvider;
    private readonly SynchronizationContext? _syncContext;

    private readonly Lock _stateLock = new();
    private readonly Lock _dispatchLock = new();
    private readonly Queue<Action> _dispatchQueue = new();
    private bool _drainingDispatch;

    private Action<ClaudeEvent>? _eventHandler;
    private Action<string?>? _terminationHandler;

    private ClaudeChildProcess? _active;
    private ClaudeChildProcess? _standby;
    private CancellationTokenSource? _standbyCts;
    private ulong _standbyGeneration;
    private ulong _nextProcessId;
    private readonly HashSet<ulong> _unreportedExits = new();

    public bool PrewarmStandby { get; }
    public TimeSpan StandbyDelayAfterInit { get; }
    public TimeSpan StandbyDelayAfterPromotion { get; }

    public Action<ClaudeEvent>? EventHandler
    {
        get => Volatile.Read(ref _eventHandler);
        set => Volatile.Write(ref _eventHandler, value);
    }

    public Action<string?>? TerminationHandler
    {
        get => Volatile.Read(ref _terminationHandler);
        set => Volatile.Write(ref _terminationHandler, value);
    }

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _active?.IsRunning ?? false;
        }
    }

    public ClaudeSession(Func<ClaudeLaunchConfig?> configProvider, bool prewarmStandby = true)
        : this(
            configProvider,
            prewarmStandby,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromMilliseconds(1500))
    {
    }

    public ClaudeSession(
        Func<ClaudeLaunchConfig?> configProvider,
        bool prewarmStandby,
        TimeSpan standbyDelayAfterInit,
        TimeSpan standbyDelayAfterPromotion)
    {
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        PrewarmStandby = prewarmStandby;
        StandbyDelayAfterInit = standbyDelayAfterInit;
        StandbyDelayAfterPromotion = standbyDelayAfterPromotion;
        _syncContext = SynchronizationContext.Current;
    }

    // MARK: IClaudeSessioning

    public void Start()
    {
        lock (_stateLock)
        {
            if (_active is not null)
            {
                if (_active.IsRunning)
                    return;

                // Died before its exit callback landed; record so TerminationHandler still fires.
                _unreportedExits.Add(_active.Id);
                _active = null;
            }
        }

        ClaudeLaunchConfig config = _configProvider() ?? throw ClaudeSessionException.CliNotFound();
        Activate(config);
    }

    public void Send(string text, byte[]? imageJpeg, MessagePriority? priority = null)
    {
        Start();
        ClaudeChildProcess? current;
        lock (_stateLock)
        {
            current = _active;
        }
        if (current is null)
            throw ClaudeSessionException.NotRunning();

        // Serialize JSON + base64 JPEG on the per-process stdin writer thread.
        current.Write(() => ClaudeStreamEncoder.UserMessage(text, imageJpeg, priority));
    }

    public void Interrupt()
    {
        ClaudeChildProcess? current;
        lock (_stateLock)
        {
            current = _active;
        }
        if (current is null || !current.IsRunning)
            return;

        string requestId = $"freefall-interrupt-{Guid.NewGuid():D}";
        current.Write(() => ClaudeStreamEncoder.Interrupt(requestId));
    }

    public void Restart(ClaudeLaunchConfig? config = null)
    {
        ClaudeLaunchConfig wanted = config ?? _configProvider() ?? throw ClaudeSessionException.CliNotFound();

        ClaudeChildProcess? old;
        lock (_stateLock)
        {
            old = _active;
            _active = null;
        }

        try
        {
            Activate(wanted);
        }
        finally
        {
            old?.Terminate();
        }
    }

    public void Shutdown()
    {
        ClaudeChildProcess? oldActive;
        ClaudeChildProcess? oldStandby;
        CancellationTokenSource? oldCts;

        lock (_stateLock)
        {
            _standbyGeneration++;
            oldCts = _standbyCts;
            _standbyCts = null;
            _unreportedExits.Clear();
            oldActive = _active;
            oldStandby = _standby;
            _active = null;
            _standby = null;
        }

        CancelAndDispose(oldCts);
        oldActive?.Terminate();
        oldStandby?.Terminate();
    }

    public void Dispose() => Shutdown();

    // MARK: Test hooks

    internal int? ActivePid
    {
        get
        {
            lock (_stateLock)
                return _active?.Pid;
        }
    }

    internal int? StandbyPid
    {
        get
        {
            lock (_stateLock)
                return _standby?.Pid;
        }
    }

    internal bool StandbyIsInitialized
    {
        get
        {
            lock (_stateLock)
                return _standby?.InitInfo is not null;
        }
    }

    // MARK: Process management

    private void Activate(ClaudeLaunchConfig config)
    {
        CancellationTokenSource? oldCts;
        ClaudeChildProcess? staleStandby = null;
        ClaudeChildProcess? promoted = null;
        ClaudeInitInfo? promotedInit = null;

        lock (_stateLock)
        {
            _standbyGeneration++;
            oldCts = _standbyCts;
            _standbyCts = null;

            if (_standby is { IsRunning: true } spare && spare.Config.Equals(config))
            {
                _standby = null;
                _active = spare;
                promoted = spare;
                promotedInit = spare.InitInfo;
                ScheduleStandbyLocked(StandbyDelayAfterPromotion);
            }
            else
            {
                staleStandby = _standby;
                _standby = null;
            }
        }

        CancelAndDispose(oldCts);

        if (promoted is not null)
        {
            Trace.TraceInformation($"Promoted standby claude (pid {promoted.Pid})");
            if (promotedInit is { } info)
            {
                ulong promotedId = promoted.Id;
                Dispatch(() =>
                {
                    Action<ClaudeEvent>? handler = null;
                    lock (_stateLock)
                    {
                        if (_active?.Id != promotedId)
                            return;
                        handler = EventHandler;
                    }
                    handler?.Invoke(new ClaudeEvent.Initialized(info.SessionId, info.Model));
                });
            }
            return;
        }

        staleStandby?.Terminate();

        ulong newId;
        lock (_stateLock)
        {
            newId = ++_nextProcessId;
        }

        ClaudeChildProcess launched = LaunchChild(newId, config);

        bool adopt;
        lock (_stateLock)
        {
            if (_active is null)
            {
                _active = launched;
                adopt = true;
            }
            else
            {
                adopt = false;
            }
        }

        if (!adopt)
        {
            launched.Terminate();
        }
    }

    private ClaudeChildProcess LaunchChild(ulong id, ClaudeLaunchConfig config)
    {
        var child = ClaudeChildProcess.Launch(
            id,
            config,
            onEvents: events => Dispatch(() => Receive(events, id)),
            onExit: (status, stderrTail) => Dispatch(() => ProcessExited(id, status, stderrTail)));
        Trace.TraceInformation($"Launched claude (pid {child.Pid}, model {config.Model})");
        return child;
    }

    private void ScheduleStandbyLocked(TimeSpan delay)
    {
        if (!PrewarmStandby)
            return;

        CancellationTokenSource? previous = _standbyCts;
        var cts = new CancellationTokenSource();
        _standbyCts = cts;
        ulong generation = _standbyGeneration;
        CancellationToken token = cts.Token;

        CancelAndDispose(previous);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested)
                return;

            LaunchStandbyIfNeeded(cts, generation);
        }, CancellationToken.None);
    }

    private void LaunchStandbyIfNeeded(CancellationTokenSource ownerCts, ulong generation)
    {
        ClaudeLaunchConfig? config = null;
        ulong standbyId = 0;

        lock (_stateLock)
        {
            if (!ReferenceEquals(_standbyCts, ownerCts) ||
                ownerCts.IsCancellationRequested ||
                generation != _standbyGeneration)
            {
                return;
            }

            _standbyCts = null;
            if (!PrewarmStandby || _standby is not null || _active is null || !_active.IsRunning)
            {
                ownerCts.Dispose();
                return;
            }

            config = _active.Config;
            standbyId = ++_nextProcessId;
        }

        ownerCts.Dispose();

        ClaudeChildProcess spare;
        try
        {
            spare = LaunchChild(standbyId, config);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Couldn't launch a standby claude: {ex.Message}");
            return;
        }

        bool adopted;
        lock (_stateLock)
        {
            if (PrewarmStandby &&
                generation == _standbyGeneration &&
                _standby is null &&
                _active is { IsRunning: true })
            {
                _standby = spare;
                adopted = true;
            }
            else
            {
                adopted = false;
            }
        }

        if (!adopted)
            spare.Terminate();
    }

    private void Receive(IReadOnlyList<ClaudeEvent> events, ulong processId)
    {
        foreach (ClaudeEvent evt in events)
        {
            Action<ClaudeEvent>? handler = null;
            lock (_stateLock)
            {
                if (_active is not null && _active.Id == processId)
                {
                    if (evt is ClaudeEvent.Initialized init)
                    {
                        _active.InitInfo = new ClaudeInitInfo(init.SessionId ?? "", init.Model ?? "");
                        if (_standby is null && _standbyCts is null)
                            ScheduleStandbyLocked(StandbyDelayAfterInit);
                    }
                    handler = EventHandler;
                }
                else if (_standby is not null && _standby.Id == processId)
                {
                    if (evt is ClaudeEvent.Initialized init)
                    {
                        _standby.InitInfo = new ClaudeInitInfo(init.SessionId ?? "", init.Model ?? "");
                        Trace.TraceInformation($"Standby claude (pid {_standby.Pid}) is ready");
                    }
                    // Standby output is never forwarded while waiting on standby.
                }
                else
                {
                    return; // Retired process.
                }
            }

            handler?.Invoke(evt);
        }
    }

    private void ProcessExited(ulong processId, int status, string? stderrTail)
    {
        Action<string?>? handler = null;
        lock (_stateLock)
        {
            if (_active is not null && _active.Id == processId)
            {
                int pid = _active.Pid;
                _active = null;
                Trace.TraceError($"claude (pid {pid}) exited unexpectedly, status {status}");
                handler = TerminationHandler;
            }
            else if (_unreportedExits.Remove(processId))
            {
                Trace.TraceError($"claude exited unexpectedly, status {status}");
                handler = TerminationHandler;
            }
            else if (_standby is not null && _standby.Id == processId)
            {
                int pid = _standby.Pid;
                _standby = null;
                Trace.TraceError($"Standby claude (pid {pid}) exited, status {status}");
            }
        }

        handler?.Invoke(stderrTail);
    }

    // MARK: Strict FIFO dispatch

    private void Dispatch(Action action)
    {
        bool shouldSchedule;
        lock (_dispatchLock)
        {
            _dispatchQueue.Enqueue(action);
            shouldSchedule = !_drainingDispatch;
            if (shouldSchedule)
                _drainingDispatch = true;
        }

        if (shouldSchedule)
            ScheduleDrain();
    }

    private void ScheduleDrain()
    {
        if (_syncContext is not null)
        {
            try
            {
                _syncContext.Post(static state => ((ClaudeSession)state!).DrainOneFromSyncContext(), this);
                return;
            }
            catch
            {
                // SynchronizationContext already shut down; fall back to ThreadPool.
            }
        }

        ThreadPool.UnsafeQueueUserWorkItem(static state => ((ClaudeSession)state!).DrainAllOnThreadPool(), this);
    }

    private void DrainOneFromSyncContext()
    {
        Action? next;
        lock (_dispatchLock)
        {
            if (_dispatchQueue.Count == 0)
            {
                _drainingDispatch = false;
                return;
            }
            next = _dispatchQueue.Dequeue();
        }

        try
        {
            next();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"ClaudeSession callback threw: {ex}");
        }
        finally
        {
            bool more;
            lock (_dispatchLock)
            {
                more = _dispatchQueue.Count > 0;
                if (!more)
                    _drainingDispatch = false;
            }
            if (more)
                ScheduleDrain();
        }
    }

    private void DrainAllOnThreadPool()
    {
        while (true)
        {
            Action next;
            lock (_dispatchLock)
            {
                if (_dispatchQueue.Count == 0)
                {
                    _drainingDispatch = false;
                    return;
                }
                next = _dispatchQueue.Dequeue();
            }

            try
            {
                next();
            }
            catch (Exception ex)
            {
                Trace.TraceError($"ClaudeSession callback threw: {ex}");
            }
        }
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }
}

internal readonly record struct ClaudeInitInfo(string SessionId, string Model);

/// <summary>
/// One child process (<c>claude</c> / <c>.cmd</c> / <c>.py</c>) bound to a Win32 Job Object on Windows,
/// with dedicated stdout/stderr reader threads and a dedicated single-writer stdin thread.
/// </summary>
internal sealed class ClaudeChildProcess
{
    public ulong Id { get; }
    public ClaudeLaunchConfig Config { get; }
    public int Pid { get; }
    public ClaudeInitInfo? InitInfo { get; set; }

    private readonly Process _process;
    private readonly Win32JobObject? _job;
    private readonly Stream _stdinStream;
    private readonly object _writeLock = new();
    private readonly Queue<Func<string>?> _writeQueue = new();
    private bool _stdinClosed;
    private int _terminated;

    private ClaudeChildProcess(
        ulong id,
        ClaudeLaunchConfig config,
        Process process,
        int pid,
        Win32JobObject? job,
        Stream stdinStream)
    {
        Id = id;
        Config = config;
        _process = process;
        Pid = pid;
        _job = job;
        _stdinStream = stdinStream;
    }

    public bool IsRunning
    {
        get
        {
            if (Volatile.Read(ref _terminated) != 0)
                return false;
            try
            {
                return !_process.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    public static ClaudeChildProcess Launch(
        ulong id,
        ClaudeLaunchConfig config,
        Action<IReadOnlyList<ClaudeEvent>> onEvents,
        Action<int, string?> onExit)
    {
        if (!ClaudeCLI.IsExecutableFile(config.ExecutablePath))
            throw ClaudeSessionException.LaunchFailed($"{config.ExecutablePath} is not an executable file");

        var env = ClaudeCLI.SanitizedEnvironment(config.Environment);
        ProcessStartInfo psi = ClaudeProcessLaunch.BuildStartInfo(
            config.ExecutablePath,
            config.Arguments(),
            env,
            config.WorkingDirectory);

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true,
        };

        var stdoutDone = new ManualResetEventSlim(false);
        var stderrDone = new ManualResetEventSlim(false);
        var stderrTail = new ClaudeStderrTail(ClaudeStderrTail.DefaultCapacity);
        int exitNotified = 0;

        process.Exited += (_, _) =>
        {
            if (Interlocked.Exchange(ref exitNotified, 1) != 0)
                return;

            int exitCode = -1;
            try { exitCode = process.ExitCode; } catch { }

            _ = Task.Run(() =>
            {
                // Deliver exit only after reader threads have drained buffered output.
                stdoutDone.Wait(TimeSpan.FromSeconds(2));
                stderrDone.Wait(TimeSpan.FromMilliseconds(500));
                onExit(exitCode, stderrTail.Text);
                try { process.Dispose(); } catch { }
            });
        };

        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw ClaudeSessionException.LaunchFailed("Process failed to start");
            }
        }
        catch (ClaudeSessionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            process.Dispose();
            throw ClaudeSessionException.LaunchFailed(ex.Message, ex);
        }

        int pid = process.Id;
        Win32JobObject? job = Win32JobObject.TryCreateAndAssign(process);
        var child = new ClaudeChildProcess(id, config, process, pid, job, process.StandardInput.BaseStream);

        child.StartWriterThread();
        child.StartStdoutReader(process.StandardOutput.BaseStream, onEvents, stdoutDone);
        StartStderrReader(id, process.StandardError.BaseStream, stderrTail, stderrDone);

        // Handle ultra-fast exit in case process exited right as Exited was wired.
        try
        {
            if (process.HasExited && Interlocked.Exchange(ref exitNotified, 1) == 0)
            {
                int exitCode = -1;
                try { exitCode = process.ExitCode; } catch { }
                _ = Task.Run(() =>
                {
                    stdoutDone.Wait(TimeSpan.FromSeconds(2));
                    stderrDone.Wait(TimeSpan.FromMilliseconds(500));
                    onExit(exitCode, stderrTail.Text);
                    try { process.Dispose(); } catch { }
                });
            }
        }
        catch
        {
            // Ignore race on HasExited.
        }

        return child;
    }

    public void Write(Func<string> makeLine)
    {
        lock (_writeLock)
        {
            if (_stdinClosed || Volatile.Read(ref _terminated) != 0)
                return;
            _writeQueue.Enqueue(makeLine);
            Monitor.Pulse(_writeLock);
        }
    }

    public void Terminate()
    {
        if (Interlocked.Exchange(ref _terminated, 1) != 0)
            return;

        CloseStdinAsync();

        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may already be exiting/exited.
        }

        // Closing the Win32 Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE cleans up any remaining descendants.
        _job?.Dispose();
    }

    private void CloseStdinAsync()
    {
        lock (_writeLock)
        {
            if (_stdinClosed)
                return;
            _stdinClosed = true;
            _writeQueue.Enqueue(null);
            Monitor.Pulse(_writeLock);
        }
    }

    private void StartWriterThread()
    {
        var thread = new Thread(RunWriterLoop)
        {
            IsBackground = true,
            Name = $"Freefall.Claude.Stdin.{Id}",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
    }

    private void RunWriterLoop()
    {
        try
        {
            while (true)
            {
                Func<string>? makeLine;
                lock (_writeLock)
                {
                    while (_writeQueue.Count == 0)
                        Monitor.Wait(_writeLock);
                    makeLine = _writeQueue.Dequeue();
                }

                if (makeLine is null)
                    break;

                string line = makeLine();
                byte[] bytes = Encoding.UTF8.GetBytes(line);
                _stdinStream.Write(bytes, 0, bytes.Length);
                _stdinStream.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Trace.TraceError($"Writing to claude (pid {Pid}) failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Unexpected stdin writer error for claude (pid {Pid}): {ex}");
        }
        finally
        {
            lock (_writeLock)
            {
                _stdinClosed = true;
                _writeQueue.Clear();
            }
            try { _stdinStream.Dispose(); } catch { }
        }
    }

    private void StartStdoutReader(
        Stream stdout,
        Action<IReadOnlyList<ClaudeEvent>> onEvents,
        ManualResetEventSlim done)
    {
        var weakSelf = new WeakReference<ClaudeChildProcess>(this);
        ulong processId = Id;

        var thread = new Thread(() =>
        {
            try
            {
                var splitter = new ClaudeLineSplitter();
                byte[] buffer = new byte[64 * 1024];

                void Deliver(IReadOnlyList<string> lines)
                {
                    if (lines.Count == 0)
                        return;

                    var events = new List<ClaudeEvent>(lines.Count);
                    foreach (string line in lines)
                    {
                        ClaudeEvent? evt = ClaudeStreamDecoder.DecodeLine(line);
                        if (evt is null)
                            continue;

                        if (evt is ClaudeEvent.ControlRequest req &&
                            weakSelf.TryGetTarget(out ClaudeChildProcess? self))
                        {
                            string reqId = req.RequestId;
                            string subtype = req.Subtype;
                            self.Write(() => ClaudeStreamEncoder.ControlError(
                                reqId,
                                $"Freefall doesn't support {(string.IsNullOrEmpty(subtype) ? "this request" : subtype)}"));
                        }

                        events.Add(evt);
                    }

                    if (events.Count > 0)
                        onEvents(events);
                }

                while (true)
                {
                    int n = stdout.Read(buffer, 0, buffer.Length);
                    if (n <= 0)
                        break;
                    Deliver(splitter.Append(buffer.AsSpan(0, n)));
                }

                if (splitter.Finish() is { } last)
                    Deliver(new[] { last });
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Pipe closed on exit/termination.
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Stdout reader error for claude ({processId}): {ex}");
            }
            finally
            {
                try { stdout.Dispose(); } catch { }
                done.Set();
            }
        })
        {
            IsBackground = true,
            Name = $"Freefall.Claude.Stdout.{Id}",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
    }

    private static void StartStderrReader(
        ulong id,
        Stream stderr,
        ClaudeStderrTail tail,
        ManualResetEventSlim done)
    {
        var thread = new Thread(() =>
        {
            try
            {
                byte[] buffer = new byte[16 * 1024];
                while (true)
                {
                    int n = stderr.Read(buffer, 0, buffer.Length);
                    if (n <= 0)
                        break;
                    tail.Append(buffer.AsSpan(0, n));
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Pipe closed on exit/termination.
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Stderr reader error for claude ({id}): {ex}");
            }
            finally
            {
                try { stderr.Dispose(); } catch { }
                done.Set();
            }
        })
        {
            IsBackground = true,
            Name = $"Freefall.Claude.Stderr.{id}",
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }
}
