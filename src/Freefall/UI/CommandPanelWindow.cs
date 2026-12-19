using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Freefall.Actuation;
using Freefall.App;
using Freefall.Contracts;
using Freefall.SystemServices;
using FreefallCore;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace Freefall.UI;

/// <summary>
/// Floating command bar (640 px wide, top-center, dark frosted glass)
/// with status glyph, input field, live voice waveform, model menu, conversation drawer,
/// confirmation card (with 0.4 s Return safety delay), and temporary click-through on cursor glide.
/// </summary>
public sealed class CommandPanelController : IPanelPresenting, IDisposable
{
    private const double IconSize = 46.0;
    private const double PanelWidth = 640.0;
    private const double CornerRadiusPx = 18.0;
    private const double TopInset = 10.0;
    private const double ConfirmReturnDelaySeconds = 0.4;
    private const double DoubleEscapeWindowSeconds = 1.0;

    private static readonly double[] BarWeights = { 0.45, 0.80, 1.00, 0.70, 0.40 };

    private readonly AppSettings _settings;
    private readonly IOverlayPresenting? _overlay;
    private readonly CommandPanelModel _model = new();
    private readonly Window _window;

    // UI elements
    private readonly Border _chrome;
    private readonly StackPanel _expandedContent;
    private readonly Button _minimizeBtn;
    private readonly Button _icon;
    private readonly TextBlock _iconGlyph;
    private readonly Ellipse _iconRing;
    private PointD? _iconPosition;
    private PointD? _restorePosition;
    private double _restoreWidth;
    internal bool IsCompact => _chrome.Child == _icon;
    private readonly Border _statusCircle;
    private readonly Grid _statusGlyphHost;
    private readonly TextBox _inputBox;
    private readonly Button _stopBtn;
    private readonly Button _micBtn;
    private readonly Button _sendBtn;
    private readonly Grid _micIconHost;
    private readonly Border[] _waveBars = new Border[5];
    private readonly Button _modelBtn;
    private readonly TextBlock _modelLabel;
    private readonly Border _detailsDrawer;
    private readonly Border _setupHintBox;
    private readonly TextBlock _setupHintText;
    private readonly TextBlock _liveTranscriptText;
    private readonly ScrollViewer _convoScroll;
    private readonly StackPanel _convoStack;
    private readonly Border _confirmCard;
    private readonly TextBlock _confirmQuestionText;
    private readonly TextBlock _confirmEscHint;
    private readonly TextBlock _confirmEnterHint;
    private readonly Grid _footerRow;
    private readonly TextBlock _activityText;
    private readonly Border _latencyBadge;
    private readonly TextBlock _latencyText;

    private TaskCompletionSource<bool>? _confirmTcs;
    private long _confirmShownTick;
    private long _lastEscapeTick;
    private readonly System.Windows.Threading.DispatcherTimer _progressTimer = new()
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    private long _phaseStart;
    private PointD? _draggedTopLeftDip;
    private bool _hasBeenShown;
    private float _smoothedVoiceLevel;
    private CancellationTokenSource? _passThroughCts;
    private bool _disposed;

    public IPanelDelegate? Delegate { get; set; }
    public bool IsVisible => _window.IsVisible;
    public bool IsKeyWindow => _window.IsActive;
    public CommandPanelModel Model => _model;

    public CommandPanelController(AppSettings settings, APIKeyStore apiKeys, IOverlayPresenting? overlay = null)
    {
        _settings = settings;
        _overlay = overlay;
        _model.ModelId = settings.Model;

        _window = new Window
        {
            Title = "Freefall",
            Width = PanelWidth,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = WpfBrushes.Transparent,
            ShowInTaskbar = true,
            ShowActivated = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize
        };

        var rootBorder = new Border
        {
            CornerRadius = new CornerRadius(CornerRadiusPx),
            BorderThickness = new Thickness(1),
            BorderBrush = new LinearGradientBrush(
                WpfColor.FromArgb(56, 255, 255, 255),
                WpfColor.FromArgb(20, 255, 255, 255),
                new WpfPoint(0, 0), new WpfPoint(0, 1)),
            Background = new LinearGradientBrush(
                WpfColor.FromArgb(228, 28, 28, 31),
                WpfColor.FromArgb(242, 14, 14, 16),
                new WpfPoint(0, 0), new WpfPoint(0, 1)),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 24, ShadowDepth = 6, Opacity = 0.55 }
        };
        _chrome = rootBorder;

        var mainStack = _expandedContent = new StackPanel();

