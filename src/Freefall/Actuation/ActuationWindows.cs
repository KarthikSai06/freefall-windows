using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Actuation;

/// <summary>
/// Manages yielding focus from Freefall's floating panel back to external apps and temporarily making
/// Freefall windows mouse-transparent during synthetic clicks/drags.
/// </summary>
internal static class ActuationWindows
{
    private static nint _lastExternalHwnd;

    private static int _lastExternalPid;

    public static void RememberExternalForeground(nint hwnd)
    {
        if (hwnd == nint.Zero || !Win32Native.IsWindowVisible(hwnd)) return;
        Win32Native.GetWindowThreadProcessId(hwnd, out int pid);
        if (pid <= 0 || pid == Environment.ProcessId) return;
        _lastExternalHwnd = hwnd;
        _lastExternalPid = pid;
    }

    public static bool ExternalHasFocus()
    {
        nint hwnd = Win32Native.GetForegroundWindow();
        if (hwnd == nint.Zero) return false;
        Win32Native.GetWindowThreadProcessId(hwnd, out int pid);
        return pid > 0 && pid != Environment.ProcessId;
    }

    public static bool ResignKeyFocus()
    {
        if (ExternalHasFocus() || _lastExternalHwnd == nint.Zero ||
            !Win32Native.IsWindowVisible(_lastExternalHwnd)) return false;
        Win32Native.GetWindowThreadProcessId(_lastExternalHwnd, out int pid);
        return pid == _lastExternalPid && Win32Native.SetForegroundWindow(_lastExternalHwnd);
    }

    public static List<nint> LetMouseThrough(IReadOnlyList<PointD> physicalPoints)
    {
        var modified = new List<nint>();
        var app = Application.Current;
        if (app is null || physicalPoints.Count == 0) return modified;

        foreach (Window win in app.Windows)
        {
            if (!win.IsVisible) continue;
            nint hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == nint.Zero) continue;

            nint ex = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE);
            if ((ex & Win32Native.WS_EX_TRANSPARENT) != 0) continue;

            if (Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32Native.RECT rc, Marshal.SizeOf<Win32Native.RECT>()) != 0)
                continue;

            var bounds = new RectD(rc.Left, rc.Top, rc.Width, rc.Height);
            bool hit = false;
            foreach (var p in physicalPoints)
            {
                if (bounds.Contains(p)) { hit = true; break; }
            }
            if (hit)
            {
                Win32Native.SetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE, ex | Win32Native.WS_EX_TRANSPARENT);
                modified.Add(hwnd);
            }
        }
        return modified;
    }

    public static void RestoreMouse(IReadOnlyList<nint> hwnds)
    {
        foreach (nint hwnd in hwnds)
        {
            if (hwnd == nint.Zero) continue;
            nint ex = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE);
            Win32Native.SetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE, ex & ~Win32Native.WS_EX_TRANSPARENT);
        }
    }
}
