using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Freefall.App;
using Freefall.Contracts;
using Freefall.SystemServices;
using FreefallCore;
using WpfColor = System.Windows.Media.Color;

namespace Freefall.UI;

/// <summary>
/// Full Freefall Settings window covering all 7 configuration sections:
/// AI provider, CLI status, Behavior, Voice, Shortcut, Custom instructions, and Permissions.
/// </summary>
public sealed class SettingsWindowController : IDisposable
{
    private readonly AppSettings _settings;
    private readonly APIKeyStore _apiKeys;
    private readonly IPermissionsProviding _permissions;
    private readonly Func<ClaudeStatus> _cliStatusProvider;
    private readonly Action _recheckCli;
    private readonly bool _autosaveBounds;

    private Window? _window;
    private StackPanel? _providerHost;
    private Border? _cliCard;
    private StackPanel? _cliSection;
    private TextBlock? _cliSectionTitle;
    private TextBlock? _cliStatusText;
    private TextBlock? _cliPathText;
    private TextBox? _cliOverrideBox;
    private TextBlock? _cliHintText;
    private TextBlock? _privacyFooter;
    private ComboBox? _providerCombo;
    private bool _suppressUiEvents;

    public SettingsWindowController(
        AppSettings settings,
        APIKeyStore apiKeys,
        IPermissionsProviding permissions,
        Func<ClaudeStatus> cliStatusProvider,
        Action recheckCli,
        bool autosaveBounds = true)
    {
        _settings = settings;
        _apiKeys = apiKeys;
        _permissions = permissions;
        _cliStatusProvider = cliStatusProvider;
        _recheckCli = recheckCli;
        _autosaveBounds = autosaveBounds;
    }

    public void Show()
    {
        if (_window is null)
        {
            _window = BuildWindow();
        }
        RefreshProviderContent();
        RefreshCliStatus();
        if (!_window.IsVisible)
            _window.Show();
        _window.Activate();
    }

    public void SyncSelection()
    {
        if (_window?.IsVisible == true) RefreshProviderContent();
    }

    public void RefreshCliStatus()
    {
        if (_cliStatusText is null || _cliPathText is null) return;
        var st = _cliStatusProvider();
        if (!st.IsInstalled && st.Detail?.StartsWith("Checking ", StringComparison.Ordinal) == true)
        {
            _cliStatusText.Text = st.Detail;
            _cliStatusText.Foreground = BrandColors.TextSecondary;
            _cliPathText.Text = "Checking…";
        }
        else if (!st.IsInstalled)
        {
            _cliStatusText.Text = st.Detail ?? "CLI not found";
            _cliStatusText.Foreground = BrandColors.ErrorRed;
            _cliPathText.Text = "Not found";
        }
        else if (!st.CanLaunch)
        {
            _cliStatusText.Text = st.Detail ?? "Installed (not signed in)";
            _cliStatusText.Foreground = BrandColors.AccentBrush;
            _cliPathText.Text = st.CliPath ?? "";
        }
        else
        {
            _cliStatusText.Text = $"{st.Detail ?? "Ready"} ({st.Version ?? "ok"})";
            _cliStatusText.Foreground = BrandColors.GreenOk;
            _cliPathText.Text = st.CliPath ?? "";
        }
    }

    public void DebugSnapshot(string outputPath, string modelId)
    {
        _settings.Model = modelId;
        _window?.Close();
        var w = BuildWindow();
        _window = w;
        RefreshProviderContent();
        RefreshCliStatus();
        Win32WindowHelper.RenderWindowToPng(w, outputPath, BrandColors.WindowBg.Color);
    }

    public void Dispose()
    {
        var window = _window;
        _window = null;
        window?.Close();
    }

