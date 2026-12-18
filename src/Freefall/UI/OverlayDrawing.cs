using System;
using System.Collections.Generic;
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
using WpfSize = System.Windows.Size;

namespace Freefall.UI;

/// <summary>
/// Builds WPF vector primitives on the overlay Canvas for all 6 Freefall annotation kinds:
/// circle, arrow, box, highlight, note, and freehand path, with drop halos, draw-on animations, and contrast pills.
/// Coordinates are in local DIPs relative to the target screen's OverlayWindow.
/// </summary>
internal static class OverlayDrawing
{
    private const double ArrowLength = 84.0;
    private const double ArrowGap = 6.0;
    private const double ArrowHeadLength = 14.0;
    private const double ArrowHeadAngleRad = 28.0 * Math.PI / 180.0;
    private const double ScreenMargin = 8.0;

    public static UIElement BuildVisual(
        ResolvedAnnotation annotation,
        RectD screenPhysicalBounds,
        double dpiScale)
    {
        var host = new WpfCanvas { IsHitTestVisible = false };
        WpfColor color = annotation.Color ?? BrandColors.Accent;
        var strokeBrush = BrandColors.Frozen(new SolidColorBrush(color));
        var haloBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(52, 0, 0, 0)));

        RectD screenLocalDip = new(0, 0, screenPhysicalBounds.Width / dpiScale, screenPhysicalBounds.Height / dpiScale);

        RectD ToLocalDip(RectD physical) => new(
            (physical.X - screenPhysicalBounds.X) / dpiScale,
            (physical.Y - screenPhysicalBounds.Y) / dpiScale,
            physical.Width / dpiScale,
            physical.Height / dpiScale);

        WpfPoint ToLocalDipPt(PointD physical) => new(
            (physical.X - screenPhysicalBounds.X) / dpiScale,
            (physical.Y - screenPhysicalBounds.Y) / dpiScale);

        RectD rect = annotation.Rect is { } r
            ? ToLocalDip(r)
            : new RectD(screenLocalDip.MidX - 20, screenLocalDip.MidY - 20, 40, 40);

        switch (annotation.Kind)
        {
            case AnnotationKind.Circle:
            {
                var oval = rect.InsetBy(-8, -8);
                AddEllipse(host, oval, haloBrush, 5.0);
                var fg = AddEllipse(host, oval, strokeBrush, 3.0);
                AnimateFadeIn(fg, 0.25);
                if (!string.IsNullOrWhiteSpace(annotation.Label))
                    AddPill(host, annotation.Label!, color, BelowOrAbove(oval, screenLocalDip));
                break;
            }

            case AnnotationKind.Box:
            {
                var boxRect = rect.InsetBy(-4, -4);
                AddRoundedRect(host, boxRect, 6, WpfBrushes.Transparent, haloBrush, 4.5);
                AddRoundedRect(host, boxRect, 6, WpfBrushes.Transparent, strokeBrush, 2.5);
                if (!string.IsNullOrWhiteSpace(annotation.Label))
                    AddPill(host, annotation.Label, color, BelowOrAbove(boxRect, screenLocalDip));
                break;
            }

            case AnnotationKind.Highlight:
            {
                var hlRect = rect.InsetBy(-3, -3);
                var fillBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(46, color.R, color.G, color.B)));
                var edgeBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(230, color.R, color.G, color.B)));
                AddRoundedRect(host, hlRect, 5, fillBrush, edgeBrush, 1.5);
                if (!string.IsNullOrWhiteSpace(annotation.Label))
                    AddPill(host, annotation.Label, color, BelowOrAbove(hlRect, screenLocalDip));
                break;
            }

            case AnnotationKind.Arrow:
            {
                var (tail, tip) = ChooseArrowVector(rect, screenLocalDip);
                var geo = BuildArrowGeometry(tail, tip);
                AddPath(host, geo, haloBrush, 5.0);
                var fg = AddPath(host, geo, strokeBrush, 3.0);
                AnimateFadeIn(fg, 0.25);
                if (!string.IsNullOrWhiteSpace(annotation.Label))
                {
                    AddPill(host, annotation.Label, color,
                        new WpfPoint(Math.Clamp(tail.X, 40, screenLocalDip.Width - 40),
                                     Math.Clamp(tail.Y - 14, 18, screenLocalDip.Height - 18)));
                }
                break;
            }

            case AnnotationKind.Note:
            {
                string text = annotation.Label ?? "";
                AddNoteBubble(host, text, color, annotation.Rect is not null ? rect : null, screenLocalDip);
                break;
            }

            case AnnotationKind.Path:
            {
                if (annotation.Points is null || annotation.Points.Count < 2)
                {
                    var oval = rect.InsetBy(-4, -4);
                    AddEllipse(host, oval, haloBrush, 5.0);
                    AddEllipse(host, oval, strokeBrush, 3.0);
                }
                else
                {
                    var pts = new PointCollection();
                    foreach (var p in annotation.Points) pts.Add(ToLocalDipPt(p));
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(pts[0], isFilled: false, isClosed: false);
                        for (int i = 1; i < pts.Count; i++) ctx.LineTo(pts[i], isStroked: true, isSmoothJoin: true);
                    }
                    geo.Freeze();
                    AddPath(host, geo, haloBrush, 5.0);
                    var fg = AddPath(host, geo, strokeBrush, 3.0);
                    AnimateFadeIn(fg, 0.35);

                    if (!string.IsNullOrWhiteSpace(annotation.Label))
                    {
                        var last = pts[^1];
                        AddPill(host, annotation.Label, color, new WpfPoint(last.X + 10, last.Y + 8));
                    }
                }
                break;
            }
        }

        host.Opacity = 0;
        host.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        return host;
    }

    private static Ellipse AddEllipse(WpfCanvas host, RectD rect, WpfBrush stroke, double thickness)
    {
        var el = new Ellipse
        {
            Width = Math.Max(2, rect.Width),
            Height = Math.Max(2, rect.Height),
            Stroke = stroke,
            StrokeThickness = thickness,
            Fill = WpfBrushes.Transparent
        };
        WpfCanvas.SetLeft(el, rect.X);
        WpfCanvas.SetTop(el, rect.Y);
        host.Children.Add(el);
        return el;
    }

    private static Border AddRoundedRect(WpfCanvas host, RectD rect, double radius, WpfBrush fill, WpfBrush stroke, double thickness)
    {
        var border = new Border
        {
            Width = Math.Max(2, rect.Width),
            Height = Math.Max(2, rect.Height),
            Background = fill,
            BorderBrush = stroke,
            BorderThickness = new Thickness(thickness),
            CornerRadius = new CornerRadius(radius)
        };
        WpfCanvas.SetLeft(border, rect.X);
        WpfCanvas.SetTop(border, rect.Y);
        host.Children.Add(border);
        return border;
    }

    private static Path AddPath(WpfCanvas host, Geometry geo, WpfBrush stroke, double thickness)
    {
        var p = new Path
        {
            Data = geo,
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        host.Children.Add(p);
        return p;
    }

    private static void AddPill(WpfCanvas host, string label, WpfColor bg, WpfPoint centerAnchor)
    {
        WpfColor fg = BrandColors.ContrastTextColor(bg);
        var tb = new TextBlock
        {
            Text = label,
            FontFamily = BrandColors.SansFont,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrandColors.Frozen(new SolidColorBrush(fg)),
            MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var pill = new Border
        {
            Background = BrandColors.Frozen(new SolidColorBrush(bg)),
            BorderBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(46, 0, 0, 0))),
            BorderThickness = new Thickness(0.5),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8, 4, 8, 4),
            Child = tb
        };
        pill.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
        double w = pill.DesiredSize.Width;
        double h = pill.DesiredSize.Height;
        WpfCanvas.SetLeft(pill, Math.Max(ScreenMargin, centerAnchor.X - w / 2.0));
        WpfCanvas.SetTop(pill, Math.Max(ScreenMargin, centerAnchor.Y - h / 2.0));
        host.Children.Add(pill);
    }

    private static void AddNoteBubble(WpfCanvas host, string text, WpfColor accent, RectD? anchorRect, RectD screen)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontFamily = BrandColors.SansFont,
            FontSize = 14,
            Foreground = WpfBrushes.White,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300
        };
        var bubble = new Border
        {
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(235, 20, 20, 22))),
            BorderBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(217, accent.R, accent.G, accent.B))),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 9, 12, 9),
            Child = tb,
            Effect = new DropShadowEffect { ShadowDepth = 2, BlurRadius = 10, Opacity = 0.45, Color = Colors.Black }
        };
        bubble.Measure(new WpfSize(330, Math.Max(80, screen.Height * 0.6)));
        double bw = bubble.DesiredSize.Width;
        double bh = bubble.DesiredSize.Height;
        double x = (screen.Width - bw) / 2.0;
        double y = 24.0;

        if (anchorRect is { } r)
        {
            const double gap = 12.0;
            // Right, left, below, above
            if (r.MaxX + gap + bw <= screen.Width - ScreenMargin)
            {
                x = r.MaxX + gap;
                y = Math.Clamp(r.MidY - bh / 2.0, ScreenMargin, screen.Height - bh - ScreenMargin);
            }
            else if (r.X - gap - bw >= ScreenMargin)
            {
                x = r.X - gap - bw;
                y = Math.Clamp(r.MidY - bh / 2.0, ScreenMargin, screen.Height - bh - ScreenMargin);
            }
            else if (r.MaxY + gap + bh <= screen.Height - ScreenMargin)
            {
                x = Math.Clamp(r.MidX - bw / 2.0, ScreenMargin, screen.Width - bw - ScreenMargin);
                y = r.MaxY + gap;
            }
            else
            {
                x = Math.Clamp(r.MidX - bw / 2.0, ScreenMargin, screen.Width - bw - ScreenMargin);
                y = Math.Max(ScreenMargin, r.Y - gap - bh);
            }
        }

        WpfCanvas.SetLeft(bubble, x);
        WpfCanvas.SetTop(bubble, y);
        host.Children.Add(bubble);
    }

    private static WpfPoint BelowOrAbove(RectD rect, RectD screen)
    {
        if (rect.MaxY + 28 <= screen.Height - ScreenMargin)
            return new WpfPoint(Math.Clamp(rect.MidX, 40, screen.Width - 40), rect.MaxY + 16);
        return new WpfPoint(Math.Clamp(rect.MidX, 40, screen.Width - 40), Math.Max(20, rect.Y - 16));
    }

    private static (WpfPoint Tail, WpfPoint Tip) ChooseArrowVector(RectD rect, RectD screen)
    {
        (double dx, double dy)[] dirs =
        {
            (-1, -1), (0, -1), (1, -1), (-1, 0),
            (1, 0), (-1, 1), (0, 1), (1, 1)
        };
        foreach (var (dx, dy) in dirs)
        {
            double len = Math.Sqrt(dx * dx + dy * dy);
            double ux = dx / len, uy = dy / len;
            var tip = new WpfPoint(
                rect.MidX + ux * (rect.Width / 2.0 + ArrowGap),
                rect.MidY + uy * (rect.Height / 2.0 + ArrowGap));
            var tail = new WpfPoint(tip.X + ux * ArrowLength, tip.Y + uy * ArrowLength);
            if (tail.X >= ScreenMargin && tail.X <= screen.Width - ScreenMargin &&
                tail.Y >= ScreenMargin && tail.Y <= screen.Height - ScreenMargin)
            {
                return (tail, tip);
            }
        }
        var fallbackTip = new WpfPoint(rect.X - ArrowGap, rect.MidY);
        return (new WpfPoint(Math.Max(ScreenMargin, fallbackTip.X - ArrowLength), fallbackTip.Y), fallbackTip);
    }

    private static Geometry BuildArrowGeometry(WpfPoint tail, WpfPoint tip)
    {
        double angle = Math.Atan2(tail.Y - tip.Y, tail.X - tip.X);
        var wing1 = new WpfPoint(
            tip.X + ArrowHeadLength * Math.Cos(angle + ArrowHeadAngleRad),
            tip.Y + ArrowHeadLength * Math.Sin(angle + ArrowHeadAngleRad));
        var wing2 = new WpfPoint(
            tip.X + ArrowHeadLength * Math.Cos(angle - ArrowHeadAngleRad),
            tip.Y + ArrowHeadLength * Math.Sin(angle - ArrowHeadAngleRad));

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(tail, false, false);
            ctx.LineTo(tip, true, false);
            ctx.BeginFigure(wing1, false, false);
            ctx.LineTo(tip, true, false);
            ctx.LineTo(wing2, true, false);
        }
        geo.Freeze();
        return geo;
    }

    private static void AnimateFadeIn(UIElement el, double seconds)
    {
        el.Opacity = 0;
        el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds)));
    }
}
