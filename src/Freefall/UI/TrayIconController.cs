using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Freefall.Contracts;

namespace Freefall.UI;

/// <summary>
/// Windows System Tray (NotifyIcon) controller replacing macOS NSStatusItemController,
/// with dynamically generated orange cursor-rays icon and hotkey-aware context menu.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _openItem;
    private readonly Icon _icon;
    private bool _disposed;

    public Action? OnOpen { get; set; }
    public Action? OnNewConversation { get; set; }
    public Action? OnSettings { get; set; }
    public Action? OnOnboarding { get; set; }
    public Action? OnQuit { get; set; }

    public TrayIconController(string hotKeyDisplayName)
    {
        _icon = CreateFreefallTrayIcon();
        var menu = new ContextMenuStrip();

        _openItem = new ToolStripMenuItem($"Open Freefall ({hotKeyDisplayName})");
        _openItem.Click += (_, _) => OnOpen?.Invoke();

        var newConvo = new ToolStripMenuItem("New Conversation");
        newConvo.Click += (_, _) => OnNewConversation?.Invoke();

        var settings = new ToolStripMenuItem("Settings…");
        settings.Click += (_, _) => OnSettings?.Invoke();

        var onboarding = new ToolStripMenuItem("Setup & Permissions…");
        onboarding.Click += (_, _) => OnOnboarding?.Invoke();

        var quit = new ToolStripMenuItem("Quit Freefall");
        quit.Click += (_, _) => OnQuit?.Invoke();

        menu.Items.Add(_openItem);
        menu.Items.Add(newConvo);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(settings);
        menu.Items.Add(onboarding);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(quit);

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = Brand.Name,
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                OnOpen?.Invoke();
        };
    }

    public void UpdateHotKeyName(string hotKeyDisplayName)
    {
        _openItem.Text = $"Open Freefall ({hotKeyDisplayName})";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _icon.Dispose();
    }

    private static Icon CreateFreefallTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Rounded warm-orange badge matching scripts/make_icon.swift
        using (var bgBrush = new SolidBrush(Brand.AccentDrawing))
        using (var path = RoundedRect(new RectangleF(1, 1, 30, 30), 8))
        {
            g.FillPath(bgBrush, path);
        }

        // Crisp white cursor pointer inside badge
        var cursorPts = new[]
        {
            new PointF(10, 7),
            new PointF(10, 23),
            new PointF(14.5f, 19f),
            new PointF(18, 25),
            new PointF(20.5f, 23.5f),
            new PointF(17, 17.5f),
            new PointF(22.5f, 17.5f)
        };
        using var whiteBrush = new SolidBrush(Color.White);
        g.FillPolygon(whiteBrush, cursorPts);

        nint hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
