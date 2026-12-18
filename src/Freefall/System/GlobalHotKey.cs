using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Interop;
using Freefall.Contracts;

namespace Freefall.SystemServices;

/// <summary>
/// Registers a global Win32 hotkey (RegisterHotKey + MOD_NOREPEAT) on a hidden HwndSource message window.
/// </summary>
public sealed class GlobalHotKey : IDisposable
{
    private static readonly object RegistryLock = new();
    private static readonly Dictionary<int, Action> Handlers = new();
    private static int _nextId = 1;
    private static HwndSource? _messageWindow;
    private static int _registrationCount;

    private int _id;
    private bool _disposed;

    private GlobalHotKey(int id)
    {
        _id = id;
    }

    public static GlobalHotKey? Register(HotKeyPreset preset, Action handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));

        var (mods, vk) = preset.Win32KeySpec();

        lock (RegistryLock)
        {
            EnsureMessageWindow();
            if (_messageWindow is null || _messageWindow.Handle == nint.Zero)
                return null;

            int id = _nextId++;
            if (_nextId <= 0) _nextId = 1;

            bool ok = Win32Native.RegisterHotKey(
                _messageWindow.Handle,
                id,
                mods | Win32Native.MOD_NOREPEAT,
                vk);

            if (!ok) return null;

            Handlers[id] = handler;
            _registrationCount++;
            return new GlobalHotKey(id);
        }
    }

    public void Unregister()
    {
        lock (RegistryLock)
        {
            if (_id == 0) return;
            if (_messageWindow is not null && _messageWindow.Handle != nint.Zero)
            {
                Win32Native.UnregisterHotKey(_messageWindow.Handle, _id);
            }
            Handlers.Remove(_id);
            _id = 0;
            _registrationCount = Math.Max(0, _registrationCount - 1);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
    }

    private static void EnsureMessageWindow()
    {
        if (_messageWindow is not null && !_messageWindow.IsDisposed) return;
        var parameters = new HwndSourceParameters("FreefallHotKeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            Action? callback = null;
            lock (RegistryLock)
            {
                Handlers.TryGetValue(id, out callback);
            }
            if (callback is not null)
            {
                handled = true;
                callback();
            }
        }
        return nint.Zero;
    }
}
