using System;

namespace FreefallCore;

/// <summary>2D point in virtual screen coordinates (physical pixels, top-left origin, y-down) or canvas pixels.</summary>
public readonly record struct PointD(double X, double Y)
{
    public static readonly PointD Zero = new(0, 0);

    public double DistanceTo(PointD other)
    {
        double dx = other.X - X;
        double dy = other.Y - Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>2D size in screen or canvas pixels.</summary>
public readonly record struct SizeD(double Width, double Height)
{
    public static readonly SizeD Zero = new(0, 0);
}

/// <summary>2D rectangle in virtual screen coordinates or canvas pixels.</summary>
public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public static readonly RectD Empty = new(0, 0, 0, 0);

    public double MinX => Width >= 0 ? X : X + Width;
    public double MinY => Height >= 0 ? Y : Y + Height;
    public double MaxX => Width >= 0 ? X + Width : X;
    public double MaxY => Height >= 0 ? Y + Height : Y;
    public double MidX => X + Width / 2.0;
    public double MidY => Y + Height / 2.0;
    public PointD Origin => new(X, Y);
    public SizeD Size => new(Width, Height);
    public PointD Center => new(MidX, MidY);

    public bool IsEmpty => Width <= 0 || Height <= 0 || double.IsNaN(X) || double.IsNaN(Y) || double.IsNaN(Width) || double.IsNaN(Height);

    public RectD Standardized => new(MinX, MinY, Math.Abs(Width), Math.Abs(Height));

    public bool Contains(PointD p)
    {
        var r = Standardized;
        return p.X >= r.X && p.X <= r.X + r.Width && p.Y >= r.Y && p.Y <= r.Y + r.Height;
    }

    public RectD InsetBy(double dx, double dy)
    {
        var s = Standardized;
        return new RectD(s.X + dx, s.Y + dy, s.Width - 2 * dx, s.Height - 2 * dy);
    }

    public RectD Intersection(RectD other)
    {
        var a = Standardized;
        var b = other.Standardized;
        double left = Math.Max(a.X, b.X);
        double top = Math.Max(a.Y, b.Y);
        double right = Math.Min(a.MaxX, b.MaxX);
        double bottom = Math.Min(a.MaxY, b.MaxY);
        if (right <= left || bottom <= top)
            return Empty;
        return new RectD(left, top, right - left, bottom - top);
    }

    public RectD Union(RectD other)
    {
        if (IsEmpty) return other.Standardized;
        if (other.IsEmpty) return Standardized;
        var a = Standardized;
        var b = other.Standardized;
        double left = Math.Min(a.X, b.X);
        double top = Math.Min(a.Y, b.Y);
        double right = Math.Max(a.MaxX, b.MaxX);
        double bottom = Math.Max(a.MaxY, b.MaxY);
        return new RectD(left, top, right - left, bottom - top);
    }
}

/// <summary>
/// Maps between a monitor's virtual-screen coordinate space and the downscaled screenshot canvas.
/// Screen coordinates have origin (0, 0) at the primary monitor's top-left corner, with y increasing downward.
/// </summary>
public readonly record struct Canvas(RectD DisplayFrame, SizeD Size)
{
    public static readonly Canvas Unknown = new(new RectD(0, 0, 1440, 900), new SizeD(1280, 800));

    public static Canvas Fitting(RectD display, int maxWidth)
    {
        double width = Math.Max(1.0, Math.Min(maxWidth, Math.Round(display.Width, MidpointRounding.AwayFromZero)));
        double scale = display.Width > 0 ? width / display.Width : 1.0;
        double height = Math.Max(1.0, Math.Round(display.Height * scale, MidpointRounding.AwayFromZero));
        return new Canvas(display, new SizeD(width, height));
    }

    /// <summary>Canvas pixels per screen pixel.</summary>
    public double Scale => DisplayFrame.Width > 0 ? Size.Width / DisplayFrame.Width : 1.0;

    public PointD ToCanvas(PointD p)
    {
        double s = Scale;
        return new PointD((p.X - DisplayFrame.MinX) * s, (p.Y - DisplayFrame.MinY) * s);
    }

    public PointD ToScreen(PointD p)
    {
        double s = Scale;
        return new PointD(DisplayFrame.MinX + p.X / s, DisplayFrame.MinY + p.Y / s);
    }

    public RectD ToCanvas(RectD r)
    {
        var origin = ToCanvas(r.Origin);
        double s = Scale;
        return new RectD(origin.X, origin.Y, r.Width * s, r.Height * s);
    }

    public RectD ToScreen(RectD r)
    {
        var origin = ToScreen(r.Origin);
        double s = Scale;
        return new RectD(origin.X, origin.Y, r.Width / s, r.Height / s);
    }

    public bool ContainsCanvasPoint(PointD p) =>
        p.X >= -1 && p.Y >= -1 && p.X <= Size.Width + 1 && p.Y <= Size.Height + 1;
}
