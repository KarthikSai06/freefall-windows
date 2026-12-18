using System;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Actuation;

internal readonly record struct ResolvedKey(ushort VirtualKey, ushort ScanCode, bool IsExtended, bool AddShift);

/// <summary>
/// Resolves key combos to Windows Virtual-Key codes and hardware scan codes using the active foreground thread's HKL.
/// </summary>
internal sealed class ActuationKeyboardLayout
{
    public static readonly ActuationKeyboardLayout Shared = new();

    private nint _currentHkl;

    public void RefreshIfNeeded()
    {
        nint fg = Win32Native.GetForegroundWindow();
        uint tid = fg != nint.Zero ? Win32Native.GetWindowThreadProcessId(fg, out _) : 0;
        _currentHkl = Win32Native.GetKeyboardLayout(tid);
    }

    public ResolvedKey? Resolve(KeyCombo combo)
    {
        string key = combo.Key;
        nint hkl = _currentHkl;

        // For single printable characters, ask the active foreground thread's keyboard layout via VkKeyScanExW
        if (key.Length == 1)
        {
            char ch = key[0];
            short scan = Win32Native.VkKeyScanExW(ch, hkl);
            if (scan != -1)
            {
                ushort vk = (ushort)(scan & 0xFF);
                int shiftState = (scan >> 8) & 0xFF;
                bool needsShift = (shiftState & 1) != 0 && (shiftState & 6) == 0;
                // Avoid forcing Shift for digit shortcuts (e.g. Ctrl+1 on AZERTY)
                bool isDigit = ch is >= '0' and <= '9';
                bool addShift = needsShift && !isDigit;
                ushort sc = (ushort)Win32Native.MapVirtualKeyExW(vk, Win32Native.MAPVK_VK_TO_VSC, hkl);
                return new ResolvedKey(vk, sc, false, addShift);
            }
        }

        if (KeyCodes.KeyCodeFor(key) is { } fallbackVk)
        {
            ushort sc = (ushort)Win32Native.MapVirtualKeyExW(fallbackVk, Win32Native.MAPVK_VK_TO_VSC, hkl);
            bool extended = KeyCodes.IsExtendedKey(key);
            return new ResolvedKey(fallbackVk, sc, extended, false);
        }

        return null;
    }

    public bool TryResolvePrintable(
        char ch,
        out ushort vk,
        out ushort scanCode,
        out bool needsShift,
        out ushort shiftScanCode)
    {
        vk = 0;
        scanCode = 0;
        needsShift = false;
        shiftScanCode = 0;

        nint hkl = _currentHkl;
        short scan = Win32Native.VkKeyScanExW(ch, hkl);
        if (scan == -1) return false;

        int shiftState = (scan >> 8) & 0xFF;
        // AltGr (Ctrl+Alt) or Control modifiers are routed through KEYEVENTF_UNICODE fallback
        if ((shiftState & 6) != 0) return false;

        vk = (ushort)(scan & 0xFF);
        // Avoid dead keys on international layouts where raw VK composes the next char
        if ((Win32Native.MapVirtualKeyExW(vk, Win32Native.MAPVK_VK_TO_CHAR, hkl) & 0x80000000u) != 0)
            return false;

        bool capsLockOn = (Win32Native.GetKeyState(Win32Native.VK_CAPITAL) & 1) != 0;
        if (capsLockOn && char.IsLetter(ch))
            return false;

        needsShift = (shiftState & 1) != 0;
        scanCode = (ushort)Win32Native.MapVirtualKeyExW(vk, Win32Native.MAPVK_VK_TO_VSC, hkl);
        shiftScanCode = (ushort)Win32Native.MapVirtualKeyExW(Win32Native.VK_SHIFT, Win32Native.MAPVK_VK_TO_VSC, hkl);
        return true;
    }
}
