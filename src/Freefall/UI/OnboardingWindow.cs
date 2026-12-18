using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Freefall.App;
using Freefall.Contracts;
using FreefallCore;
using WpfColor = System.Windows.Media.Color;

namespace Freefall.UI;

/// <summary>
/// First-launch onboarding checklist window guiding AI provider setup, Windows UIA/Screen Capture readiness,
/// optional Voice permissions, and MCP usage from Codex.
/// </summary>
public sealed class OnboardingWindowController : IDisposable
{
    private readonly AppSettings _settings;
    private readonly APIKeyStore _apiKeys;
    private readonly IPermissionsProviding _permissions;
    private readonly Func<ClaudeStatus> _cliStatusProvider;
    private readonly Action _recheckCli;

    private Window? _window;
    private StackPanel? _aiStepBody;
    private Border? _aiBadge;
    private Button? _startBtn;
    private ComboBox? _providerCombo;
    private bool _suppressEvents;

    public Action? OnFinish { get; set; }

    public OnboardingWindowController(
        AppSettings settings,
        APIKeyStore apiKeys,
        IPermissionsProviding permissions,
        Func<ClaudeStatus> cliStatusProvider,
        Action recheckCli)
    {
        _settings = settings;
        _apiKeys = apiKeys;
        _permissions = permissions;
        _cliStatusProvider = cliStatusProvider;
        _recheckCli = recheckCli;
    }

    public void Show()
    {
        _window ??= BuildWindow();
        RefreshAI();
        if (!_window.IsVisible) _window.Show();
        _window.Activate();
    }

    public void RefreshStatus()
    {
        if (_settings.IsCliSelected || _providerCombo?.SelectedValue as string != _settings.SelectedProviderId)
            RefreshAI();
        else
            UpdateStartEnabled();
    }

    public void DebugSnapshot(string outputPath, string modelId)
    {
        _settings.Model = modelId;
        _window?.Close();
        var w = BuildWindow();
        _window = w;
        RefreshAI();
        Win32WindowHelper.RenderWindowToPng(w, outputPath, BrandColors.WindowBg.Color);
    }

    public void Dispose()
    {
        _window?.Close();
        _window = null;
    }

    private Window BuildWindow()
    {
        var w = new Window
        {
            Title = "Welcome to Freefall",
            Width = Math.Min(640, SystemParameters.WorkArea.Width),
            MaxHeight = SystemParameters.WorkArea.Height,
            SizeToContent = SizeToContent.Height,
            MinHeight = Math.Min(480, SystemParameters.WorkArea.Height),
            Background = BrandColors.WindowBg,
            Foreground = BrandColors.TextPrimary,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        w.SourceInitialized += (_, _) => Win32WindowHelper.ApplyExcludeFromCapture(w);

        w.Closed += (_, _) => { if (_window == w) _window = null; };
        var root = new StackPanel { Margin = new Thickness(24, 16, 24, 20) };

        // Header
        root.Children.Add(new TextBlock
        {
            Text = "✦",
            FontSize = 28,
            Foreground = BrandColors.AccentBrush,
            Margin = new Thickness(0, 0, 0, 6)
        });
        root.Children.Add(new TextBlock
        {
            Text = "Welcome to Freefall",
            FontFamily = BrandColors.SansFont,
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrandColors.TextPrimary
        });
        root.Children.Add(new TextBlock
        {
            Text = "Choose where to send your instructions, screen text and screenshots. Double-press Esc to stop a task.",
            FontSize = 13,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 16)
        });

        // Checklist card
        var card = new Border
        {
            Background = BrandColors.SectionBg,
            BorderBrush = BrandColors.SectionBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16)
        };
        var cardStack = new StackPanel();

        // Step 1: AI Model
        var items = new List<KeyValuePair<string, string>>
        {
            new(AppSettings.CodexProviderId, "Codex CLI"),
            new(AppSettings.AntigravityProviderId, "Antigravity CLI"),
        };
        foreach (var p in ModelPreset.All) items.Add(new(p.Id, p.Title));

