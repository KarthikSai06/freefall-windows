using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Freefall.Contracts;
using FreefallCore;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfCanvas = System.Windows.Controls.Canvas;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace Freefall.UI;

/// <summary>
/// Manages per-monitor transparent click-through WPF overlay windows (excluded from screen capture)
/// displaying working edge glow, gliding Freefall cursor badge, click ripples, and vector annotations.
/// </summary>
public sealed class OverlayController : IOverlayPresenting, IDisposable
{
    private sealed class ScreenOverlayWindow : Window
    {
        public ScreenDescriptor Screen { get; }
        public WpfCanvas RootCanvas { get; }
        public WpfCanvas AnnotationLayer { get; }
        public Grid EdgeGlowLayer { get; }
        public WpfCanvas CursorContainer { get; }
        public bool IsClosed { get; private set; }

        public ScreenOverlayWindow(ScreenDescriptor screen)
        {
            Screen = screen;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = WpfBrushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            IsHitTestVisible = false;

            double scale = screen.DpiScale > 0 ? screen.DpiScale : 1.0;
            Left = screen.PhysicalBounds.X / scale;
            Top = screen.PhysicalBounds.Y / scale;
            Width = screen.PhysicalBounds.Width / scale;
            Height = screen.PhysicalBounds.Height / scale;

            RootCanvas = new WpfCanvas { IsHitTestVisible = false };
            AnnotationLayer = new WpfCanvas { IsHitTestVisible = false };

            EdgeGlowLayer = BuildEdgeGlow(Width, Height);
            EdgeGlowLayer.Opacity = 0;

            CursorContainer = BuildCursorBadge();
            CursorContainer.Visibility = Visibility.Collapsed;
            CursorContainer.Opacity = 0;

            var host = new Grid { IsHitTestVisible = false };
            host.Children.Add(EdgeGlowLayer);
            host.Children.Add(AnnotationLayer);
            host.Children.Add(RootCanvas);
            host.Children.Add(CursorContainer);
            Content = host;

            Closed += (_, _) => IsClosed = true;
            SourceInitialized += (_, _) => Win32WindowHelper.ApplyToolWindowStyle(this, nonActivating: true, clickThrough: true);
        }

        private static Grid BuildEdgeGlow(double width, double height)
        {
            const double t = 14.0;
            var grid = new Grid { Width = width, Height = height, IsHitTestVisible = false };
            var edgeColor = WpfColor.FromArgb(128, BrandColors.Accent.R, BrandColors.Accent.G, BrandColors.Accent.B);

            Border MakeEdge(HorizontalAlignment ha, VerticalAlignment va, double w, double h, WpfPoint start, WpfPoint end) =>
                new()
                {
                    HorizontalAlignment = ha,
                    VerticalAlignment = va,
                    Width = w,
                    Height = h,
                    Background = new LinearGradientBrush(edgeColor, Colors.Transparent, start, end)
                };

            grid.Children.Add(MakeEdge(HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, t, new WpfPoint(0, 0), new WpfPoint(0, 1)));
            grid.Children.Add(MakeEdge(HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, t, new WpfPoint(0, 1), new WpfPoint(0, 0)));
            grid.Children.Add(MakeEdge(HorizontalAlignment.Left, VerticalAlignment.Stretch, t, double.NaN, new WpfPoint(0, 0), new WpfPoint(1, 0)));
            grid.Children.Add(MakeEdge(HorizontalAlignment.Right, VerticalAlignment.Stretch, t, double.NaN, new WpfPoint(1, 0), new WpfPoint(0, 0)));
            return grid;
        }

        private static WpfCanvas BuildCursorBadge()
        {
            var container = new WpfCanvas { IsHitTestVisible = false };
            var arrowGeo = Geometry.Parse("M 0,0 L 0,15 L 4,11.5 L 7,17 L 9,16 L 6,10.5 L 11,10.5 Z");
            var arrow = new Path
            {
                Data = arrowGeo,
                Fill = BrandColors.AccentBrush,
                Stroke = WpfBrushes.White,
                StrokeThickness = 1.25,
                StrokeLineJoin = PenLineJoin.Round,
                Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Opacity = 0.35, Color = Colors.Black }
            };
            container.Children.Add(arrow);

