using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.UI;
using FreefallCore;

namespace Freefall.Tests;

public sealed class PerceptionAndCaptureTests
{
    [Fact]
    public void ScreenGeometryEnumeratesDisplaysAndMapsCoordinates()
    {
        var screens = ScreenGeometry.AllScreens();
        AssertEx.True(screens.Count >= 1, "Expected at least one Windows monitor.");

        var primary = AssertEx.NotNull(ScreenGeometry.PrimaryScreen());
        AssertEx.True(primary.PhysicalBounds.Width > 100);
        AssertEx.True(primary.PhysicalBounds.Height > 100);
        AssertEx.True(primary.DpiScale >= 1.0);

        var center = primary.PhysicalBounds.Center;
        var containing = ScreenGeometry.ScreenContaining(center);
        AssertEx.NotNull(containing);

        var dip = ScreenGeometry.PhysicalToDip(new PointD(200, 100), 2.0);
        AssertEx.Equal(100.0, dip.X);
        AssertEx.Equal(50.0, dip.Y);
    }

    [Fact]
    public async Task ScreenCaptureCapturesValidJpegAndRespectsDisplayExclusionAffinity()
    {
        var primary = AssertEx.NotNull(ScreenGeometry.PrimaryScreen());
        var canvas = Canvas.Fitting(primary.PhysicalBounds, 1280);

        using var capture = new PerceptionScreenCapture();
        capture.Start();

        byte[] baseline = AssertEx.NotNull(
            await capture.CaptureJpegAsync(primary.PhysicalBounds, canvas, Stopwatch.GetTimestamp(), CancellationToken.None));
        AssertEx.True(baseline.Length > 2000, $"Unexpectedly tiny JPEG capture ({baseline.Length} bytes).");
        AssertEx.Equal((byte)0xFF, baseline[0]);
        AssertEx.Equal((byte)0xD8, baseline[1]);
        AssertEx.Equal((byte)0xFF, baseline[^2]);
        AssertEx.Equal((byte)0xD9, baseline[^1]);

        // Decode baseline image dimensions against canvas
        using (var ms = new MemoryStream(baseline))
        {
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = dec.Frames[0];
            AssertEx.Equal((int)Math.Round(canvas.Size.Width), frame.PixelWidth);
            AssertEx.Equal((int)Math.Round(canvas.Size.Height), frame.PixelHeight);
        }

        // Open an excluded bright magenta window on primary monitor and verify DWM omits it from BitBlt
        var scale = primary.DpiScale > 0 ? primary.DpiScale : 1.0;
        double winDipLeft = primary.PhysicalBounds.X / scale + 120;
        double winDipTop = primary.PhysicalBounds.Y / scale + 120;

        var excludedWindow = new Window
        {
            Title = "Excluded Probe Window",
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            Width = 220,
            Height = 220,
            Left = winDipLeft,
            Top = winDipTop,
            Background = new SolidColorBrush(Color.FromRgb(255, 0, 255)) // neon magenta
        };
        excludedWindow.SourceInitialized += (_, _) => Win32WindowHelper.ApplyExcludeFromCapture(excludedWindow);

        try
        {
            excludedWindow.Show();
            await Task.Delay(250);

            capture.InvalidateDisplays();
            byte[] shot = AssertEx.NotNull(await capture.CaptureJpegAsync(
                primary.PhysicalBounds, canvas, Stopwatch.GetTimestamp(), CancellationToken.None));

            using var ms = new MemoryStream(shot);
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = dec.Frames[0];
            int stride = frame.PixelWidth * 4;
            byte[] pixels = new byte[stride * frame.PixelHeight];
            var conv = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            conv.CopyPixels(pixels, stride, 0);

            // Sample pixel near center of excluded window mapped to canvas coords
            double physCenterX = (winDipLeft + 110) * scale;
            double physCenterY = (winDipTop + 110) * scale;
            var canvasPt = canvas.ToCanvas(new PointD(physCenterX, physCenterY));
            int px = Math.Clamp((int)Math.Round(canvasPt.X), 0, frame.PixelWidth - 1);
            int py = Math.Clamp((int)Math.Round(canvasPt.Y), 0, frame.PixelHeight - 1);
            int offset = py * stride + px * 4;
            byte b = pixels[offset];
            byte g = pixels[offset + 1];
            byte r = pixels[offset + 2];

            bool isPureMagenta = r > 220 && g < 35 && b > 220;
            AssertEx.False(isPureMagenta, $"WDA_EXCLUDEFROMCAPTURE failed: sampled pixel at ({px},{py}) was neon magenta ({r},{g},{b}).");
        }
        finally
        {
            excludedWindow.Close();
        }
    }

    [Fact]
    public void DocumentControlTypeMapsNativeFrameworksToTextAreaAndBrowsersToWebArea()
    {
        var (win32Role, _) = PerceptionAXSupport.MapControlType(
            UiaIds.DocumentControlTypeId, null, "document", false, false, false, false, "Win32");
        AssertEx.Equal("AXTextArea", win32Role);

        var (wpfRole, _) = PerceptionAXSupport.MapControlType(
            UiaIds.DocumentControlTypeId, null, "document", false, false, false, false, "WPF");
        AssertEx.Equal("AXTextArea", wpfRole);

        var (chromeRole, _) = PerceptionAXSupport.MapControlType(
            UiaIds.DocumentControlTypeId, null, "document", false, false, false, false, "Chrome");
        AssertEx.Equal("AXWebArea", chromeRole);

        var (chromeTextboxRole, _) = PerceptionAXSupport.MapControlType(
            UiaIds.DocumentControlTypeId, "textbox", "document", false, false, false, false, "Chrome");
        AssertEx.Equal("AXTextArea", chromeTextboxRole);

        var (geckoRole, _) = PerceptionAXSupport.MapControlType(
            UiaIds.DocumentControlTypeId, "document", "document", false, false, false, false, "Gecko");
        AssertEx.Equal("AXWebArea", geckoRole);
    }
}