        _providerCombo = new ComboBox
        {
            MaxWidth = 300,
            ItemsSource = items,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            Margin = new Thickness(0, 6, 0, 8)
        };
        _providerCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            if (_providerCombo.SelectedValue is string pid)
            {
                _settings.SelectProvider(pid);
                RefreshAI();
            }
        };
        _aiStepBody = new StackPanel();
        var step1 = new StackPanel();
        step1.Children.Add(_providerCombo);
        step1.Children.Add(_aiStepBody);
        var step1Panel = MakeStep(1, "AI model", step1, false, out _aiBadge);
        cardStack.Children.Add(step1Panel);

        // Step 2: Screen Capture
        cardStack.Children.Add(MakeStep(2, "Screen Capture", new TextBlock
        {
            Text = "Ready on Windows desktop (Freefall's own overlay and command bar stay excluded from screenshots).",
            FontSize = 12,
            Foreground = BrandColors.GreenOk,
            TextWrapping = TextWrapping.Wrap
        }, _permissions.State(PermissionKind.ScreenRecording) == PermissionState.Granted));

        // Step 3: UI Automation & Input
        cardStack.Children.Add(MakeStep(3, "UI Automation & Input", new TextBlock
        {
            Text = "Ready for standard desktop apps, browsers, and Office/Electron windows.",
            FontSize = 12,
            Foreground = BrandColors.GreenOk,
            TextWrapping = TextWrapping.Wrap
        }, _permissions.State(PermissionKind.Accessibility) == PermissionState.Granted));

        // Step 4: Voice (Optional)
        var voiceRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var micState = _permissions.State(PermissionKind.Microphone);
        voiceRow.Children.Add(new TextBlock
        {
            Text = micState == PermissionState.Granted ? "Microphone & SAPI Speech ready (Optional)" : "Optional — check Windows Microphone privacy settings",
            FontSize = 12,
            Foreground = micState == PermissionState.Granted ? BrandColors.GreenOk : BrandColors.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center
        });
        var micBtn = new Button
        {
            Content = "Settings",
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(8, 3, 8, 3),
            Background = BrandColors.SubtleButtonFill,
            Foreground = BrandColors.TextPrimary,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        micBtn.Click += (_, _) => _permissions.OpenSystemSettings(PermissionKind.Microphone);
        voiceRow.Children.Add(micBtn);
        cardStack.Children.Add(MakeStep(4, "Microphone & Speech Recognition", voiceRow, micState == PermissionState.Granted, isLast: true));

        card.Child = cardStack;
        root.Children.Add(card);

        // Footer
        var footer = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        var startTemplate = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(cpFactory);
        startTemplate.VisualTree = borderFactory;

        _startBtn = new Button
        {
            Content = "Start",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(20, 7, 20, 7),
            Background = BrandColors.AccentBrush,
            Foreground = BrandColors.Frozen(new SolidColorBrush(BrandColors.ContrastTextColor(BrandColors.Accent))),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Template = startTemplate
        };
        _startBtn.Click += (_, _) => Finish(w);
        DockPanel.SetDock(_startBtn, Dock.Right);
        footer.Children.Add(_startBtn);

        var skipBtn = new Button
        {
            Content = "Continue anyway",
            FontSize = 12.5,
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 8, 0),
            Background = BrandColors.SubtleButtonFill,
            Foreground = BrandColors.TextSecondary,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        skipBtn.Click += (_, _) => Finish(w);
        DockPanel.SetDock(skipBtn, Dock.Right);
        footer.Children.Add(skipBtn);

        footer.Children.Add(new TextBlock
        {
            Text = $"Press {_settings.HotKey.DisplayName()} anywhere to open Freefall.",
            FontSize = 11.5,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(footer);

        w.Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return w;
    }

    private void RefreshAI()
    {
        if (_aiStepBody is null || _providerCombo is null || _startBtn is null) return;

        _suppressEvents = true;
        _providerCombo.SelectedValue = _settings.SelectedProviderId;
        _suppressEvents = false;

        _aiStepBody.Children.Clear();
        var preset = _settings.ApiPreset;
        if (_settings.IsCliSelected)
        {
            var st = _cliStatusProvider();
            _aiStepBody.Children.Add(new TextBlock
            {
                Text = st.CanLaunch
                    ? $"{st.Detail ?? _settings.SelectedCliTitle} ({st.Version ?? "ready"}). No API key needed."
                    : st.Detail ?? $"Checking {_settings.SelectedCliTitle}…",
                FontSize = 12,
                Foreground = st.CanLaunch ? BrandColors.GreenOk : BrandColors.TextSecondary,
                TextWrapping = TextWrapping.Wrap
            });
            var recheck = new Button
            {
                Content = "Re-check",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(10, 4, 10, 4),
                Background = BrandColors.SubtleButtonFill,
                Foreground = BrandColors.TextPrimary,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            recheck.Click += (_, _) => _recheckCli();
            _aiStepBody.Children.Add(recheck);
        }
        else if (preset is not null)
        {
            _aiStepBody.Children.Add(new ProviderSetupPanel(_settings, _apiKeys, preset, compact: true, UpdateStartEnabled));
        }
        UpdateStartEnabled();
    }

    private void UpdateStartEnabled()
    {
        if (_startBtn is null) return;
        var st = _cliStatusProvider();
        bool aiReady = _settings.IsAiReady(_apiKeys.HasKey, st);
        if (_aiBadge is not null)
        {
            _aiBadge.Background = aiReady ? BrandColors.GreenOk : BrandColors.AccentBrush;
            if (_aiBadge.Child is TextBlock tb)
                tb.Text = aiReady ? "✓" : "1";
        }
        bool ready = aiReady &&
                     _permissions.State(PermissionKind.ScreenRecording) == PermissionState.Granted &&
                     _permissions.State(PermissionKind.Accessibility) == PermissionState.Granted;
        _startBtn.IsEnabled = ready;
        _startBtn.Opacity = ready ? 1.0 : 0.7;
        _startBtn.Background = ready ? BrandColors.AccentBrush : BrandColors.SubtleButtonFill;
        _startBtn.Foreground = ready
            ? BrandColors.Frozen(new SolidColorBrush(BrandColors.ContrastTextColor(BrandColors.Accent)))
            : BrandColors.TextSecondary;
    }

    private void Finish(Window w)
    {
        _settings.HasCompletedOnboarding = true;
        w.Hide();
        OnFinish?.Invoke();
    }

    private static StackPanel MakeStep(int num, string title, UIElement body, bool ok, bool isLast = false) =>
        MakeStep(num, title, body, ok, out _, isLast);

    private static StackPanel MakeStep(int num, string title, UIElement body, bool ok, out Border badge, bool isLast = false)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, isLast ? 0 : 12) };
        badge = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
            Background = ok ? BrandColors.GreenOk : BrandColors.AccentBrush,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock
            {
                Text = ok ? "✓" : num.ToString(),
                FontSize = 11.5, FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        DockPanel.SetDock(badge, Dock.Left);
        row.Children.Add(badge);

        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontFamily = BrandColors.SansFont,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrandColors.TextPrimary
        });
        content.Children.Add(body);
        row.Children.Add(content);

        var wrap = new StackPanel();
        wrap.Children.Add(row);
        return wrap;
    }
}