            var pill = new Border
            {
                Background = BrandColors.AccentBrush,
                BorderBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(217, 255, 255, 255))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 2, 7, 2),
                Child = new TextBlock
                {
                    Text = "Freefall",
                    FontFamily = BrandColors.SansFont,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrandColors.Frozen(new SolidColorBrush(BrandColors.ContrastTextColor(BrandColors.Accent)))
                }
            };
            WpfCanvas.SetLeft(pill, 13);
            WpfCanvas.SetTop(pill, 18);
            container.Children.Add(pill);
            return container;
        }
    }

    private readonly List<ScreenOverlayWindow> _windows = new();
    private readonly Dictionary<Guid, (ScreenOverlayWindow Win, UIElement Element)> _annotations = new();
    private CancellationTokenSource? _cursorHideCts;
    private bool _working;
    private bool _cursorVisible;
    private PointD _lastCursorPhysical;
    private bool _disposed;

    public event EventHandler<AgentPointerMoveEventArgs>? PointerWillMove;

    public void RebuildScreens()
    {
        ClearAnnotations();
        foreach (var w in _windows) w.Close();
        _windows.Clear();

        foreach (var screen in ScreenGeometry.AllScreens())
        {
            _windows.Add(new ScreenOverlayWindow(screen));
        }
    }

    public Guid ShowAnnotation(ResolvedAnnotation annotation)
    {
        EnsureWindows();
        var id = Guid.NewGuid();
        var targetScreen = PickWindowForAnnotation(annotation);
        if (targetScreen is null) return id;

        var visual = OverlayDrawing.BuildVisual(annotation, targetScreen.Screen.PhysicalBounds, targetScreen.Screen.DpiScale);
        targetScreen.AnnotationLayer.Children.Add(visual);
        _annotations[id] = (targetScreen, visual);
        EnsureWindowVisibility(targetScreen);
        return id;
    }

    public void RemoveAnnotation(Guid id)
    {
        if (!_annotations.Remove(id, out var entry)) return;
        FadeOutAndRemove(entry.Win.AnnotationLayer, entry.Element, entry.Win);
    }

    public void ClearAnnotations()
    {
        if (_annotations.Count == 0) return;
        foreach (var (_, entry) in _annotations.ToList())
        {
            FadeOutAndRemove(entry.Win.AnnotationLayer, entry.Element, entry.Win);
        }
        _annotations.Clear();
    }

    public void MoveAgentCursor(PointD physicalPoint, double durationSeconds)
    {
        EnsureWindows();
        PointerWillMove?.Invoke(this, new AgentPointerMoveEventArgs(physicalPoint, durationSeconds));

        var targetWin = WindowContaining(physicalPoint) ?? _windows.FirstOrDefault();
        if (targetWin is null) return;

        foreach (var w in _windows)
        {
            if (w != targetWin)
            {
                w.CursorContainer.Visibility = Visibility.Collapsed;
                EnsureWindowVisibility(w);
            }
        }

        double dpi = targetWin.Screen.DpiScale > 0 ? targetWin.Screen.DpiScale : 1.0;
        double targetX = (physicalPoint.X - targetWin.Screen.PhysicalBounds.X) / dpi;
        double targetY = (physicalPoint.Y - targetWin.Screen.PhysicalBounds.Y) / dpi;

        if (!_cursorVisible || targetWin.CursorContainer.Visibility != Visibility.Visible)
        {
            double startX = _cursorVisible
                ? (_lastCursorPhysical.X - targetWin.Screen.PhysicalBounds.X) / dpi
                : targetX;
            double startY = _cursorVisible
                ? (_lastCursorPhysical.Y - targetWin.Screen.PhysicalBounds.Y) / dpi
                : targetY;
            WpfCanvas.SetLeft(targetWin.CursorContainer, startX);
            WpfCanvas.SetTop(targetWin.CursorContainer, startY);
            targetWin.CursorContainer.Visibility = Visibility.Visible;
            targetWin.CursorContainer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
        }

        EnsureWindowVisibility(targetWin);

        if (durationSeconds > 0.005)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromSeconds(durationSeconds);
            targetWin.CursorContainer.BeginAnimation(WpfCanvas.LeftProperty, new DoubleAnimation(targetX, dur) { EasingFunction = ease });
            targetWin.CursorContainer.BeginAnimation(WpfCanvas.TopProperty, new DoubleAnimation(targetY, dur) { EasingFunction = ease });
        }
        else
        {
            targetWin.CursorContainer.BeginAnimation(WpfCanvas.LeftProperty, null);
            targetWin.CursorContainer.BeginAnimation(WpfCanvas.TopProperty, null);
            WpfCanvas.SetLeft(targetWin.CursorContainer, targetX);
            WpfCanvas.SetTop(targetWin.CursorContainer, targetY);
        }

        _cursorVisible = true;
        _lastCursorPhysical = physicalPoint;
        ScheduleCursorAutoHide(durationSeconds + 3.0);
    }

    public void ShowClickRipple(PointD physicalPoint)
    {
        EnsureWindows();
        var win = WindowContaining(physicalPoint);
        if (win is null) return;

        double dpi = win.Screen.DpiScale > 0 ? win.Screen.DpiScale : 1.0;
        double cx = (physicalPoint.X - win.Screen.PhysicalBounds.X) / dpi;
        double cy = (physicalPoint.Y - win.Screen.PhysicalBounds.Y) / dpi;

        const double size = 44.0;
        var st = new ScaleTransform(0.3, 0.3, size / 2.0, size / 2.0);
        var ellipse = new Ellipse
        {
            Width = size,
            Height = size,
            Fill = BrandColors.AccentSoftBrush,
            Stroke = BrandColors.AccentBrush,
            StrokeThickness = 2,
            Opacity = 0.9,
            RenderTransform = st
        };
        WpfCanvas.SetLeft(ellipse, cx - size / 2.0);
        WpfCanvas.SetTop(ellipse, cy - size / 2.0);
        win.RootCanvas.Children.Add(ellipse);
        EnsureWindowVisibility(win);

        var dur = TimeSpan.FromMilliseconds(350);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.3, 1.0, dur) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.3, 1.0, dur) { EasingFunction = ease });
        var fade = new DoubleAnimation(0.9, 0.0, dur) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (_disposed || win.IsClosed) return;
            win.RootCanvas.Children.Remove(ellipse);
            EnsureWindowVisibility(win);
        };
        ellipse.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public void HideAgentCursor()
    {
        _cursorHideCts?.Cancel();
        _cursorVisible = false;
        foreach (var win in _windows)
        {
            if (win.IsClosed || win.CursorContainer.Visibility != Visibility.Visible) continue;
            var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(200));
            anim.Completed += (_, _) =>
            {
                if (!_cursorVisible && !_disposed && !win.IsClosed)
                {
                    win.CursorContainer.Visibility = Visibility.Collapsed;
                    EnsureWindowVisibility(win);
                }
            };
            win.CursorContainer.BeginAnimation(UIElement.OpacityProperty, anim);
        }
    }

    public void SetWorking(bool working)
    {
        if (_working == working || _disposed) return;
        _working = working;
        EnsureWindows();

        foreach (var win in _windows)
        {
            if (win.IsClosed) continue;
            if (working)
            {
                EnsureWindowVisibility(win);
                var breathe = new DoubleAnimation(1.0, 0.45, TimeSpan.FromSeconds(1.8))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                win.EdgeGlowLayer.BeginAnimation(UIElement.OpacityProperty, breathe);
            }
            else
            {
                var off = new DoubleAnimation(0, TimeSpan.FromMilliseconds(250));
                off.Completed += (_, _) => EnsureWindowVisibility(win);
                win.EdgeGlowLayer.BeginAnimation(UIElement.OpacityProperty, off);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cursorHideCts?.Cancel();
        _cursorHideCts?.Dispose();
        foreach (var w in _windows)
        {
            if (!w.IsClosed) w.Close();
        }
        _windows.Clear();
    }

    private async void ScheduleCursorAutoHide(double delaySeconds)
    {
        _cursorHideCts?.Cancel();
        _cursorHideCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cursorHideCts = cts;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cts.Token);
            if (!cts.IsCancellationRequested && !_disposed) HideAgentCursor();
        }
        catch (OperationCanceledException) { }
    }

    private void FadeOutAndRemove(WpfCanvas layer, UIElement element, ScreenOverlayWindow win)
    {
        if (_disposed || win.IsClosed) return;
        var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(150));
        anim.Completed += (_, _) =>
        {
            if (_disposed || win.IsClosed) return;
            layer.Children.Remove(element);
            EnsureWindowVisibility(win);
        };
        element.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void EnsureWindows()
    {
        if (_windows.Count == 0 && !_disposed)
            RebuildScreens();
    }

    private void EnsureWindowVisibility(ScreenOverlayWindow win)
    {
        if (_disposed || win.IsClosed) return;
        bool hasContent = _working ||
                          win.AnnotationLayer.Children.Count > 0 ||
                          win.RootCanvas.Children.Count > 0 ||
                          win.CursorContainer.Visibility == Visibility.Visible;

        if (hasContent && !win.IsVisible)
            win.Show();
        else if (!hasContent && win.IsVisible)
            win.Hide();
    }

    private ScreenOverlayWindow? WindowContaining(PointD pt)
    {
        foreach (var w in _windows)
        {
            if (w.Screen.PhysicalBounds.InsetBy(-1, -1).Contains(pt)) return w;
        }
        return null;
    }

    private ScreenOverlayWindow? PickWindowForAnnotation(ResolvedAnnotation ann)
    {
        if (ann.Rect is { } r)
            return WindowContaining(r.Center) ?? _windows.FirstOrDefault();
        if (ann.Points is { Count: > 0 } pts)
            return WindowContaining(pts[0]) ?? _windows.FirstOrDefault();
        return _windows.FirstOrDefault(w => w.Screen.IsPrimary) ?? _windows.FirstOrDefault();
    }
}
