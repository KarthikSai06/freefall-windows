using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Freefall.Contracts;
using FreefallCore;

namespace Freefall.SystemServices;

/// <summary>
/// Monitors real user mouse and keyboard input globally via Win32 low-level hooks (WH_MOUSE_LL, WH_KEYBOARD_LL),
/// ignoring Freefall's own synthetic input stamped with SyntheticInput.EventTag.
/// Detects double-Escape to abort and user takeover/idle grace timings to pause and resume the agent.
/// </summary>
public sealed class UserActivityMonitor : IUserActivityMonitoring, IDisposable
{
    public const double MovementThresholdPx = 6.0;
    public const double MovementMemorySeconds = 0.5;
    public const double IdleDelaySeconds = 1.2;
    public const double DoubleEscapeWindowSeconds = 1.0;

    private const uint VkEscape = 0x1B;
    private const uint LlkfUpMask = 0x80; // LLKHF_UP: bit 7 set on key release

    private readonly SynchronizationContext? _uiContext;
    private readonly Func<PointD, bool> _isInsideOwnWindow;

    private nint _mouseHook;
    private nint _keyboardHook;
    private Win32Native.LowLevelHookProc? _mouseProc;
    private Win32Native.LowLevelHookProc? _keyboardProc;

    private bool _agentActive;
    private bool _isTakenOver;
    private double _accumulatedMovement;
    private PointD? _lastMousePos;
    private long _lastMovementTimestamp;
    private long _lastRealInputTimestamp;
    private long _lastEscapeTimestamp;
    private bool _escapeIsDown;
    private CancellationTokenSource? _idleCts;
    private bool _disposed;

    public bool AgentActive
    {
        get => _agentActive;
        set
        {
            if (_agentActive == value) return;
            _agentActive = value;
            ResetTakeover();
        }
    }

    public Action? OnUserTakeover { get; set; }
    public Action? OnUserIdle { get; set; }
    public Action? OnDoubleEscape { get; set; }

    public UserActivityMonitor(Func<PointD, bool>? isInsideOwnWindow = null)
    {
        _uiContext = SynchronizationContext.Current;
        _isInsideOwnWindow = isInsideOwnWindow ?? DefaultIsInsideOwnWindow;
    }

    public void Start()
    {
        if (_disposed) return;
        if (_mouseHook == nint.Zero)
        {
            _mouseProc = MouseHookCallback;
            _mouseHook = Win32Native.SetWindowsHookExW(
                Win32Native.WH_MOUSE_LL,
                _mouseProc,
                Win32Native.GetModuleHandleW(null),
                0);
        }
        if (_keyboardHook == nint.Zero)
        {
            _keyboardProc = KeyboardHookCallback;
            _keyboardHook = Win32Native.SetWindowsHookExW(
                Win32Native.WH_KEYBOARD_LL,
                _keyboardProc,
                Win32Native.GetModuleHandleW(null),
                0);
        }
    }

