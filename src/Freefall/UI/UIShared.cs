using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Freefall.Contracts;
using Freefall.SystemServices;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;

namespace Freefall.UI;

internal static class BrandColors
{
    public static readonly WpfColor Accent = Brand.Accent;
    public static readonly WpfColor AccentSoft = Brand.AccentSoft;
    public static readonly SolidColorBrush AccentBrush = Frozen(new SolidColorBrush(Accent));
    public static readonly SolidColorBrush AccentSoftBrush = Frozen(new SolidColorBrush(AccentSoft));

    public static readonly SolidColorBrush PanelBgTop = Frozen(new SolidColorBrush(WpfColor.FromArgb(226, 28, 28, 30)));
    public static readonly SolidColorBrush PanelBgBottom = Frozen(new SolidColorBrush(WpfColor.FromArgb(240, 15, 15, 17)));
    public static readonly SolidColorBrush PanelBorderTop = Frozen(new SolidColorBrush(WpfColor.FromArgb(56, 255, 255, 255)));
    public static readonly SolidColorBrush PanelBorderBottom = Frozen(new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255)));
    public static readonly SolidColorBrush CardFill = Frozen(new SolidColorBrush(WpfColor.FromArgb(16, 255, 255, 255)));
    public static readonly SolidColorBrush SubtleButtonFill = Frozen(new SolidColorBrush(WpfColor.FromArgb(22, 255, 255, 255)));
    public static readonly SolidColorBrush DividerBrush = Frozen(new SolidColorBrush(WpfColor.FromArgb(26, 255, 255, 255)));
    public static readonly SolidColorBrush ErrorFill = Frozen(new SolidColorBrush(WpfColor.FromArgb(30, 255, 69, 58)));
    public static readonly SolidColorBrush ErrorRed = Frozen(new SolidColorBrush(WpfColor.FromRgb(255, 69, 58)));
    public static readonly SolidColorBrush GreenOk = Frozen(new SolidColorBrush(WpfColor.FromRgb(52, 199, 89)));
    public static readonly SolidColorBrush WindowBg = Frozen(new SolidColorBrush(WpfColor.FromRgb(24, 24, 27)));
    public static readonly SolidColorBrush SectionBg = Frozen(new SolidColorBrush(WpfColor.FromRgb(34, 34, 38)));
    public static readonly SolidColorBrush SectionBorder = Frozen(new SolidColorBrush(WpfColor.FromArgb(30, 255, 255, 255)));
    public static readonly SolidColorBrush TextPrimary = Frozen(new SolidColorBrush(WpfColor.FromRgb(244, 244, 245)));
    public static readonly SolidColorBrush TextSecondary = Frozen(new SolidColorBrush(WpfColor.FromArgb(180, 244, 244, 245)));
    public static readonly SolidColorBrush TextTertiary = Frozen(new SolidColorBrush(WpfColor.FromArgb(120, 244, 244, 245)));
    public static readonly WpfFontFamily MonoFont = new("Consolas, Cascadia Mono, Courier New");
    public static readonly WpfFontFamily SansFont = new("Segoe UI Variable Text, Segoe UI");

    public static SolidColorBrush Frozen(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    public static WpfColor ContrastTextColor(WpfColor bg)
    {
        // WCAG relative luminance
        static double Linearize(byte c)
        {
            double s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        double lum = 0.2126 * Linearize(bg.R) + 0.7152 * Linearize(bg.G) + 0.0722 * Linearize(bg.B);
        return lum > 0.19 ? WpfColor.FromRgb(18, 18, 20) : Colors.White;
    }
}

internal static class Win32WindowHelper
{
    public static void ApplyExcludeFromCapture(Window window)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero) return;
        Win32Native.SetWindowDisplayAffinity(hwnd, Win32Native.WDA_EXCLUDEFROMCAPTURE);
    }

    public static void ApplyToolWindowStyle(Window window, bool nonActivating, bool clickThrough)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero) return;
        nint ex = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE);
        ex |= Win32Native.WS_EX_TOOLWINDOW;
        if (nonActivating) ex |= Win32Native.WS_EX_NOACTIVATE;
        if (clickThrough) ex |= Win32Native.WS_EX_TRANSPARENT | Win32Native.WS_EX_LAYERED;
        else ex &= ~Win32Native.WS_EX_TRANSPARENT;
        Win32Native.SetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE, ex);
        Win32Native.SetWindowDisplayAffinity(hwnd, Win32Native.WDA_EXCLUDEFROMCAPTURE);
    }

    public static void SetClickThrough(Window window, bool clickThrough)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero) return;
        nint ex = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE);
        if (clickThrough) ex |= Win32Native.WS_EX_TRANSPARENT;
        else ex &= ~Win32Native.WS_EX_TRANSPARENT;
        Win32Native.SetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE, ex);
    }

    public static void RenderWindowToPng(Window window, string outputPath, WpfColor? fallbackBackground = null)
    {
        bool wasVisible = window.IsVisible;
        double savedLeft = window.Left;
        double savedTop = window.Top;
        bool savedShowInTaskbar = window.ShowInTaskbar;
        bool savedShowActivated = window.ShowActivated;

        if (!wasVisible)
        {
            // Showing briefly off-screen ensures WPF instantiates all control templates and visual trees.
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Left = -20000;
            window.Top = -20000;
            window.Show();
        }

        if (double.IsNaN(window.Width) || window.Width <= 0) window.Width = 560;
        window.Measure(new System.Windows.Size(window.Width, double.PositiveInfinity));
        double h = !double.IsNaN(window.Height) && window.Height > 0
            ? window.Height
            : Math.Max(60, window.DesiredSize.Height);
        window.Arrange(new Rect(0, 0, window.Width, h));
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);

        int pw = Math.Max(1, (int)Math.Ceiling(window.ActualWidth > 0 ? window.ActualWidth : window.Width));
        int ph = Math.Max(1, (int)Math.Ceiling(window.ActualHeight > 0 ? window.ActualHeight : h));

        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        if (fallbackBackground is { } bg)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(0, 0, pw, ph));
            }
            rtb.Render(dv);
        }

        if (window.Content is Visual rootVisual)
            rtb.Render(rootVisual);
        else
            rtb.Render(window);

        if (!wasVisible)
        {
            window.Hide();
            window.Left = savedLeft;
            window.Top = savedTop;
            window.ShowInTaskbar = savedShowInTaskbar;
            window.ShowActivated = savedShowActivated;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }
}

internal static class CommandHighlightHelper
{
    public static void PopulateRichText(TextBlock tb, string text, WpfBrush foreground)
    {
        tb.Inlines.Clear();
        tb.Foreground = foreground;
        int idx = 0;
        while (idx < text.Length)
        {
            int start = text.IndexOf('`', idx);
            if (start < 0)
            {
                tb.Inlines.Add(new Run(text[idx..]));
                break;
            }
            if (start > idx)
                tb.Inlines.Add(new Run(text[idx..start]));

            int end = text.IndexOf('`', start + 1);
            if (end < 0)
            {
                tb.Inlines.Add(new Run(text[start..]));
                break;
            }

            string code = text[(start + 1)..end];
            var run = new Run($" {code} ")
            {
                FontFamily = BrandColors.MonoFont,
                Background = BrandColors.SubtleButtonFill,
                Foreground = BrandColors.TextPrimary
            };
            tb.Inlines.Add(run);
            idx = end + 1;
        }
    }
}
