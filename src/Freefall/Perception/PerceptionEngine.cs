using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Contracts;
using Freefall.Actuation;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Perception;

public sealed class PerceptionEngine : IPerceiving, IElementResolving, IDisposable
{
    private const double TraversalBudgetSeconds = 0.180;

    private readonly AppSettings _settings;
    private readonly PerceptionAXWorker _axWorker = new();
    private readonly PerceptionScreenCapture _capture = new();

    private nint _winEventHook;
    private Win32Native.WinEventDelegate? _winEventDelegate;
    private bool _started;
    private bool _disposed;

    private nint _lastExternalHwnd;
    private int _lastExternalPid;
    private int _issuedObservations;
    private int _publishedObservation;
    private Dictionary<int, ResolvedElement> _resolvedElements = new();

    public Canvas CurrentCanvas { get; private set; } = Canvas.Unknown;
    public ScreenObservation? LastObservation { get; private set; }

    public PerceptionEngine(AppSettings settings)
    {
        _settings = settings;
    }

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        _winEventDelegate = OnForegroundChanged;
        _winEventHook = Win32Native.SetWinEventHook(
            Win32Native.EVENT_SYSTEM_FOREGROUND,
            Win32Native.EVENT_SYSTEM_FOREGROUND,
            nint.Zero,
            _winEventDelegate,
            0, 0,
            Win32Native.WINEVENT_OUTOFCONTEXT);