    private Window BuildWindow()
    {
        var w = new Window
        {
            Title = "Freefall Settings",
            Width = 650,
            Height = Math.Min(740, SystemParameters.WorkArea.Height),
            MinWidth = 520,
            MinHeight = 460,
            Background = BrandColors.WindowBg,
            Foreground = BrandColors.TextPrimary,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };

        if (_autosaveBounds && _settings.SettingsWindowBounds is { } b && b.Width >= 460 && b.Height >= 420)
        {
            if (double.IsFinite(b.Left) && double.IsFinite(b.Top) &&
                b.Left + b.Width > SystemParameters.VirtualScreenLeft + 80 &&
                b.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 &&
                b.Top >= SystemParameters.VirtualScreenTop &&
                b.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80)
            {
                w.Left = b.Left;
                w.Top = b.Top;
                w.Width = Math.Min(b.Width, SystemParameters.VirtualScreenWidth);
                w.Height = Math.Min(b.Height, SystemParameters.VirtualScreenHeight);
                w.WindowStartupLocation = WindowStartupLocation.Manual;
            }
        }

        w.SourceInitialized += (_, _) => Win32WindowHelper.ApplyExcludeFromCapture(w);
        w.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                w.Hide();
            }
        };
        w.Closing += (_, e) =>
        {
            if (_autosaveBounds)
            {
                _settings.SettingsWindowBounds = new WindowBoundsData(w.Left, w.Top, w.Width, w.Height);
            }
            if (_autosaveBounds && _window == w && Application.Current is not null)
            {
                e.Cancel = true;
                w.Hide();
            }
        };

        var root = new DockPanel();

        // Bottom Bar
        var bottomBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = BrandColors.SectionBorder,
            Padding = new Thickness(20, 12, 20, 12),
            Background = BrandColors.SectionBg
        };
        var bottomDock = new DockPanel();
        var doneBtn = new Button
        {
            Content = "Done",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Background = BrandColors.AccentBrush,
            Foreground = BrandColors.Frozen(new SolidColorBrush(BrandColors.ContrastTextColor(BrandColors.Accent))),
            Padding = new Thickness(18, 6, 18, 6),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        doneBtn.Click += (_, _) => w.Hide();
        DockPanel.SetDock(doneBtn, Dock.Right);
        bottomDock.Children.Add(doneBtn);
        bottomDock.Children.Add(new TextBlock
        {
            Text = "Changes are saved as you make them.",
            FontSize = 11.5,
            Foreground = BrandColors.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center
        });
        bottomBar.Child = bottomDock;
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        root.Children.Add(bottomBar);

        // Scrollable form
        var formStack = new StackPanel { Margin = new Thickness(20, 16, 20, 20) };

        // 1. AI provider
        var aiCard = MakeSection("AI provider");
        _providerCombo = new ComboBox { MinWidth = 260, FontSize = 13 };
        var providerItems = new List<KeyValuePair<string, string>>
        {
            new(AppSettings.CodexProviderId, "Codex CLI"),
            new(AppSettings.AntigravityProviderId, "Antigravity CLI"),
        };
        foreach (var p in ModelPreset.All)
            providerItems.Add(new(p.Id, p.Title));
        _providerCombo.ItemsSource = providerItems;
        _providerCombo.DisplayMemberPath = "Value";
        _providerCombo.SelectedValuePath = "Key";
        _providerCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_providerCombo.SelectedValue is string pid)
            {
                _settings.SelectProvider(pid);
                RefreshProviderContent();
            }
        };
        aiCard.Children.Add(MakeRow("Provider", _providerCombo));
        _providerHost = new StackPanel();
        aiCard.Children.Add(_providerHost);
        _privacyFooter = new TextBlock
        {
            FontSize = 11.5,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        aiCard.Children.Add(_privacyFooter);
        formStack.Children.Add(WrapSection(aiCard));

        // 2. CLI status
        _cliSection = new StackPanel();
        _cliStatusText = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var recheckBtn = new Button
        {
            Content = "Re-check",
            Padding = new Thickness(10, 4, 10, 4),
            Background = BrandColors.SubtleButtonFill,
            Foreground = BrandColors.TextPrimary,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand
        };
        recheckBtn.Click += (_, _) => _recheckCli();
        var statusRow = new DockPanel();
        DockPanel.SetDock(recheckBtn, Dock.Right);
        statusRow.Children.Add(recheckBtn);
        statusRow.Children.Add(_cliStatusText);
        _cliSection.Children.Add(MakeRow("Status", statusRow));

        _cliPathText = new TextBlock { FontSize = 12, Foreground = BrandColors.TextSecondary, TextTrimming = TextTrimming.CharacterEllipsis };
        _cliSection.Children.Add(MakeRow("Detected", _cliPathText));

        _cliOverrideBox = new TextBox
        {
            Text = _settings.SelectedCliPath,
            FontSize = 13,
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromRgb(44, 44, 48))),
            Foreground = BrandColors.TextPrimary,
            BorderBrush = BrandColors.SectionBorder,
            Padding = new Thickness(8, 5, 8, 5),
            MinWidth = 240
        };
        _cliOverrideBox.TextChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_settings.IsCliSelected) _settings.SelectedCliPath = _cliOverrideBox.Text;
        };
        _cliSection.Children.Add(MakeRow("CLI path", _cliOverrideBox));
        _cliHintText = new TextBlock
        {
            Text = "Leave blank to auto-detect.",
            FontSize = 11.5,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        _cliSection.Children.Add(_cliHintText);
        var cliCard = MakeSection("CLI runtime");
        _cliSectionTitle = (TextBlock)cliCard.Children[0];
        cliCard.Children.Add(_cliSection);
        _cliCard = WrapSection(cliCard);
        formStack.Children.Add(_cliCard);

        // 3. Behavior
        var beh = MakeSection("Behavior");
        var speedCombo = new ComboBox { MinWidth = 180, ItemsSource = Enum.GetValues<MouseSpeed>(), SelectedItem = _settings.MouseSpeed };
        speedCombo.SelectionChanged += (_, _) => { if (speedCombo.SelectedItem is MouseSpeed ms) _settings.MouseSpeed = ms; };
        beh.Children.Add(MakeRow("Mouse speed", speedCombo));

        var shotCombo = new ComboBox { MinWidth = 180, ItemsSource = Enum.GetValues<ScreenshotPolicy>(), SelectedItem = _settings.ScreenshotPolicy };
        shotCombo.SelectionChanged += (_, _) => { if (shotCombo.SelectedItem is ScreenshotPolicy sp) _settings.ScreenshotPolicy = sp; };
        beh.Children.Add(MakeRow("Screenshots", shotCombo));

        var widthCombo = new ComboBox { MinWidth = 180, ItemsSource = AppSettings.ScreenshotWidthOptions.ToList(), SelectedItem = _settings.ScreenshotWidth };
        widthCombo.SelectionChanged += (_, _) => { if (widthCombo.SelectedItem is int sw) _settings.ScreenshotWidth = sw; };
        beh.Children.Add(MakeRow("Screenshot width", widthCombo));

        var stepsBox = new TextBox
        {
            Text = _settings.MaxStepsPerTask.ToString(),
            Width = 70,
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromRgb(44, 44, 48))),
            Foreground = BrandColors.TextPrimary,
            BorderBrush = BrandColors.SectionBorder,
            Padding = new Thickness(6, 4, 6, 4)
        };
        stepsBox.TextChanged += (_, _) =>
        {
            if (int.TryParse(stepsBox.Text, out int v) && v >= 5 && v <= 200)
                _settings.MaxStepsPerTask = v;
        };
        beh.Children.Add(MakeRow("Max steps per task", stepsBox));

        var pauseCb = MakeCheckBox("Pause when I use the mouse or keyboard", _settings.PauseOnUserInput);
        pauseCb.Checked += (_, _) => _settings.PauseOnUserInput = true;
        pauseCb.Unchecked += (_, _) => _settings.PauseOnUserInput = false;
        beh.Children.Add(pauseCb);

        var keepCb = MakeCheckBox("Keep drawings after a task", _settings.KeepAnnotations);
        keepCb.Checked += (_, _) => _settings.KeepAnnotations = true;
        keepCb.Unchecked += (_, _) => _settings.KeepAnnotations = false;
        beh.Children.Add(keepCb);
        formStack.Children.Add(WrapSection(beh));

        // 4. Voice
        var voice = MakeSection("Voice");
        var locales = new[] { "", "en-US", "en-GB", "es-ES", "fr-FR", "de-DE", "it-IT", "pt-BR", "ja-JP", "ko-KR", "zh-CN", "hi-IN" };
        var locCombo = new ComboBox { MinWidth = 180, ItemsSource = locales, SelectedItem = locales.Contains(_settings.VoiceLocale) ? _settings.VoiceLocale : "" };
        locCombo.SelectionChanged += (_, _) => { if (locCombo.SelectedItem is string s) _settings.VoiceLocale = s; };
        voice.Children.Add(MakeRow("Language (blank=system)", locCombo));

        var pauseValLabel = new TextBlock { Text = $"{_settings.VoiceCommitPause:F2} s", Width = 48, Foreground = BrandColors.TextSecondary, VerticalAlignment = VerticalAlignment.Center };
        var pauseSlider = new Slider { Minimum = 0.4, Maximum = 1.5, SmallChange = 0.05, TickFrequency = 0.05, IsSnapToTickEnabled = true, Width = 160, Value = _settings.VoiceCommitPause };
        pauseSlider.ValueChanged += (_, _) =>
        {
            _settings.VoiceCommitPause = pauseSlider.Value;
            pauseValLabel.Text = $"{pauseSlider.Value:F2} s";
        };
        var sliderRow = new StackPanel { Orientation = Orientation.Horizontal };
        sliderRow.Children.Add(pauseSlider);
        sliderRow.Children.Add(pauseValLabel);
        voice.Children.Add(MakeRow("Send after pause", sliderRow));

        var speakCb = MakeCheckBox("Speak replies", _settings.SpeakReplies);
        speakCb.Checked += (_, _) => _settings.SpeakReplies = true;
        speakCb.Unchecked += (_, _) => _settings.SpeakReplies = false;
        voice.Children.Add(speakCb);
        formStack.Children.Add(WrapSection(voice));

        // 5. Shortcut
        var sc = MakeSection("Shortcut");
        var hkCombo = new ComboBox
        {
            MinWidth = 200,
            ItemsSource = Enum.GetValues<HotKeyPreset>().Select(h => new KeyValuePair<HotKeyPreset, string>(h, h.DisplayName())).ToList(),
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = _settings.HotKey
        };
        hkCombo.SelectionChanged += (_, _) => { if (hkCombo.SelectedValue is HotKeyPreset hk) _settings.HotKey = hk; };
        sc.Children.Add(MakeRow("Open Freefall", hkCombo));
        formStack.Children.Add(WrapSection(sc));

        // 6. Custom instructions
        var ci = MakeSection("Custom instructions");
        var ciBox = new TextBox
        {
            Text = _settings.CustomInstructions,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 84,
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromRgb(44, 44, 48))),
            Foreground = BrandColors.TextPrimary,
            BorderBrush = BrandColors.SectionBorder,
            Padding = new Thickness(8)
        };
        ciBox.TextChanged += (_, _) => _settings.CustomInstructions = ciBox.Text;
        ci.Children.Add(ciBox);
        ci.Children.Add(new TextBlock
        {
            Text = "Added to every task (e.g. \"My default browser is Edge.\").",
            FontSize = 11.5,
            Foreground = BrandColors.TextSecondary,
            Margin = new Thickness(0, 6, 0, 0)
        });
        formStack.Children.Add(WrapSection(ci));

        // 7. Permissions & Diagnostics
        var perm = MakeSection("Permissions & Windows Readiness");
        foreach (var kind in Enum.GetValues<PermissionKind>())
        {
            var st = _permissions.State(kind);
            var badge = new TextBlock
            {
                Text = st == PermissionState.Granted ? "Ready" : st == PermissionState.Denied ? "Denied" : "Not configured",
                Foreground = st == PermissionState.Granted ? BrandColors.GreenOk : BrandColors.AccentBrush,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            var openBtn = new Button
            {
                Content = "Windows Settings",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(8, 0, 0, 0),
                Background = BrandColors.SubtleButtonFill,
                Foreground = BrandColors.TextPrimary,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            var k = kind;
            openBtn.Click += (_, _) => _permissions.OpenSystemSettings(k);
            var pRow = new StackPanel { Orientation = Orientation.Horizontal };
            pRow.Children.Add(badge);
            pRow.Children.Add(openBtn);
            perm.Children.Add(MakeRow(kind.ToString(), pRow));
        }
        perm.Children.Add(new TextBlock
        {
            Text = PermissionsManager.IsProcessElevated
                ? "Running elevated (can inspect & control Admin windows)."
                : "Running standard privilege (Admin windows like Task Manager are protected by UIPI unless Freefall runs as Administrator).",
            FontSize = 11.5,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
        formStack.Children.Add(WrapSection(perm));

        // 8. Use with MCP clients
        var mcp = MakeSection("Use with MCP clients");
        mcp.Children.Add(new TextBlock
        {
            Text = "Optional. Connect another MCP client to Freefall.exe --mcp for Windows controls and annotations. ChatGPT sign-in works without MCP.",
            FontSize = 12,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var copyMcpStatus = new TextBlock
        {
            FontSize = 11.5,
            Foreground = BrandColors.GreenOk,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        var copyMcpBtn = new Button
        {
            Content = "Copy MCP server JSON",
            Padding = new Thickness(12, 5, 12, 5),
            Background = BrandColors.AccentBrush,
            Foreground = BrandColors.Frozen(new SolidColorBrush(BrandColors.ContrastTextColor(BrandColors.Accent))),
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        copyMcpBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(McpServer.BuildMcpConfigJson());
                copyMcpStatus.Text = "Copied to clipboard!";
            }
            catch (Exception ex)
            {
                copyMcpStatus.Text = ex.Message;
            }
        };
        var mcpRow = new StackPanel { Orientation = Orientation.Horizontal };
        mcpRow.Children.Add(copyMcpBtn);
        mcpRow.Children.Add(copyMcpStatus);
        mcp.Children.Add(mcpRow);
        formStack.Children.Add(WrapSection(mcp));

        var scroll = new ScrollViewer { Content = formStack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(scroll);
        w.Content = root;
        return w;
    }

    private void RefreshProviderContent()
    {
        if (_providerHost is null || _providerCombo is null || _privacyFooter is null || _cliSection is null) return;

        _suppressUiEvents = true;
        _providerCombo.SelectedValue = _settings.SelectedProviderId;
        _suppressUiEvents = false;

        _providerHost.Children.Clear();
        var preset = _settings.ApiPreset;

        bool agy = _settings.IsAntigravitySelected;
        bool showCli = _settings.IsCliSelected;
        if (_cliCard is not null)
            _cliCard.Visibility = showCli ? Visibility.Visible : Visibility.Collapsed;
        if (showCli)
        {
            _suppressUiEvents = true;
            if (_cliSectionTitle is not null)
                _cliSectionTitle.Text = agy ? "Antigravity CLI · Google sign-in" : "Codex CLI · ChatGPT sign-in";
            if (_cliOverrideBox is not null)
                _cliOverrideBox.Text = _settings.SelectedCliPath;
            if (_cliHintText is not null)
                _cliHintText.Text = agy
                    ? "Leave blank to detect agy.exe. Run agy login in a terminal to sign in with Google, then re-check."
                    : "Leave blank to detect codex.exe. Run codex login and choose Sign in with ChatGPT if needed.";
            _suppressUiEvents = false;
            RefreshCliStatus();
        }

        if (showCli)
        {
            string provider = _settings.SelectedProviderId;
            string title = _settings.SelectedCliTitle;
            string currentSub = _settings.SelectedModelName;
            var subBox = new TextBox
            {
                Text = currentSub,
                FontSize = 13,
                Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromRgb(44, 44, 48))),
                Foreground = BrandColors.TextPrimary,
                BorderBrush = BrandColors.SectionBorder,
                Padding = new Thickness(8, 5, 8, 5),
                MinWidth = 220,
                ToolTip = "Leave blank to use the CLI default model"
            };
            subBox.TextChanged += (_, _) =>
            {
                if (provider != _settings.SelectedProviderId) return;
                string sub = subBox.Text.Trim();
                _settings.Model = string.IsNullOrEmpty(sub)
                    ? provider
                    : AppSettings.MakeModelId(provider, sub);
            };
            _providerHost.Children.Add(MakeRow("Model override", subBox));
            var list = new Button { Content = "List available models", HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 4), Padding = new Thickness(10, 5, 10, 5) };
            var models = new TextBox { IsReadOnly = true, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap,
                Foreground = BrandColors.TextSecondary, Background = BrandColors.SectionBg, BorderThickness = new Thickness(0),
                MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var test = new Button { Content = agy ? "Test text" : "Test connection", Margin = new Thickness(0, 4, 8, 4),
                Padding = list.Padding, ToolTip = "Send a short test prompt without any screen data" };
            var vision = new Button { Content = "Test vision", Margin = test.Margin,
                Padding = list.Padding, ToolTip = "Send a generated image of six digits without capturing your desktop" };
            var buttons = new WrapPanel();
            buttons.Children.Add(test);
            if (agy) buttons.Children.Add(vision);
            buttons.Children.Add(list);
            test.Click += async (_, _) => await CheckAsync(false);
            vision.Click += async (_, _) => await CheckAsync(true);
            async System.Threading.Tasks.Task CheckAsync(bool useImage)
            {
                string path = _settings.SelectedCliPath, model = _settings.Model, effort = _settings.Effort;
                vision.IsEnabled = test.IsEnabled = list.IsEnabled = false;
                models.Visibility = Visibility.Visible;
                models.Text = useImage ? "Checking a generated image. Your desktop stays private…" : $"Testing {title} with a short prompt…";
                try
                {
                    models.Text = useImage ? await AntigravityVisionCheck.RunAsync(path, model)
                        : agy ? await AntigravityCLI.TestConnectionAsync(path, model)
                        : await CodexCLI.TestConnectionAsync(path, model, effort);
                    if (agy)
                        models.Text += $" Task screenshots remain set to {_settings.ScreenshotPolicy} under Behavior.";
                    _recheckCli();
                }
                catch (Exception ex) { models.Text = ex.Message; }
                finally
                {
                    if (_settings.Model != model || _settings.SelectedCliPath != path || _settings.Effort != effort)
                        models.Text = "Settings changed. Test the new selection.";
                    vision.IsEnabled = test.IsEnabled = list.IsEnabled = true;
                }
            }
            var choices = new ComboBox { Visibility = Visibility.Collapsed, MinWidth = 220,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 4) };
            string? loadedPath = null;
            choices.SelectionChanged += (_, _) =>
            {
                if (choices.SelectedItem is not string slug || provider != _settings.SelectedProviderId) return;
                if (loadedPath != _settings.SelectedCliPath)
                {
                    choices.Visibility = Visibility.Collapsed;
                    models.Text = "The CLI path changed. List models again.";
                    models.Visibility = Visibility.Visible;
                    return;
                }
                subBox.Text = choices.SelectedIndex == 0 ? "" : slug;
            };
            list.Click += async (_, _) =>
            {
                vision.IsEnabled = test.IsEnabled = list.IsEnabled = false;
                models.Visibility = Visibility.Visible;
                choices.Visibility = Visibility.Collapsed;
                string path = _settings.SelectedCliPath;
                models.Text = $"Checking {title} models…";
                try
                {
                    string result = agy ? await AntigravityCLI.AvailableModelsAsync(path)
                        : await CodexCLI.AvailableModelsAsync(path);
                    if (path != _settings.SelectedCliPath || provider != _settings.SelectedProviderId)
                    {
                        models.Text = "Settings changed. List models again.";
                        return;
                    }
                    loadedPath = path;
                    choices.ItemsSource = result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Prepend("Account default").ToList();
                    choices.SelectedItem = subBox.Text.Length == 0 ? "Account default" : subBox.Text;
                    choices.Visibility = Visibility.Visible;
                    models.Visibility = Visibility.Collapsed;
                    choices.IsDropDownOpen = true;
                }
                catch (Exception ex) { models.Text = ex.Message; }
                finally { vision.IsEnabled = test.IsEnabled = list.IsEnabled = true; }
            };
            _providerHost.Children.Add(buttons);
            _providerHost.Children.Add(choices);
            _providerHost.Children.Add(models);

            if (agy)
            {
                _privacyFooter.Text = "Uses your signed-in Antigravity account. Antigravity receives your instructions, visible controls and any screenshots allowed under Behavior. Auto includes an image for visual requests, sparse controls or a model request. Choose Never for text only.";
                return;
            }

            var effortCombo = new ComboBox { MinWidth = 140, ItemsSource = new[] { "low", "medium", "high" }, SelectedItem = _settings.Effort };
            effortCombo.SelectionChanged += (_, _) => { if (effortCombo.SelectedItem is string ef) _settings.Effort = ef; };
            _providerHost.Children.Add(MakeRow("Effort", effortCombo));

            _privacyFooter.Text = "Codex receives your instructions, screen text and any requested screenshots. Leave the model blank for the CLI default.";
        }
        else if (preset is not null)
        {
            var setupPanel = new ProviderSetupPanel(_settings, _apiKeys, preset, compact: false, () => { });
            _providerHost.Children.Add(setupPanel);
            _privacyFooter.Text = $"{preset.Title} receives instructions, screen text and enabled screenshots. Windows encrypts your saved key for this account.";
        }
    }

    private static StackPanel MakeSection(string title)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontFamily = BrandColors.SansFont,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrandColors.TextPrimary,
            Margin = new Thickness(0, 0, 0, 10)
        });
        return panel;
    }

    private static StackPanel MakeSectionWithContent(string title, UIElement content)
    {
        var p = MakeSection(title);
        p.Children.Add(content);
        return p;
    }

    private static Border WrapSection(UIElement child) => new()
    {
        Background = BrandColors.SectionBg,
        BorderBrush = BrandColors.SectionBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14),
        Margin = new Thickness(0, 0, 0, 12),
        Child = child
    };

    private static Grid MakeRow(string label, UIElement control)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(155) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var tb = new TextBlock
        {
            Text = label,
            FontFamily = BrandColors.SansFont,
            FontSize = 13,
            Foreground = BrandColors.TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(tb, 0);
        Grid.SetColumn(control, 1);
        g.Children.Add(tb);
        g.Children.Add(control);
        return g;
    }

    private static CheckBox MakeCheckBox(string label, bool isChecked) => new()
    {
        Content = label,
        IsChecked = isChecked,
        Foreground = BrandColors.TextPrimary,
        FontSize = 13,
        Margin = new Thickness(0, 6, 0, 2)
    };
}
