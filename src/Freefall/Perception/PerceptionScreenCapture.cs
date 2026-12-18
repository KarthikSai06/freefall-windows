using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Perception;

/// <summary>
/// Captures desktop monitors in physical virtual-screen pixels using GDI BitBlt + cursor rendering.
/// Because all Freefall windows set SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE), DWM omits them
/// automatically from every capture. Maintains a lightweight warm background frame cache (5 fps) that
/// pauses after 5s idle, plus instantaneous on-demand capture when stale or display changes.
/// </summary>
internal sealed class PerceptionScreenCapture : IDisposable
{
    public const int JpegQuality = 55;
    public const int WarmFpsIntervalMs = 200;
    public const double IdleShutdownSeconds = 5.0;

    private readonly object _lock = new();
    private bool _isEnabled;
    private RectD _warmDisplay;
    private Canvas _warmCanvas;
    private byte[]? _warmPixels;
    private int _warmWidth;
    private int _warmHeight;
    private long _warmTimestamp;
    private long _lastRequestedTimestamp;

    private Timer? _warmTimer;
    private bool _capturingWarm;
    private bool _disposed;

    public void Start()
    {
        lock (_lock)
        {
            _isEnabled = true;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _isEnabled = false;
            _warmTimer?.Dispose();
            _warmTimer = null;
            _warmPixels = null;
        }
    }

    public void InvalidateDisplays()
    {
        lock (_lock)
        {
            _warmPixels = null;
            _warmTimestamp = 0;
        }
    }

    public void Prepare(RectD displayFrame, Canvas canvas)
    {
        lock (_lock)
        {
            if (!_isEnabled || _disposed) return;
            _warmDisplay = displayFrame;
            _warmCanvas = canvas;
            _lastRequestedTimestamp = Stopwatch.GetTimestamp();
            EnsureWarmTimerLocked();
        }
    }

    public Task<byte[]?> CaptureJpegAsync(RectD displayFrame, Canvas canvas, long notBeforeTick, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return null;

            byte[]? rawPixels = null;
            int w = 0, h = 0;
            bool needWarmStart = false;

            lock (_lock)
            {
                if (!_isEnabled || _disposed) return null;
                _lastRequestedTimestamp = Stopwatch.GetTimestamp();

                if (_warmPixels is not null &&
                    _warmDisplay == displayFrame &&
                    _warmWidth == (int)Math.Round(displayFrame.Width) &&
                    _warmHeight == (int)Math.Round(displayFrame.Height) &&
                    _warmTimestamp >= notBeforeTick)
                {
                    rawPixels = _warmPixels;
                    w = _warmWidth;
                    h = _warmHeight;
                }
                else
                {
                    _warmDisplay = displayFrame;
                    _warmCanvas = canvas;
                    needWarmStart = true;
                }
            }

            if (needWarmStart)
            {
                if (TryCaptureRawScreen(displayFrame, out rawPixels, out w, out h))
                {
                    lock (_lock)
                    {
                        if (!_isEnabled || _disposed || _warmDisplay != displayFrame) return null;
                        _warmPixels = rawPixels;
                        _warmWidth = w;
                        _warmHeight = h;
                        _warmTimestamp = Stopwatch.GetTimestamp();
                        EnsureWarmTimerLocked();
                    }
                }
            }

            if (rawPixels is null || w <= 0 || h <= 0 || ct.IsCancellationRequested)
                return null;

            return EncodeBgraToJpeg(rawPixels, w, h, canvas.Size);
        }, ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void EnsureWarmTimerLocked()
    {
        _warmTimer ??= new Timer(WarmTick, null, 0, WarmFpsIntervalMs);
    }

    private void WarmTick(object? _)
    {
        RectD display;
        lock (_lock)
        {
            if (!_isEnabled || _disposed) return;
            if (_capturingWarm) return;
            if (_lastRequestedTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastRequestedTimestamp).TotalSeconds > IdleShutdownSeconds)
            {
                _warmTimer?.Dispose();
                _warmTimer = null;
                _warmPixels = null;
                return;
            }
            display = _warmDisplay;
            if (display.IsEmpty) return;
            _capturingWarm = true;
        }