        TrackForeground(Win32Native.GetForegroundWindow());
        _capture.Start();
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        if (_winEventHook != nint.Zero)
        {
            Win32Native.UnhookWinEvent(_winEventHook);
            _winEventHook = nint.Zero;
        }
        _winEventDelegate = null;
        _capture.Stop();
    }

    public void InvalidateDisplays() => _capture.InvalidateDisplays();

    public ResolvedElement? Resolve(int elementId) =>
        _resolvedElements.TryGetValue(elementId, out var el) ? el : null;

    public async Task<ScreenObservation> ObserveAsync(bool includeScreenshot, CancellationToken ct = default)
    {
        long startTick = Stopwatch.GetTimestamp();
        int sequence = ++_issuedObservations;

        nint targetHwnd = TargetWindowHandle();
        int targetPid = 0;
        string appName = "Desktop";
        string? bundleId = null;
        string? windowClass = null;

        if (targetHwnd != nint.Zero)
        {
            Win32Native.GetWindowThreadProcessId(targetHwnd, out targetPid);
            windowClass = ReadWindowClass(targetHwnd);
            if (targetPid > 0)
            {
                try
                {
                    using var proc = Process.GetProcessById(targetPid);
                    bundleId = proc.ProcessName;
                    string? title = proc.MainWindowTitle;
                    appName = !string.IsNullOrWhiteSpace(proc.ProcessName) ? FriendlyProcessName(proc.ProcessName) : "Desktop";
                    _ = title;
                }
                catch { }
            }
        }

        var screens = ScreenGeometry.AllScreens();
        var screenFrames = screens.Select(s => s.PhysicalBounds).ToList();

        var cursor = Win32Native.GetCursorPos(out var pt)
            ? new PointD(pt.X, pt.Y)
            : PointD.Zero;

        bool isSelf = targetPid == Environment.ProcessId;
        var appState = await _axWorker.ReadAppAsync(targetPid, targetHwnd, windowClass, isSelf);

        var display = DisplayTarget(appState.WindowFrame, cursor, screens);
        var canvas = Canvas.Fitting(display, _settings.ScreenshotWidth);

        ct.ThrowIfCancellationRequested();
        var cancelFlag = new PerceptionCancelFlag();
        using var reg = ct.Register(cancelFlag.Cancel);

        Task<byte[]?> screenshotTask = includeScreenshot
            ? _capture.CaptureJpegAsync(display, canvas, startTick, ct)
            : Task.FromResult<byte[]?>(null);

        long deadlineTick = startTick + (long)(Stopwatch.Frequency * TraversalBudgetSeconds);
        Task<TraversalResult> traversalTask = appState.Responsive
            ? _axWorker.TraverseAsync(appState, targetPid, display, screenFrames, deadlineTick, cancelFlag)
            : Task.FromResult(new TraversalResult(Array.Empty<ResolvedElement>(), true));

        await Task.WhenAll(screenshotTask, traversalTask);

        var traversal = traversalTask.Result;
        byte[]? jpeg = screenshotTask.Result;
        int elapsedMs = (int)Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;

        var observation = new ScreenObservation(
            appName: appName,
            bundleId: bundleId,
            pid: targetPid,
            windowTitle: appState.WindowTitle,
            canvas: canvas,
            elements: traversal.Elements.Select(r => r.Info).ToList(),
            cursor: cursor,
            screenshotJpeg: jpeg,
            runningApps: RunningAppNames(appName),
            truncated: traversal.Truncated,
            accessibilityAvailable: appState.Responsive,
            screenRecordingAvailable: !includeScreenshot || jpeg is not null,
            captureMilliseconds: elapsedMs,
            timestamp: DateTimeOffset.Now);

        if (sequence > _publishedObservation)
        {
            _publishedObservation = sequence;
            LastObservation = observation;
            CurrentCanvas = canvas;
            _resolvedElements = traversal.Elements.ToDictionary(r => r.Info.Id);
        }

        return observation;
    }

    public async Task<string> DebugDumpAsync(bool includeScreenshot = false)
    {
        var obs = await ObserveAsync(includeScreenshot);
        return ObservationFormatter.Format(obs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _capture.Dispose();
        _axWorker.Dispose();
    }

    private void OnForegroundChanged(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        TrackForeground(hwnd);
    }

    private void TrackForeground(nint hwnd)
    {
        if (hwnd == nint.Zero) return;
        Win32Native.GetWindowThreadProcessId(hwnd, out int pid);
        if (pid <= 0 || pid == Environment.ProcessId) return;
        ActuationWindows.RememberExternalForeground(hwnd);
        _lastExternalHwnd = hwnd;
        _lastExternalPid = pid;
        _axWorker.Prepare(pid, ReadWindowClass(hwnd));
    }

    private nint TargetWindowHandle()
    {
        nint fg = Win32Native.GetForegroundWindow();
        if (fg != nint.Zero)
        {
            Win32Native.GetWindowThreadProcessId(fg, out int pid);
            if (pid > 0 && pid != Environment.ProcessId && Win32Native.IsWindowVisible(fg))
            {
                ActuationWindows.RememberExternalForeground(fg);
                _lastExternalHwnd = fg;
                _lastExternalPid = pid;
                return fg;
            }
        }
        if (_lastExternalHwnd != nint.Zero && Win32Native.IsWindowVisible(_lastExternalHwnd))
        {
            Win32Native.GetWindowThreadProcessId(_lastExternalHwnd, out int lastPid);
            if (lastPid == _lastExternalPid) return _lastExternalHwnd;
        }
        return nint.Zero;
    }

    private static RectD DisplayTarget(RectD? windowFrame, PointD cursor, IReadOnlyList<ScreenDescriptor> screens)
    {
        if (screens.Count == 0) return Canvas.Unknown.DisplayFrame;

        if (windowFrame is { Width: > 0, Height: > 0 } wf)
        {
            var center = wf.Center;
            foreach (var s in screens)
            {
                if (s.PhysicalBounds.Contains(center))
                    return s.PhysicalBounds;
            }
            ScreenDescriptor? best = null;
            double bestArea = 0;
            foreach (var s in screens)
            {
                var overlap = wf.Intersection(s.PhysicalBounds);
                double area = overlap.Width * overlap.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = s;
                }
            }
            if (best is not null) return best.Value.PhysicalBounds;
        }

        foreach (var s in screens)
        {
            if (s.PhysicalBounds.InsetBy(-1, -1).Contains(cursor))
                return s.PhysicalBounds;
        }

        var primary = screens.FirstOrDefault(s => s.IsPrimary);
        return primary.DeviceName is not null ? primary.PhysicalBounds : screens[0].PhysicalBounds;
    }

    private static List<string> RunningAppNames(string currentAppName)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(currentAppName) && currentAppName != "Desktop")
        {
            seen.Add(currentAppName);
            list.Add(currentAppName);
        }

        int ownPid = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == ownPid) continue;
                if (p.MainWindowHandle == nint.Zero) continue;
                string name = FriendlyProcessName(p.ProcessName);
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                    list.Add(name);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return list;
    }

    private static string FriendlyProcessName(string processName) => processName.ToLowerInvariant() switch
    {
        "msedge" => "Microsoft Edge",
        "chrome" => "Google Chrome",
        "firefox" => "Firefox",
        "explorer" => "File Explorer",
        "notepad" => "Notepad",
        "calc" or "calculatorapp" => "Calculator",
        "windowsterminal" or "wt" => "Windows Terminal",
        "code" => "Visual Studio Code",
        "olk" or "outlook" => "Outlook",
        "systemsettings" => "Settings",
        "applicationframehost" => "Windows App",
        "taskmgr" => "Task Manager",
        "mspaint" => "Paint",
        _ => processName
    };

    private static string? ReadWindowClass(nint hwnd)
    {
        var sb = new StringBuilder(128);
        int len = Win32Native.GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : null;
    }
}