    public void Stop()
    {
        if (_mouseHook != nint.Zero)
        {
            Win32Native.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = nint.Zero;
        }
        if (_keyboardHook != nint.Zero)
        {
            Win32Native.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = nint.Zero;
        }
        _mouseProc = null;
        _keyboardProc = null;
        ResetTakeover();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != nint.Zero)
        {
            var info = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);
            if (info.dwExtraInfo != SyntheticInput.EventTag)
            {
                int msg = wParam.ToInt32();
                var pt = new PointD(info.pt.X, info.pt.Y);
                DispatchToUI(() => HandleRealMouseEvent(msg, pt));
            }
        }
        return Win32Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != nint.Zero)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<Win32Native.KBDLLHOOKSTRUCT>(lParam);
            if (info.dwExtraInfo != SyntheticInput.EventTag)
            {
                bool isKeyUp = (msg is Win32Native.WM_KEYUP or Win32Native.WM_SYSKEYUP) || (info.flags & LlkfUpMask) != 0;
                uint vk = info.vkCode;
                if (isKeyUp)
                {
                    if (vk == VkEscape)
                        DispatchToUI(() => _escapeIsDown = false);
                }
                else if (msg is Win32Native.WM_KEYDOWN or Win32Native.WM_SYSKEYDOWN)
                {
                    DispatchToUI(() => HandleRealKeyDown(vk));
                }
            }
        }
        return Win32Native.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void HandleRealMouseEvent(int msg, PointD pt)
    {
        if (!_agentActive) return;
        if (_isInsideOwnWindow(pt)) return;

        long now = Stopwatch.GetTimestamp();

        if (msg == Win32Native.WM_MOUSEMOVE)
        {
            if (_isTakenOver)
            {
                _lastRealInputTimestamp = now;
                _lastMousePos = pt;
                return;
            }

            if (_lastMovementTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastMovementTimestamp, now).TotalSeconds > MovementMemorySeconds)
            {
                _accumulatedMovement = 0;
                _lastMousePos = null;
            }

            if (_lastMousePos is { } prev)
            {
                _accumulatedMovement += pt.DistanceTo(prev);
            }
            _lastMousePos = pt;
            _lastMovementTimestamp = now;

            if (_accumulatedMovement > MovementThresholdPx)
            {
                TriggerTakeover(now);
            }
        }
        else if (msg is Win32Native.WM_LBUTTONDOWN or Win32Native.WM_RBUTTONDOWN
                 or Win32Native.WM_MBUTTONDOWN or Win32Native.WM_MOUSEWHEEL or Win32Native.WM_MOUSEHWHEEL)
        {
            _lastMousePos = pt;
            TriggerTakeover(now);
        }
    }

    private void HandleRealKeyDown(uint vk)
    {
        long now = Stopwatch.GetTimestamp();

        if (vk == VkEscape)
        {
            if (_escapeIsDown) return; // Ignore auto-repeat while Escape is held
            _escapeIsDown = true;
            if (_lastEscapeTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastEscapeTimestamp, now).TotalSeconds <= DoubleEscapeWindowSeconds)
            {
                _lastEscapeTimestamp = 0;
                OnDoubleEscape?.Invoke();
            }
            else
            {
                _lastEscapeTimestamp = now;
            }
        }

        if (!_agentActive) return;

        // If focus is in one of Freefall's own windows (e.g. steering in Command Panel), do not treat typing as takeover
        if (IsForegroundOwnWindow()) return;

        TriggerTakeover(now);
    }

    private void TriggerTakeover(long now)
    {
        _lastRealInputTimestamp = now;
        if (_isTakenOver) return;

        _isTakenOver = true;
        _accumulatedMovement = 0;
        ScheduleIdleCheck();
        OnUserTakeover?.Invoke();
    }

    private async void ScheduleIdleCheck()
    {
        _idleCts?.Cancel();
        _idleCts?.Dispose();
        var cts = new CancellationTokenSource();
        _idleCts = cts;

        try
        {
            while (!cts.IsCancellationRequested && _isTakenOver)
            {
                double elapsed = Stopwatch.GetElapsedTime(_lastRealInputTimestamp).TotalSeconds;
                double remaining = IdleDelaySeconds - elapsed;
                if (remaining <= 0.01)
                {
                    EndTakeover();
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(remaining), cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void EndTakeover()
    {
        _idleCts?.Dispose();
        _idleCts = null;
        if (!_isTakenOver) return;
        _isTakenOver = false;
        _accumulatedMovement = 0;
        _lastMousePos = null;
        OnUserIdle?.Invoke();
    }

    private void ResetTakeover()
    {
        _idleCts?.Cancel();
        _idleCts?.Dispose();
        _idleCts = null;
        _isTakenOver = false;
        _accumulatedMovement = 0;
        _lastMousePos = null;
        _lastMovementTimestamp = 0;
        _lastRealInputTimestamp = 0;
    }

    private void DispatchToUI(Action action) => UiThreadDispatch.Run(_uiContext, action);

    private static bool IsForegroundOwnWindow()
    {
        nint fg = Win32Native.GetForegroundWindow();
        if (fg == nint.Zero) return false;
        Win32Native.GetWindowThreadProcessId(fg, out int pid);
        return pid == Environment.ProcessId;
    }

    private static bool DefaultIsInsideOwnWindow(PointD pt)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return false;
        foreach (Window win in app.Windows)
        {
            if (!win.IsVisible) continue;
            var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            if (hwnd == nint.Zero) continue;
            nint exStyle = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE);
            if ((exStyle & Win32Native.WS_EX_TRANSPARENT) != 0) continue;

            if (Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32Native.RECT r, Marshal.SizeOf<Win32Native.RECT>()) == 0)
            {
                if (pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom)
                    return true;
            }
        }
        return false;
    }
}
