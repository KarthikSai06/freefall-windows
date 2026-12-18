using System;
using System.Diagnostics;
using System.Security.Principal;
using System.Threading.Tasks;
using Freefall.Contracts;
using Microsoft.Win32;

namespace Freefall.SystemServices;

public sealed class PermissionsManager : IPermissionsProviding
{
    public static bool IsProcessElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    public PermissionState State(PermissionKind kind) => kind switch
    {
        // UI Automation and Screen Capture work on standard-integrity Windows apps without TCC prompts.
        PermissionKind.ScreenRecording => PermissionState.Granted,
        PermissionKind.Accessibility => PermissionState.Granted,
        PermissionKind.Microphone => CheckMicrophoneState(),
        PermissionKind.SpeechRecognition => CheckSpeechState(),
        _ => PermissionState.Denied
    };

    public Task<PermissionState> RequestAsync(PermissionKind kind)
    {
        var current = State(kind);
        if (current != PermissionState.Granted)
        {
            OpenSystemSettings(kind);
        }
        return Task.FromResult(State(kind));
    }

    public void OpenSystemSettings(PermissionKind kind)
    {
        string uri = kind switch
        {
            PermissionKind.ScreenRecording => "ms-settings:display",
            PermissionKind.Accessibility => "ms-settings:easeofaccess",
            PermissionKind.Microphone => "ms-settings:privacy-microphone",
            PermissionKind.SpeechRecognition => "ms-settings:privacy-speech",
            _ => "ms-settings:"
        };
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch { }
    }

    private static PermissionState CheckMicrophoneState()
    {
        try
        {
            // Check global desktop microphone consent in Registry first
            using var cu = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone");
            string? val = cu?.GetValue("Value") as string;
            if (string.Equals(val, "Deny", StringComparison.OrdinalIgnoreCase))
                return PermissionState.Denied;

            using var cuNonPkg = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged");
            string? nonPkgVal = cuNonPkg?.GetValue("Value") as string;
            if (string.Equals(nonPkgVal, "Deny", StringComparison.OrdinalIgnoreCase))
                return PermissionState.Denied;

            if (Win32Native.waveInGetNumDevs() == 0)
                return PermissionState.NotDetermined;

            return PermissionState.Granted;
        }
        catch
        {
            return Win32Native.waveInGetNumDevs() > 0 ? PermissionState.Granted : PermissionState.NotDetermined;
        }
    }

    private static PermissionState CheckSpeechState()
    {
        try
        {
            bool hasSapi = Type.GetTypeFromProgID("SAPI.SpInprocRecognizer") is not null ||
                           Type.GetTypeFromProgID("SAPI.SpSharedRecognizer") is not null;
            if (!hasSapi) return PermissionState.Denied;
            return CheckMicrophoneState() == PermissionState.Denied
                ? PermissionState.Denied
                : PermissionState.Granted;
        }
        catch
        {
            return PermissionState.NotDetermined;
        }
    }
}