        try
        {
            if (TryCaptureRawScreen(display, out var pixels, out int w, out int h))
            {
                lock (_lock)
                {
                    if (_warmDisplay == display && _isEnabled && !_disposed)
                    {
                        _warmPixels = pixels;
                        _warmWidth = w;
                        _warmHeight = h;
                        _warmTimestamp = Stopwatch.GetTimestamp();
                    }
                }
            }
        }
        finally
        {
            lock (_lock) { _capturingWarm = false; }
        }
    }

    internal static bool TryCaptureRawScreen(RectD displayFrame, out byte[] pixels, out int width, out int height)
    {
        pixels = Array.Empty<byte>();
        width = Math.Max(1, (int)Math.Round(displayFrame.Width));
        height = Math.Max(1, (int)Math.Round(displayFrame.Height));
        int srcX = (int)Math.Round(displayFrame.X);
        int srcY = (int)Math.Round(displayFrame.Y);

        nint hdcScreen = Win32Native.GetDC(nint.Zero);
        if (hdcScreen == nint.Zero) return false;

        nint hdcMem = nint.Zero;
        nint hBitmap = nint.Zero;
        nint hOld = nint.Zero;
        try
        {
            hdcMem = Win32Native.CreateCompatibleDC(hdcScreen);
            if (hdcMem == nint.Zero) return false;

            hBitmap = Win32Native.CreateCompatibleBitmap(hdcScreen, width, height);
            if (hBitmap == nint.Zero) return false;

            hOld = Win32Native.SelectObject(hdcMem, hBitmap);
            if (!Win32Native.BitBlt(hdcMem, 0, 0, width, height, hdcScreen, srcX, srcY, Win32Native.SRCCOPY | Win32Native.CAPTUREBLT))
                return false;

            DrawCursorOverlay(hdcMem, srcX, srcY, width, height);

            var bmi = new Win32Native.BITMAPINFO
            {
                bmiHeader = new Win32Native.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32Native.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                },
                bmiColors = new uint[1]
            };

            pixels = new byte[width * height * 4];
            int copied = Win32Native.GetDIBits(hdcMem, hBitmap, 0, (uint)height, pixels, ref bmi, 0);
            return copied > 0;
        }
        finally
        {
            if (hOld != nint.Zero && hdcMem != nint.Zero) Win32Native.SelectObject(hdcMem, hOld);
            if (hBitmap != nint.Zero) Win32Native.DeleteObject(hBitmap);
            if (hdcMem != nint.Zero) Win32Native.DeleteDC(hdcMem);
            Win32Native.ReleaseDC(nint.Zero, hdcScreen);
        }
    }

    private static void DrawCursorOverlay(nint hdcMem, int originX, int originY, int width, int height)
    {
        var ci = new Win32Native.CURSORINFO { cbSize = Marshal.SizeOf<Win32Native.CURSORINFO>() };
        if (!Win32Native.GetCursorInfo(ref ci) || (ci.flags & Win32Native.CURSOR_SHOWING) == 0 || ci.hCursor == nint.Zero)
            return;

        int x = ci.ptScreenPos.X - originX;
        int y = ci.ptScreenPos.Y - originY;
        if (x < -64 || y < -64 || x > width + 64 || y > height + 64) return;

        bool hasColorCursor = false;
        if (Win32Native.GetIconInfo(ci.hCursor, out var iconInfo))
        {
            try
            {
                x -= iconInfo.xHotspot;
                y -= iconInfo.yHotspot;
                hasColorCursor = iconInfo.hbmColor != nint.Zero;
            }
            finally
            {
                if (iconInfo.hbmColor != nint.Zero) Win32Native.DeleteObject(iconInfo.hbmColor);
                if (iconInfo.hbmMask != nint.Zero) Win32Native.DeleteObject(iconInfo.hbmMask);
            }
        }

        if (hasColorCursor)
        {
            Win32Native.DrawIconEx(hdcMem, x, y, ci.hCursor, 0, 0, 0, nint.Zero, Win32Native.DI_NORMAL);
        }
    }

    internal static byte[] EncodeBgraToJpeg(byte[] bgraPixels, int srcWidth, int srcHeight, SizeD targetSize)
    {
        int stride = srcWidth * 4;
        BitmapSource src = BitmapSource.Create(
            srcWidth, srcHeight, 96, 96,
            PixelFormats.Bgra32, null, bgraPixels, stride);

        int dstW = Math.Max(1, (int)Math.Round(targetSize.Width));
        int dstH = Math.Max(1, (int)Math.Round(targetSize.Height));

        if (Math.Abs(srcWidth - dstW) > 0 || Math.Abs(srcHeight - dstH) > 0)
        {
            double sx = (double)dstW / srcWidth;
            double sy = (double)dstH / srcHeight;
            var transformed = new TransformedBitmap(src, new ScaleTransform(sx, sy));
            transformed.Freeze();
            src = transformed;
        }
        else
        {
            src.Freeze();
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