        // Top Input Row (60 px)
        var inputGrid = new Grid { Height = 60, Margin = new Thickness(14, 0, 12, 0), Background = WpfBrushes.Transparent };
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 1. Status glyph (30x30)
        _statusCircle = new Border
        {
            Width = 30, Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(36, BrandColors.Accent.R, BrandColors.Accent.G, BrandColors.Accent.B))),
            VerticalAlignment = VerticalAlignment.Center
        };
        _statusGlyphHost = new Grid();
        _statusCircle.Child = _statusGlyphHost;
        Grid.SetColumn(_statusCircle, 0);
        inputGrid.Children.Add(_statusCircle);

        // 2. Input TextBox + placeholder
        var textHost = new Grid { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var placeholder = new TextBlock
        {
            Text = "Tell Freefall what to do…",
            FontFamily = BrandColors.SansFont,
            FontSize = 17,
            Foreground = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(107, 255, 255, 255))),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        _inputBox = new TextBox
        {
            FontFamily = BrandColors.SansFont,
            FontSize = 17,
            Foreground = BrandColors.TextPrimary,
            CaretBrush = BrandColors.AccentBrush,
            Background = WpfBrushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            AcceptsReturn = false,
            MaxLines = 1
        };
        System.Windows.Automation.AutomationProperties.SetName(_inputBox, "Freefall command");
        _sendBtn = MakeCircleButton(30, BrandColors.AccentBrush,
            new TextBlock { Text = "\uE74A", FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 15, Foreground = WpfBrushes.Black }, "Send (Enter)");
        _sendBtn.Visibility = Visibility.Collapsed;
        _sendBtn.Click += (_, _) => HandleReturn();
        _sendBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_sendBtn, 6);
        inputGrid.Children.Add(_sendBtn);
        _inputBox.TextChanged += (_, _) =>
        {
            placeholder.Visibility = string.IsNullOrEmpty(_inputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            _model.InputText = _inputBox.Text;
            _sendBtn.Visibility = string.IsNullOrWhiteSpace(_inputBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        };
        _inputBox.PreviewKeyDown += OnInputPreviewKeyDown;
        textHost.Children.Add(placeholder);
        textHost.Children.Add(_inputBox);
        Grid.SetColumn(textHost, 1);
        inputGrid.Children.Add(textHost);

        // 3. Stop button (hidden when idle)
        _stopBtn = MakeCircleButton(30, BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(36, 255, 255, 255))),
            new Rectangle { Width = 10, Height = 10, RadiusX = 2, RadiusY = 2, Fill = WpfBrushes.White },
            "Stop (press Esc twice)");
        _stopBtn.Margin = new Thickness(0, 0, 8, 0);
        _stopBtn.Visibility = Visibility.Collapsed;
        _stopBtn.Click += (_, _) => Delegate?.PanelRequestedStop();
        Grid.SetColumn(_stopBtn, 2);
        inputGrid.Children.Add(_stopBtn);

        // 4. Mic button (30x30) with waveform bars
        _micIconHost = new Grid();
        _micBtn = MakeCircleButton(30, BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255))),
            _micIconHost, "Voice input");
        _micBtn.Margin = new Thickness(0, 0, 8, 0);
        _micBtn.Click += (_, _) => Delegate?.PanelToggledVoice();
        Grid.SetColumn(_micBtn, 3);
        inputGrid.Children.Add(_micBtn);

        // 5. Model capsule picker
        _modelLabel = new TextBlock
        {
            Text = _model.ShortModelName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 150,
            FontFamily = BrandColors.SansFont,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = BrandColors.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        var chevron = new TextBlock
        {
            Text = "▾",
            FontSize = 10,
            Foreground = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(153, 255, 255, 255))),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var modelStack = new StackPanel { Orientation = Orientation.Horizontal };
        modelStack.Children.Add(_modelLabel);
        modelStack.Children.Add(chevron);
        _modelBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(11, 0, 10, 0),
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(23, 255, 255, 255))),
            BorderBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(26, 255, 255, 255))),
            BorderThickness = new Thickness(0.5),
            Content = modelStack,
            Style = CreateFlatButtonStyle(14),
            Cursor = Cursors.Hand
        };
        _modelBtn.ToolTip = ModelChoice.DisplayName(_model.ModelId);
        _modelBtn.Click += (_, _) => OpenModelContextMenu();
        Grid.SetColumn(_modelBtn, 4);
        inputGrid.Children.Add(_modelBtn);

        var settingsBtn = MakeCircleButton(30, WpfBrushes.Transparent,
            new TextBlock { Text = "\uE713", FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 16, Foreground = BrandColors.TextSecondary }, "Settings");
        settingsBtn.Margin = new Thickness(6, 0, 0, 0);
        settingsBtn.Click += (_, _) => Delegate?.PanelRequestedSettings();
        Grid.SetColumn(settingsBtn, 5);
        inputGrid.Children.Add(settingsBtn);

        _minimizeBtn = MakeCircleButton(30, WpfBrushes.Transparent,
            new Rectangle { Width = 13, Height = 1.5, Fill = BrandColors.TextSecondary }, "Minimize to icon (Ctrl+M)");
        AutomationProperties.SetName(_minimizeBtn, "Minimize to icon");
        _minimizeBtn.Margin = new Thickness(4, 0, 0, 0);
        _minimizeBtn.Click += (_, _) => MinimizeToIcon();
        Grid.SetColumn(_minimizeBtn, 7);
        inputGrid.Children.Add(_minimizeBtn);

        var face = new Grid();
        _iconGlyph = new TextBlock
        {
            FontSize = 21, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Foreground = BrandColors.AccentBrush
        };
        _iconRing = new Ellipse
        {
            Width = 37, Height = 37, StrokeThickness = 2, Stroke = BrandColors.AccentBrush,
            StrokeDashArray = new DoubleCollection { 14, 42 },
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            RenderTransformOrigin = new WpfPoint(0.5, 0.5), RenderTransform = new RotateTransform()
        };
        face.Children.Add(_iconRing);
        face.Children.Add(_iconGlyph);
        _icon = MakeCircleButton(IconSize - 2, WpfBrushes.Transparent, face, "Restore Freefall");
        AutomationProperties.SetName(_icon, "Restore Freefall");
        _icon.Click += (_, _) => FocusInput();
        var menu = new ContextMenu();
        var restore = new MenuItem { Header = "Restore Freefall" };
        var stop = new MenuItem { Header = "Stop task" };
        restore.Click += (_, _) => FocusInput();
        stop.Click += (_, _) => Delegate?.PanelRequestedStop();
        menu.Opened += (_, _) => stop.IsEnabled = _model.Phase.IsBusy;
        menu.Items.Add(restore);
        menu.Items.Add(stop);
        _icon.ContextMenu = menu;

        WpfPoint? pressed = null;
        _icon.PreviewMouseLeftButtonDown += (_, e) => pressed = e.GetPosition(_window);
        _icon.LostMouseCapture += (_, _) => pressed = null;
        _icon.PreviewMouseMove += (_, e) =>
        {
            if (pressed is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(_window) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            // Release the button before entering the native move loop so dropping never triggers Click.
            e.Handled = true;
            _icon.ReleaseMouseCapture();
            try { _window.DragMove(); }
            catch (InvalidOperationException) { return; }
            if (!IsCompact) return;
            _iconPosition = new PointD(_window.Left, _window.Top);
            ActuationWindows.ResignKeyFocus();
        };

        // Allow dragging the bar by its background
        inputGrid.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Source == inputGrid || e.Source == _statusCircle)
            {
                try
                {
                    _window.DragMove();
                    _draggedTopLeftDip = new PointD(_window.Left, _window.Top);
                }
                catch { }
            }
        };

        mainStack.Children.Add(inputGrid);

        // Details Drawer
        _detailsDrawer = new Border
        {
            BorderThickness = new Thickness(0, 0.5, 0, 0),
            BorderBrush = BrandColors.DividerBrush,
            Padding = new Thickness(16, 10, 16, 14),
            Visibility = Visibility.Collapsed
        };
        var drawerStack = new StackPanel();

        // Setup Hint
        _setupHintText = new TextBlock { FontFamily = BrandColors.SansFont, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        var hintRow = new DockPanel();
        var infoBadge = new TextBlock
        {
            Text = "ⓘ",
            FontSize = 13,
            Foreground = BrandColors.AccentBrush,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        DockPanel.SetDock(infoBadge, Dock.Left);
        hintRow.Children.Add(infoBadge);
        hintRow.Children.Add(_setupHintText);
        _setupHintBox = new Border
        {
            Background = BrandColors.CardFill,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed,
            Child = hintRow
        };
        _setupHintBox.Cursor = Cursors.Hand;
        _setupHintBox.ToolTip = "Open Settings";
        _setupHintBox.MouseLeftButtonUp += (_, _) => Delegate?.PanelRequestedSettings();
        drawerStack.Children.Add(_setupHintBox);

        // Live transcript
        _liveTranscriptText = new TextBlock
        {
            FontFamily = BrandColors.SansFont,
            FontSize = 13,
            FontStyle = FontStyles.Italic,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 60,
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed
        };
        drawerStack.Children.Add(_liveTranscriptText);

        // Conversation list
        _convoStack = new StackPanel();
        _convoScroll = new ScrollViewer
        {
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _convoStack,
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed
        };
        drawerStack.Children.Add(_convoScroll);

        // Confirmation Card
        _confirmQuestionText = new TextBlock
        {
            FontFamily = BrandColors.SansFont,
            FontSize = 13.5,
            FontWeight = FontWeights.Medium,
            Foreground = BrandColors.TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10)
        };
        _confirmEscHint = new TextBlock { Text = "Esc", FontSize = 10.5, Foreground = BrandColors.TextTertiary, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _confirmEnterHint = new TextBlock { Text = "↵", FontSize = 10.5, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

        var cancelBtnStack = new StackPanel { Orientation = Orientation.Horizontal };
        cancelBtnStack.Children.Add(new TextBlock { Text = "Cancel", FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = BrandColors.TextPrimary });
        cancelBtnStack.Children.Add(_confirmEscHint);
        var cancelBtn = new Button
        {
            Content = cancelBtnStack,
            Padding = new Thickness(12, 6, 12, 6),
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(26, 255, 255, 255))),
            Style = CreateFlatButtonStyle(7),
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 0, 8, 0)
        };
        cancelBtn.Click += (_, _) => ResolveConfirmation(false);

        var okFg = BrandColors.Frozen(new SolidColorBrush(BrandColors.ContrastTextColor(BrandColors.Accent)));
        _confirmEnterHint.Foreground = okFg;
        var okBtnStack = new StackPanel { Orientation = Orientation.Horizontal };
        okBtnStack.Children.Add(new TextBlock { Text = "Continue", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = okFg });
        okBtnStack.Children.Add(_confirmEnterHint);
        var okBtn = new Button
        {
            Content = okBtnStack,
            Padding = new Thickness(12, 6, 12, 6),
            Background = BrandColors.AccentBrush,
            Style = CreateFlatButtonStyle(7),
            Cursor = Cursors.Hand
        };
        okBtn.Click += (_, _) => ResolveConfirmation(true);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(okBtn);

        var confirmStack = new StackPanel();
        confirmStack.Children.Add(new TextBlock { Text = "Freefall wants to:", FontSize = 11.5, Foreground = BrandColors.TextSecondary });
        confirmStack.Children.Add(_confirmQuestionText);
        confirmStack.Children.Add(btnRow);

        _confirmCard = new Border
        {
            Background = BrandColors.CardFill,
            BorderBrush = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(115, BrandColors.Accent.R, BrandColors.Accent.G, BrandColors.Accent.B))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            Child = confirmStack
        };
        drawerStack.Children.Add(_confirmCard);

        // Activity + Latency Footer
        _footerRow = new Grid { Visibility = Visibility.Collapsed };
        _footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _activityText = new TextBlock
        {
            FontFamily = BrandColors.SansFont,
            FontSize = 12,
            Foreground = BrandColors.TextSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_activityText, 0);
        _footerRow.Children.Add(_activityText);

        _latencyText = new TextBlock
        {
            FontFamily = BrandColors.MonoFont,
            FontSize = 10.5,
            Foreground = BrandColors.TextTertiary
        };
        _latencyBadge = new Border
        {
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(15, 255, 255, 255))),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 2, 7, 2),
            Child = _latencyText,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(_latencyBadge, 1);
        _footerRow.Children.Add(_latencyBadge);
        drawerStack.Children.Add(_footerRow);

        _detailsDrawer.Child = drawerStack;
        mainStack.Children.Add(_detailsDrawer);
        rootBorder.Child = mainStack;
        _window.Content = rootBorder;

        _window.SourceInitialized += (_, _) => Win32WindowHelper.ApplyExcludeFromCapture(_window);
        _window.Closing += (_, e) =>
        {
            if (_disposed || _window.Dispatcher.HasShutdownStarted) return;
            e.Cancel = true;
            if (_model.PendingConfirmation is not null) ResolveConfirmation(false);
            Hide();
        };
        _window.Activated += (_, _) => { _model.PanelIsKey = true; UpdateConfirmHints(); };
        _window.Deactivated += (_, _) => { _model.PanelIsKey = false; UpdateConfirmHints(); };

        _progressTimer.Tick += (_, _) => RefreshFooter();
        _model.PropertyChanged += OnModelChanged;
        _model.Messages.CollectionChanged += (_, _) => RefreshConversationUI();

        if (overlay is not null)
            overlay.PointerWillMove += OnAgentPointerWillMove;

        RefreshStatusGlyph();
        RefreshMicVisual();
    }

    public void Show()
    {
        if (_disposed) return;
        PositionWindow();
        if (!_window.IsVisible)
        {
            _window.Opacity = 0;
            _window.Show();
            _window.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        }
        _hasBeenShown = true;
    }

    public void Hide()
    {
        if (!_window.IsVisible) return;
        _window.Hide();
    }

    public void Toggle()
    {
        if (!IsCompact && IsVisible && IsKeyWindow) Hide();
        else FocusInput();
    }

    internal void MinimizeToIcon()
    {
        if (_disposed || IsCompact || !_window.IsVisible || _model.PendingConfirmation is not null ||
            _model.Phase is AgentPhase.Confirming) return;
        _restorePosition = new PointD(_window.Left, _window.Top);
        _restoreWidth = _window.Width;
        _chrome.Child = _icon;
        _chrome.CornerRadius = new CornerRadius(IconSize / 2);
        RefreshCompactIcon();
        PositionWindow();
        _window.UpdateLayout();
        ActuationWindows.ResignKeyFocus();
    }

    private void Expand()
    {
        if (!IsCompact) return;
        _icon.ContextMenu!.IsOpen = false;
        _chrome.Child = _expandedContent;
        _chrome.CornerRadius = new CornerRadius(CornerRadiusPx);
        _window.Width = _restoreWidth;
        RefreshCompactIcon();
        PositionWindow();
        _window.UpdateLayout();
        _convoScroll.ScrollToEnd();
    }

    private void RefreshCompactIcon()
    {
        var rotation = (RotateTransform)_iconRing.RenderTransform;
        bool active = IsCompact && _model.Phase.IsBusy && _model.Phase is not AgentPhase.Paused;
        _iconRing.Visibility = active ? Visibility.Visible : Visibility.Hidden;
        rotation.BeginAnimation(RotateTransform.AngleProperty, active
            ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever } : null);
        _iconGlyph.Text = _model.Phase switch { AgentPhase.Paused => "Ⅱ", AgentPhase.Error => "!", _ => "✦" };
        _iconGlyph.Foreground = _model.Phase is AgentPhase.Error ? BrandColors.ErrorRed : BrandColors.AccentBrush;
        _icon.ToolTip = _model.Phase.IsBusy ? "Restore Freefall · Drag to move · Right-click to stop"
            : "Restore Freefall · Drag to move";
    }

    public void FocusInput()
    {
        if (_disposed) return;
        Show();
        Expand();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _inputBox.Focus();
        Keyboard.Focus(_inputBox);
        _inputBox.CaretIndex = _inputBox.Text.Length;
    }

    public void RestoreDraft(string text)
    {
        if (string.IsNullOrEmpty(_inputBox.Text)) _inputBox.Text = text;
    }

    public void ResetPosition()
    {
        _draggedTopLeftDip = _iconPosition = _restorePosition = null;
        if (_window.IsVisible) PositionWindow();
    }

    public void SetListening(bool listening)
    {
        _model.IsListening = listening;
        RefreshMicVisual();
    }

    public void SetVoiceLevel(float level)
    {
        float clamped = Math.Clamp(level, 0f, 1f);
        _smoothedVoiceLevel = clamped >= _smoothedVoiceLevel ? clamped : _smoothedVoiceLevel * 0.55f + clamped * 0.45f;
        UpdateWaveBars(_smoothedVoiceLevel);
    }

    public void SetLiveTranscript(string? text) => _model.LiveTranscript = text;
    public void SetModel(string modelId) => _model.ModelId = modelId;
    public void SetSetupHint(string? text) => _model.SetupHint = text;

    // IAgentUI
    public void AgentPhaseChanged(AgentPhase phase)
    {
        if (phase is not AgentPhase.Confirming) ResolveConfirmation(false);
        _model.Phase = phase;
    }
    public void AgentActivity(string? text) => _model.Activity = text;
    public void AgentSaid(string text) => _model.AppendMessage(ConversationSender.Agent, text);
    public void AgentError(string text) => _model.AppendMessage(ConversationSender.Error, text);
    public void AgentMetrics(TurnMetrics metrics) => _model.Metrics = metrics;

    public void AgentTaskStarted(string instruction)
    {
        _model.AppendMessage(ConversationSender.User, instruction);
        _model.Metrics = null;
        _model.Activity = null;
    }

    public Task<bool> AgentConfirmAsync(string question)
    {
        _confirmTcs?.TrySetResult(false);
        Expand();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmTcs = tcs;
        _confirmShownTick = Stopwatch.GetTimestamp();
        _model.PendingConfirmation = question;

        if (!_window.IsVisible)
        {
            Show();
        }
        UpdateConfirmHints();
        return tcs.Task;
    }

    public void DebugSnapshot(string path, string scenario)
    {
        if (scenario is "details" or "compact")
        {
            _model.SetupHint = null;
            _model.ModelId = AppSettings.MakeModelId("openai", ModelPreset.OpenAI.DefaultModel);
            _model.AppendMessage(ConversationSender.User, "Find the search bar and highlight it");
            _model.Phase = AgentPhase.ActingInstance;
            _model.Activity = "Highlighting the search bar";
        }
        else
        {
            _model.ClearConversation();
            _model.SetupHint = null;
            _model.Phase = AgentPhase.IdleInstance;
        }
        Show();
        if (scenario == "compact") MinimizeToIcon();
        else Expand();
        Win32WindowHelper.RenderWindowToPng(_window, path, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _progressTimer.Stop();
        if (_overlay is not null) _overlay.PointerWillMove -= OnAgentPointerWillMove;
        _passThroughCts?.Cancel();
        _passThroughCts?.Dispose();
        _confirmTcs?.TrySetResult(false);
        _window.Close();
    }

    private void ResolveConfirmation(bool approved)
    {
        if (_confirmTcs is null) return;
        var tcs = _confirmTcs;
        _confirmTcs = null;
        _model.PendingConfirmation = null;
        tcs.TrySetResult(approved);
    }

    private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            MinimizeToIcon();
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            HandleReturn();
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_model.PendingConfirmation is not null)
            {
                ResolveConfirmation(false);
                return;
            }
            if (_model.Phase.IsBusy)
            {
                long now = Stopwatch.GetTimestamp();
                if (_lastEscapeTick != 0 && Stopwatch.GetElapsedTime(_lastEscapeTick, now).TotalSeconds <= DoubleEscapeWindowSeconds)
                {
                    _lastEscapeTick = 0;
                    Delegate?.PanelRequestedStop();
                }
                else
                {
                    _lastEscapeTick = now;
                }
                return;
            }
            if (!string.IsNullOrEmpty(_inputBox.Text))
                _inputBox.Text = "";
            else
                Hide();
        }
    }

    private void HandleReturn()
    {
        string text = _inputBox.Text.Trim();
        if (_model.PendingConfirmation is not null)
        {
            if (text.Length > 0)
            {
                _inputBox.Text = "";
                Delegate?.PanelRequestedStop();
                ResolveConfirmation(false);
                Delegate?.PanelSubmitted(text);
                return;
            }
            if (!string.IsNullOrEmpty(_inputBox.Text))
            {
                _inputBox.Text = "";
                return;
            }
            // Safety delay: ignore accidental Return right as the confirmation card appears
            if (Stopwatch.GetElapsedTime(_confirmShownTick).TotalSeconds >= ConfirmReturnDelaySeconds)
            {
                ResolveConfirmation(true);
            }
            return;
        }

        if (text.Length == 0) return;
        _inputBox.Text = "";
        Delegate?.PanelSubmitted(text);
    }

    private async void OnAgentPointerWillMove(object? sender, AgentPointerMoveEventArgs e)
    {
        if (!_window.IsVisible) return;
        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == nint.Zero) return;

        if (Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32Native.RECT rc, System.Runtime.InteropServices.Marshal.SizeOf<Win32Native.RECT>()) != 0)
            return;

        var expanded = new RectD(rc.Left - 4, rc.Top - 4, rc.Width + 8, rc.Height + 8);
        if (!expanded.Contains(e.TargetPhysicalPoint)) return;

        _passThroughCts?.Cancel();
        _passThroughCts?.Dispose();
        var cts = new CancellationTokenSource();
        _passThroughCts = cts;

        Win32WindowHelper.SetClickThrough(_window, true);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, e.DurationSeconds) + 0.6), cts.Token);
            if (!cts.IsCancellationRequested)
                Win32WindowHelper.SetClickThrough(_window, false);
        }
        catch (OperationCanceledException) { }
    }

    private void PositionWindow()
    {
        if (IsCompact) _window.Width = IconSize;
        var position = IsCompact ? _iconPosition : _restorePosition ?? _draggedTopLeftDip;
        if (!IsCompact) _restorePosition = null;
        if (_hasBeenShown && position is { } saved)
        {
            _window.Left = saved.X;
            _window.Top = saved.Y;
            return;
        }

        var cursor = Win32Native.GetCursorPos(out var pt) ? new PointD(pt.X, pt.Y) : PointD.Zero;
        var screen = ScreenGeometry.ScreenContaining(cursor) ?? ScreenGeometry.PrimaryScreen();
        if (screen is not { } sc) return;

        double dpi = sc.DpiScale > 0 ? sc.DpiScale : 1.0;
        double workLeft = sc.WorkingArea.X / dpi;
        double workTop = sc.WorkingArea.Y / dpi;
        double workWidth = sc.WorkingArea.Width / dpi;

        if (IsCompact)
        {
            _window.Left = workLeft + Math.Max(0, workWidth - IconSize - TopInset);
            // Keep the icon clear of the target window's minimize, maximize and close buttons.
            _window.Top = workTop + Math.Max(0, (sc.WorkingArea.Height / dpi - IconSize) / 2);
            return;
        }
        _window.Width = Math.Min(PanelWidth, workWidth);
        _window.Left = workLeft + Math.Max(0, (workWidth - _window.Width) / 2.0);
        _window.Top = workTop + TopInset;
    }

    private void OpenModelContextMenu()
    {
        var menu = new ContextMenu();
        var sections = _settings.ModelMenuSections();
        foreach (var sec in sections)
        {
            var header = new MenuItem { Header = sec.Title, FontWeight = FontWeights.SemiBold };
            menu.Items.Add(header);
            foreach (var choice in sec.Choices)
            {
                var item = new MenuItem
                {
                    Header = choice.Title,
                    IsCheckable = true,
                    IsChecked = choice.Id == _settings.Model
                };
                string id = choice.Id;
                item.Click += (_, _) => Delegate?.PanelSelectedModel(id);
                header.Items.Add(item);
            }
        }
        menu.Items.Add(new Separator());
        var newConvo = new MenuItem { Header = "New Conversation" };
        newConvo.Click += (_, _) => Delegate?.PanelRequestedNewConversation();
        menu.Items.Add(newConvo);

        var settingsItem = new MenuItem { Header = "Settings…" };
        settingsItem.Click += (_, _) => Delegate?.PanelRequestedSettings();
        menu.Items.Add(settingsItem);

        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.PlacementTarget = _modelBtn;
        menu.IsOpen = true;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CommandPanelModel.Phase):
                _phaseStart = Stopwatch.GetTimestamp();
                _progressTimer.IsEnabled = _model.Phase is AgentPhase.Starting or AgentPhase.Thinking;
                RefreshStatusGlyph();
                RefreshCompactIcon();
                _stopBtn.Visibility = _model.Phase.IsBusy ? Visibility.Visible : Visibility.Collapsed;
                _modelBtn.IsEnabled = !_model.Phase.IsBusy;
                RefreshFooter();
                break;
            case nameof(CommandPanelModel.ModelId):
            case nameof(CommandPanelModel.ShortModelName):
                _modelLabel.Text = _model.ShortModelName;
                _modelBtn.ToolTip = ModelChoice.DisplayName(_model.ModelId);
                break;
            case nameof(CommandPanelModel.SetupHint):
                if (string.IsNullOrWhiteSpace(_model.SetupHint))
                {
                    _setupHintBox.Visibility = Visibility.Collapsed;
                }
                else
                {
                    CommandHighlightHelper.PopulateRichText(_setupHintText, _model.SetupHint, BrandColors.TextPrimary);
                    _setupHintBox.Visibility = Visibility.Visible;
                }
                break;
            case nameof(CommandPanelModel.LiveTranscript):
                _liveTranscriptText.Text = _model.LiveTranscript ?? "";
                _liveTranscriptText.Visibility = string.IsNullOrWhiteSpace(_model.LiveTranscript) ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(CommandPanelModel.PendingConfirmation):
                _minimizeBtn.IsEnabled = _model.PendingConfirmation is null;
                _confirmQuestionText.Text = _model.PendingConfirmation ?? "";
                _confirmCard.Visibility = _model.PendingConfirmation is null ? Visibility.Collapsed : Visibility.Visible;
                UpdateConfirmHints();
                break;
            case nameof(CommandPanelModel.Activity):
            case nameof(CommandPanelModel.LatencyText):
                RefreshFooter();
                break;
        }

        _detailsDrawer.Visibility = _model.HasDetails ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshFooter()
    {
        int seconds = (int)Stopwatch.GetElapsedTime(_phaseStart).TotalSeconds;
        _activityText.Text = _model.Phase switch
        {
            AgentPhase.Paused => "Paused while you use the computer",
            AgentPhase.Starting => $"Reading the active window · {seconds}s",
            AgentPhase.Thinking => $"Waiting for {ModelChoice.ShortName(_model.ModelId)} · {seconds}s · Esc twice to stop",
            AgentPhase.Confirming => "Waiting for your approval",
            _ => _model.Activity ?? ""
        };
        _latencyText.Text = _model.LatencyText ?? "";
        _latencyBadge.Visibility = _model.LatencyText is null ? Visibility.Collapsed : Visibility.Visible;
        _footerRow.Visibility = _activityText.Text.Length > 0 || _model.LatencyText is not null
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshConversationUI()
    {
        _convoStack.Children.Clear();
        foreach (var msg in _model.Messages)
        {
            if (msg.Sender == ConversationSender.User)
            {
                _convoStack.Children.Add(new TextBlock
                {
                    Text = msg.Text,
                    FontFamily = BrandColors.SansFont,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrandColors.TextPrimary,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 4)
                });
            }
            else if (msg.Sender == ConversationSender.Agent)
            {
                _convoStack.Children.Add(new TextBlock
                {
                    Text = msg.Text,
                    FontFamily = BrandColors.SansFont,
                    FontSize = 13,
                    Foreground = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(230, 244, 244, 245))),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                });
            }
            else
            {
                var row = new DockPanel();
                var icon = new TextBlock { Text = "⚠", FontSize = 11.5, Foreground = BrandColors.ErrorRed, Margin = new Thickness(0, 0, 6, 0) };
                DockPanel.SetDock(icon, Dock.Left);
                var tb = new TextBlock { FontFamily = BrandColors.SansFont, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
                CommandHighlightHelper.PopulateRichText(tb, msg.Text, BrandColors.ErrorRed);
                row.Children.Add(icon);
                row.Children.Add(tb);
                _convoStack.Children.Add(new Border
                {
                    Background = BrandColors.ErrorFill,
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(8, 6, 8, 6),
                    Margin = new Thickness(0, 2, 0, 6),
                    Child = row
                });
            }
        }
        _convoScroll.Visibility = _model.Messages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _detailsDrawer.Visibility = _model.HasDetails ? Visibility.Visible : Visibility.Collapsed;
        _convoScroll.ScrollToEnd();
    }

    private void RefreshStatusGlyph()
    {
        _statusGlyphHost.Children.Clear();
        _statusCircle.Background = BrandColors.Frozen(new SolidColorBrush(
            WpfColor.FromArgb((byte)(_model.Phase is AgentPhase.Idle ? 36 : 51), BrandColors.Accent.R, BrandColors.Accent.G, BrandColors.Accent.B)));

        switch (_model.Phase)
        {
            case AgentPhase.Idle:
                _statusGlyphHost.Children.Add(new TextBlock
                {
                    Text = "✦", FontSize = 13, FontWeight = FontWeights.SemiBold,
                    Foreground = BrandColors.AccentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
                break;

            case AgentPhase.Starting:
            case AgentPhase.Thinking:
            {
                var dot = new Ellipse
                {
                    Width = 8, Height = 8, Fill = BrandColors.AccentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                dot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1.0, 0.3, TimeSpan.FromSeconds(0.75))
                {
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever
                });
                _statusGlyphHost.Children.Add(dot);
                break;
            }

            case AgentPhase.Acting:
            {
                var ring = new Ellipse
                {
                    Width = 14, Height = 14,
                    Stroke = BrandColors.AccentBrush, StrokeThickness = 2,
                    StrokeDashArray = new DoubleCollection { 6, 3 },
                    RenderTransformOrigin = new WpfPoint(0.5, 0.5),
                    RenderTransform = new RotateTransform()
                };
                ((RotateTransform)ring.RenderTransform).BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
                _statusGlyphHost.Children.Add(ring);
                break;
            }

            case AgentPhase.Confirming:
                _statusGlyphHost.Children.Add(new TextBlock
                {
                    Text = "✋", FontSize = 12, Foreground = BrandColors.AccentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
                break;

            case AgentPhase.Paused:
                _statusGlyphHost.Children.Add(new TextBlock
                {
                    Text = "❚❚", FontSize = 10, Foreground = BrandColors.TextSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
                break;

            case AgentPhase.Error:
                _statusGlyphHost.Children.Add(new TextBlock
                {
                    Text = "⚠", FontSize = 13, Foreground = BrandColors.ErrorRed,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
                break;
        }
    }

    private void RefreshMicVisual()
    {
        _micIconHost.Children.Clear();
        if (_model.IsListening)
        {
            _micBtn.Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(42, BrandColors.Accent.R, BrandColors.Accent.G, BrandColors.Accent.B)));
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            for (int i = 0; i < 5; i++)
            {
                var bar = new Border
                {
                    Width = 2.5,
                    Height = 3.0,
                    CornerRadius = new CornerRadius(1.25),
                    Background = BrandColors.AccentBrush,
                    Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                _waveBars[i] = bar;
                panel.Children.Add(bar);
            }
            _micIconHost.Children.Add(panel);
            UpdateWaveBars(_smoothedVoiceLevel);
        }
        else
        {
            _micBtn.Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(20, 255, 255, 255)));
            _micIconHost.Children.Add(new TextBlock
            {
                Text = "\uE720", FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12.5,
                Foreground = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromArgb(192, 255, 255, 255))),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
    }

    private void UpdateWaveBars(float level)
    {
        if (!_model.IsListening) return;
        for (int i = 0; i < 5; i++)
        {
            if (_waveBars[i] is null) continue;
            double targetH = 3.0 + 11.0 * level * BarWeights[i];
            _waveBars[i].BeginAnimation(FrameworkElement.HeightProperty, new DoubleAnimation(targetH, TimeSpan.FromMilliseconds(80)));
        }
    }

    private void UpdateConfirmHints()
    {
        var vis = _model.PanelIsKey ? Visibility.Visible : Visibility.Collapsed;
        _confirmEscHint.Visibility = vis;
        _confirmEnterHint.Visibility = vis;
    }

    private static Button MakeCircleButton(double size, SolidColorBrush bg, UIElement content, string tooltip) => new()
    {
        Width = size,
        Height = size,
        Background = bg,
        Content = content,
        ToolTip = tooltip,
        Cursor = Cursors.Hand,
        Style = CreateFlatButtonStyle(size / 2.0)
    };

    private static Style CreateFlatButtonStyle(double radius)
    {
        var style = new Style(typeof(Button));
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(cp);
        template.VisualTree = border;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.78));
        style.Triggers.Add(hover);
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.6));
        style.Triggers.Add(pressed);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        return style;
    }
}
