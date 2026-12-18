using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using FreefallCore;
using WinFormsScreen = System.Windows.Forms.Screen;

namespace Freefall.Contracts;

public static class FreefallPaths
{
    public static string DataDirectory
    {
        get
        {
            string directory = ClaudeCLI.ResolveDataDirectory();
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}

public static class Brand
{
    public const string Name = "Freefall";
    public static readonly System.Windows.Media.Color Accent = System.Windows.Media.Color.FromRgb(255, 107, 41); // sRGB (1.0, 0.42, 0.16)
    public static readonly System.Windows.Media.Color AccentSoft = System.Windows.Media.Color.FromArgb(46, 255, 107, 41); // ~0.18 alpha
    public static readonly System.Drawing.Color AccentDrawing = System.Drawing.Color.FromArgb(255, 255, 107, 41);
}

public static class SyntheticInput
{
    /// <summary>"FREE" marker written to SendInput dwExtraInfo so UserActivityMonitor ignores our own synthetic input.</summary>
    public static readonly nuint EventTag = 0x4652_4545;
    public static long LastPostTickMs { get; set; }
}

public readonly record struct ScreenDescriptor(string DeviceName, RectD PhysicalBounds, RectD WorkingArea, bool IsPrimary, double DpiScale);

public static class ScreenGeometry
{
    public static IReadOnlyList<ScreenDescriptor> AllScreens()
    {
        var list = new List<ScreenDescriptor>();
        foreach (var s in WinFormsScreen.AllScreens)
        {
            var b = s.Bounds;
            var w = s.WorkingArea;
            double scale = Freefall.SystemServices.Win32Native.GetDpiScaleForRect(b.Left, b.Top, b.Right, b.Bottom);
            list.Add(new ScreenDescriptor(
                s.DeviceName,
                new RectD(b.X, b.Y, b.Width, b.Height),
                new RectD(w.X, w.Y, w.Width, w.Height),
                s.Primary,
                scale));
        }
        return list;
    }

    public static ScreenDescriptor? ScreenContaining(PointD physicalPoint)
    {
        var screens = AllScreens();
        foreach (var s in screens)
        {
            if (s.PhysicalBounds.InsetBy(-1, -1).Contains(physicalPoint))
                return s;
        }
        return null;
    }

    public static ScreenDescriptor? PrimaryScreen()
    {
        var screens = AllScreens();
        return screens.FirstOrDefault(s => s.IsPrimary) is { DeviceName: not null } primary
            ? primary
            : (screens.Count > 0 ? screens[0] : null);
    }

    public static PointD PhysicalToDip(PointD p, double dpiScale) =>
        new(p.X / dpiScale, p.Y / dpiScale);

    public static RectD PhysicalToDip(RectD r, double dpiScale) =>
        new(r.X / dpiScale, r.Y / dpiScale, r.Width / dpiScale, r.Height / dpiScale);
}

public sealed record ResolvedElement(UIElementInfo Info, object? NativeElement, nint Hwnd, int Pid);

public sealed record ResolvedAnnotation(
    AnnotationKind Kind,
    RectD? Rect = null,
    IReadOnlyList<PointD>? Points = null,
    string? Label = null,
    System.Windows.Media.Color? Color = null);

public interface IElementResolving
{
    ResolvedElement? Resolve(int elementId);
    Canvas CurrentCanvas { get; }
    ScreenObservation? LastObservation { get; }
}

public sealed record AgentPointerMoveEventArgs(PointD TargetPhysicalPoint, double DurationSeconds);

public interface IOverlayPresenting
{
    event EventHandler<AgentPointerMoveEventArgs>? PointerWillMove;
    Guid ShowAnnotation(ResolvedAnnotation annotation);
    void RemoveAnnotation(Guid id);
    void ClearAnnotations();
    void MoveAgentCursor(PointD point, double durationSeconds);
    void ShowClickRipple(PointD point);
    void HideAgentCursor();
    void SetWorking(bool working);
}

public interface IPanelDelegate
{
    void PanelSubmitted(string text);
    void PanelRequestedStop();
    void PanelToggledVoice();
    void PanelRequestedNewConversation();
    void PanelRequestedSettings();
    void PanelSelectedModel(string modelId);
}

public interface IPanelPresenting : IAgentUI
{
    IPanelDelegate? Delegate { get; set; }
    bool IsVisible { get; }
    void Show();
    void Hide();
    void Toggle();
    void FocusInput();
    void SetListening(bool listening);
    void SetVoiceLevel(float level);
    void SetLiveTranscript(string? text);
    void SetModel(string modelId);
    void SetSetupHint(string? text);
}

public interface ISpeechListening
{
    bool IsListening { get; }
    Action<string>? OnPartial { get; set; }
    Action<string>? OnUtterance { get; set; }
    Action<float>? OnLevel { get; set; }
    Action<string>? OnError { get; set; }
    Task StartAsync();
    void Stop();
}

public interface IUserActivityMonitoring
{
    bool AgentActive { get; set; }
    Action? OnUserTakeover { get; set; }
    Action? OnUserIdle { get; set; }
    Action? OnDoubleEscape { get; set; }
    void Start();
    void Stop();
}

public enum PermissionKind
{
    ScreenRecording,
    Accessibility,
    Microphone,
    SpeechRecognition
}

public enum PermissionState
{
    Granted,
    Denied,
    NotDetermined
}

public interface IPermissionsProviding
{
    PermissionState State(PermissionKind kind);
    Task<PermissionState> RequestAsync(PermissionKind kind);
    void OpenSystemSettings(PermissionKind kind);
}
