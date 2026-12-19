using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Freefall.App;
using Freefall.Contracts;
using FreefallCore;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace Freefall.UI;

/// <summary>
/// Reusable dark-themed provider configuration panel (DPAPI API key save/remove/env override,
/// Model picker + custom model + Refresh models, Image input mode, and Test connection) used in Settings & Onboarding.
/// </summary>
internal sealed class ProviderSetupPanel : StackPanel
{
    private readonly AppSettings _settings;
    private readonly APIKeyStore _apiKeys;
    private readonly ModelPreset _preset;
    private readonly bool _compact;
    private readonly Action _onChanged;

    private int _requestId;
    private readonly PasswordBox? _keyBox;
    private readonly TextBlock _keyStatusText;
    private readonly Button _saveKeyBtn;
    private readonly Button _removeKeyBtn;
    private readonly ComboBox _modelCombo;
    private readonly TextBox _customModelBox;
    private readonly Button _useCustomModelBtn;
    private readonly Button? _refreshBtn;
    private readonly ComboBox? _imageModeCombo;
    private readonly Button _testBtn;
    private readonly TextBlock _testResultText;
    private readonly List<string> _listedModels = new();

    public ProviderSetupPanel(AppSettings settings, APIKeyStore apiKeys, ModelPreset preset, bool compact, Action onChanged)
    {
        _settings = settings;
        _apiKeys = apiKeys;
        _preset = preset;
        _compact = compact;
        _onChanged = onChanged;
        Margin = new Thickness(0, 4, 0, 0);

        if (!string.IsNullOrWhiteSpace(preset.SetupNote))
        {
            Children.Add(new TextBlock
            {
                Text = preset.SetupNote,
                FontFamily = BrandColors.SansFont,
                FontSize = 12,
                Foreground = BrandColors.TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });
        }

        // API Key row
        _keyBox = new PasswordBox
        {
            FontFamily = BrandColors.SansFont,
            FontSize = 13,
            Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromRgb(44, 44, 48))),
            Foreground = BrandColors.TextPrimary,
            BorderBrush = BrandColors.SectionBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 5),
            MinWidth = 155,
            Width = 155
        };
        _saveKeyBtn = MakeSmallButton("Save", BrandColors.AccentBrush, BrandColors.ContrastTextColor(BrandColors.Accent));
        _removeKeyBtn = MakeSmallButton("Remove key", BrandColors.SubtleButtonFill, Colors.White);
        _keyStatusText = new TextBlock
        {
            FontFamily = BrandColors.SansFont,
            FontSize = 11.5,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 6)
        };

        {
            var keyControls = new WrapPanel();
            keyControls.Children.Add(_keyBox);
            _saveKeyBtn.Margin = new Thickness(6, 0, 0, 0);
            _removeKeyBtn.Margin = new Thickness(6, 0, 0, 0);
            keyControls.Children.Add(_saveKeyBtn);
            keyControls.Children.Add(_removeKeyBtn);

            if (preset.KeyPageUrl is { } url)
            {
                var getKeyBtn = MakeSmallButton("Get a key ↗", BrandColors.SubtleButtonFill, Colors.White);
                getKeyBtn.Margin = new Thickness(6, 0, 0, 0);
                getKeyBtn.Click += (_, _) => OpenUrl(url);
                keyControls.Children.Add(getKeyBtn);
            }

            async Task SaveKeyAsync(string val)
            {
                if (val.Length == 0) return;
                if (!_apiKeys.SetKey(val, _preset.Id))
                {
                    ShowProblem("Windows could not save this key. Check the data folder permissions.");
                    return;
                }
                _keyBox.Password = "";
                RefreshState();
                _onChanged();
                if (_preset == ModelPreset.Gemini) await RefreshModelsAsync();
                else await RunTestConnectionAsync();
            }

            _saveKeyBtn.Click += async (_, _) => await SaveKeyAsync(_keyBox.Password.Trim());
            if (preset == ModelPreset.Gemini && apiKeys.UsesKeychain && !apiKeys.KeyIsFromEnvironment(preset.Id)
                && APIKeyStore.GoogleEnvironmentKey()?.Name is { } variable)
            {
                var import = MakeSmallButton($"Save {variable}", BrandColors.SubtleButtonFill, Colors.White);
                import.Margin = new Thickness(6, 0, 0, 0);
                import.Click += async (_, _) => await SaveKeyAsync(Environment.GetEnvironmentVariable(variable)?.Trim() ?? "");
                keyControls.Children.Add(import);
            }

            _removeKeyBtn.Click += (_, _) =>
            {
                if (!_apiKeys.SetKey("", _preset.Id))
                {
                    ShowProblem("Windows could not remove the saved key.");
                    return;
                }
                _keyBox.Clear();
                if (_preset == ModelPreset.Gemini)
                {
                    _settings.SetGeminiCatalog(null);
                    PopulateModelCombo();
                }
                ResetResult();
                RefreshState();
                _onChanged();
            };

            Children.Add(LabeledRow("API key", keyControls));
            Children.Add(_keyStatusText);
        }

        // Model selector + Refresh
        _modelCombo = new ComboBox { MinWidth = 175, MaxDropDownHeight = 330, FontSize = 13, IsTextSearchEnabled = true };
        _modelCombo.SelectionChanged += (_, _) =>
        {
            if (_modelCombo.SelectedItem is string chosen && !string.IsNullOrWhiteSpace(chosen))
            {
                string newId = AppSettings.MakeModelId(_preset.Id, chosen);
                if (_settings.Model != newId)
                {
                    ResetResult();
                    _settings.Model = newId;
                    _customModelBox!.Text = chosen;
                    _onChanged();
                }
            }
        };

        var modelRow = new DockPanel();
        _refreshBtn = MakeSmallButton("Refresh models", BrandColors.SubtleButtonFill, Colors.White);
        _refreshBtn.Margin = new Thickness(6, 0, 0, 0);
        _refreshBtn.Click += async (_, _) => await RefreshModelsAsync();
        DockPanel.SetDock(_refreshBtn, Dock.Right);
        modelRow.Children.Add(_refreshBtn);
        modelRow.Children.Add(_modelCombo);
        Children.Add(LabeledRow("Model", modelRow));

        // Custom model input
        _customModelBox = MakeTextBox(_settings.SelectedModelName, preset.DefaultModel);
        _useCustomModelBtn = MakeSmallButton("Use", BrandColors.SubtleButtonFill, Colors.White);
        _useCustomModelBtn.Margin = new Thickness(6, 0, 0, 0);
        _useCustomModelBtn.Click += (_, _) =>
        {
            string m = _customModelBox.Text.Trim();
            if (m.Length == 0) return;
            if (_preset == ModelPreset.Gemini && !_preset.SupportsChat(m))
            {
                ShowProblem("Choose a chat model. This model requires a specialized Google API.");
                return;
            }
            ResetResult();
            _settings.Model = AppSettings.MakeModelId(_preset.Id, m);
            PopulateModelCombo();
            _onChanged();
        };
        var customRow = new DockPanel();
        DockPanel.SetDock(_useCustomModelBtn, Dock.Right);
        customRow.Children.Add(_useCustomModelBtn);
        customRow.Children.Add(_customModelBox);
        Children.Add(LabeledRow("Custom model", customRow));

        // Image input (non-compact only)
        if (!_compact)
        {
            _imageModeCombo = new ComboBox { MinWidth = 160, FontSize = 13 };
            _imageModeCombo.Items.Add("Automatic");
            _imageModeCombo.Items.Add("On");
            _imageModeCombo.Items.Add("Off");
            _imageModeCombo.SelectedIndex = (int)_settings.ImageMode(preset);
            _imageModeCombo.SelectionChanged += (_, _) =>
            {
                var mode = _imageModeCombo.SelectedIndex switch
                {
                    1 => ProviderImageMode.Always,
                    2 => ProviderImageMode.Never,
                    _ => ProviderImageMode.Automatic
                };
                _settings.SetImageMode(mode, _preset);
                _onChanged();
            };
            Children.Add(LabeledRow("Image input", _imageModeCombo));
        }

        // Test connection
        _testBtn = MakeSmallButton("Test connection", BrandColors.AccentBrush, BrandColors.ContrastTextColor(BrandColors.Accent));
        _testResultText = new TextBlock
        {
            FontFamily = BrandColors.SansFont,
            FontSize = 12,
            Foreground = BrandColors.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        _testBtn.Click += async (_, _) => await RunTestConnectionAsync();

        var testRow = new DockPanel { Margin = new Thickness(0, 6, 0, 2) };
        _testBtn.VerticalAlignment = VerticalAlignment.Top;
        testRow.Children.Add(_testBtn);
        testRow.Children.Add(_testResultText);
        Children.Add(testRow);

        PopulateModelCombo();
        RefreshState();

        if (preset == ModelPreset.Gemini)
            Loaded += async (_, _) =>
            {
                if (_settings.ApiPreset == _preset && _apiKeys.HasKey(_preset.Id)) await RefreshModelsAsync();
            };

        Unloaded += (_, _) => { _keyBox.Clear(); ResetResult(); };
    }

    private void ResetResult()
    {
        _requestId++;
        _testResultText.Text = "";
        _testBtn.IsEnabled = true;
        _refreshBtn!.IsEnabled = true;
    }

    private void ShowProblem(string message)
    {
        ResetResult();
        _testResultText.Text = message;
        _testResultText.Foreground = BrandColors.ErrorRed;
    }

    public void RefreshState()
    {
        bool fromEnv = _apiKeys.KeyIsFromEnvironment(_preset.Id);
        bool hasKey = _apiKeys.HasKey(_preset.Id);
        bool readFailed = _apiKeys.KeychainReadFailed(_preset.Id);

        if (fromEnv)
        {
            _keyBox!.IsEnabled = false;
            _saveKeyBtn.IsEnabled = false;
            _removeKeyBtn.Visibility = Visibility.Collapsed;
            _keyStatusText.Text = $"Using {APIKeyStore.EnvironmentVariable(_preset.Id)} from environment.";
            _keyStatusText.Foreground = BrandColors.GreenOk;
        }
        else if (hasKey)
        {
            _keyBox!.IsEnabled = true;
            _saveKeyBtn.IsEnabled = true;
            _removeKeyBtn.Visibility = Visibility.Visible;
            _keyStatusText.Text = readFailed
                ? "Encrypted store read failed — re-save key."
                : "Saved encrypted on disk (DPAPI).";
            _keyStatusText.Foreground = readFailed ? BrandColors.ErrorRed : BrandColors.GreenOk;
        }
        else
        {
            _keyBox!.IsEnabled = true;
            _saveKeyBtn.IsEnabled = true;
            _removeKeyBtn.Visibility = Visibility.Collapsed;
            _keyStatusText.Text = readFailed ? "Windows could not read the saved key." : "No key saved.";
            _keyStatusText.Foreground = readFailed ? BrandColors.ErrorRed : BrandColors.TextSecondary;
        }
    }

    private void PopulateModelCombo()
    {
        string current = _settings.SelectedModelName;
        if (_preset == ModelPreset.Gemini)
        {
            var catalog = _settings.GeminiCatalog;
            var choices = new List<object> { current };
            choices.AddRange(catalog.Where(m => m != current && _preset.SupportsChat(m)));
            foreach (var id in catalog.Where(m => !_preset.SupportsChat(m)))
                choices.Add(new ComboBoxItem { Content = id + "  ·  specialized", IsEnabled = false });
            _modelCombo.ItemsSource = choices;
            _modelCombo.SelectedItem = current;
            return;
        }
        var items = new List<string>();
        if (!string.IsNullOrWhiteSpace(current)) items.Add(current);
        foreach (var m in _listedModels) if (!items.Contains(m)) items.Add(m);
        foreach (var m in _preset.Models) if (!items.Contains(m)) items.Add(m);
        if (items.Count == 0 && !string.IsNullOrWhiteSpace(_preset.DefaultModel)) items.Add(_preset.DefaultModel);

        _modelCombo.ItemsSource = items;
        if (!string.IsNullOrWhiteSpace(current) && items.Contains(current))
            _modelCombo.SelectedItem = current;
        else if (items.Count > 0)
            _modelCombo.SelectedIndex = 0;
    }

    private async Task RefreshModelsAsync()
    {
        var cfg = BuildConfig();
        if (cfg is null)
        {
            _testResultText.Text = "Save your API key first.";
            _testResultText.Foreground = BrandColors.ErrorRed;
            return;
        }

        int request = ++_requestId;
        _refreshBtn!.IsEnabled = false;
        _testBtn.IsEnabled = false;
        _testResultText.Text = "Fetching models…";
        _testResultText.Foreground = BrandColors.TextSecondary;
        try
        {
            var models = await HTTPModelSession.ListModelsAsync(cfg, _preset.ModelsUrl);
            if (request != _requestId || _settings.ApiPreset != _preset) return;
            if (_preset == ModelPreset.Gemini)
            {
                if (models.Count == 0) { ShowProblem("Google returned an empty model list. Kept your previous list."); return; }
                _settings.SetGeminiCatalog(models);
                PopulateModelCombo();
                bool listed = models.Contains(_settings.SelectedModelName);
                _testResultText.Text = $"Loaded {models.Count} models ({models.Count(_preset.SupportsChat)} chat)."
                    + (listed ? "" : " Your selected model was not listed.");
                _testResultText.Foreground = listed ? BrandColors.GreenOk : BrandColors.TextSecondary;
                return;
            }
            _listedModels.Clear();
            _listedModels.AddRange(models.Where(_preset.SupportsChat));
            PopulateModelCombo();
            _testResultText.Text = $"Loaded {_listedModels.Count} chat models.";
            _testResultText.Foreground = BrandColors.GreenOk;
        }
        catch (Exception ex)
        {
            if (request != _requestId) return;
            _testResultText.Text = ex.Message;
            _testResultText.Foreground = BrandColors.ErrorRed;
        }
        finally
        {
            if (request == _requestId) _testBtn.IsEnabled = _refreshBtn.IsEnabled = true;
        }
    }

    private async Task RunTestConnectionAsync()
    {
        var cfg = BuildConfig();
        if (cfg is null)
        {
            _testResultText.Text = "Save your API key and choose a model first.";
            _testResultText.Foreground = BrandColors.ErrorRed;
            return;
        }
        if (cfg.ValidationError() is { } err)
        {
            _testResultText.Text = err.Message;
            _testResultText.Foreground = BrandColors.ErrorRed;
            return;
        }

        int request = ++_requestId;
        _refreshBtn!.IsEnabled = false;
        _testBtn.IsEnabled = false;
        _testResultText.Text = "Testing…";
        _testResultText.Foreground = BrandColors.TextSecondary;
        try
        {
            var res = await HTTPModelSession.TestConnectionAsync(cfg);
            if (request != _requestId || _settings.ApiPreset != _preset) return;
            _testResultText.Text = res.Message;
            _testResultText.Foreground = res.Ok && res.FirstTokenMs.HasValue ? BrandColors.GreenOk : BrandColors.ErrorRed;
        }
        catch (Exception ex)
        {
            if (request != _requestId) return;
            _testResultText.Text = ex.Message;
            _testResultText.Foreground = BrandColors.ErrorRed;
        }
        finally
        {
            if (request == _requestId) _testBtn.IsEnabled = _refreshBtn.IsEnabled = true;
        }
    }

    private HTTPModelConfig? BuildConfig()
    {
        var url = _settings.ResolvedBaseUrl(_preset);
        if (url is null) return null;
        string model = _settings.SelectedModelName;
        if (string.IsNullOrWhiteSpace(model)) model = _preset.DefaultModel;
        string key = _apiKeys.Key(_preset.Id);
        if (_preset.NeedsApiKey && string.IsNullOrWhiteSpace(key)) return null;
        var cfg = _preset.MakeConfig(model: model, apiKey: key, baseUrl: url.AbsoluteUri);
        var mode = _settings.ImageMode(_preset);
        return cfg with
        {
            SendsImages = mode switch
            {
                ProviderImageMode.Always => true,
                ProviderImageMode.Never => false,
                _ => !_preset.IsTextOnly(model)
            }
        };
    }

    private static StackPanel LabeledRow(string label, UIElement control)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var tb = new TextBlock
        {
            Text = label,
            FontFamily = BrandColors.SansFont,
            FontSize = 13,
            Foreground = BrandColors.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(tb, 0);
        Grid.SetColumn(control, 1);
        row.Children.Add(tb);
        row.Children.Add(control);
        var wrap = new StackPanel();
        wrap.Children.Add(row);
        return wrap;
    }

    private static TextBox MakeTextBox(string text, string placeholder) => new()
    {
        Text = text,
        Tag = placeholder,
        FontFamily = BrandColors.SansFont,
        FontSize = 13,
        Background = BrandColors.Frozen(new SolidColorBrush(WpfColor.FromRgb(44, 44, 48))),
        Foreground = BrandColors.TextPrimary,
        CaretBrush = BrandColors.AccentBrush,
        BorderBrush = BrandColors.SectionBorder,
        BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 5, 8, 5),
        MinWidth = 175
    };

    private static Button MakeSmallButton(string label, SolidColorBrush bg, WpfColor fg) => new()
    {
        Content = label,
        FontFamily = BrandColors.SansFont,
        FontSize = 12,
        FontWeight = FontWeights.Medium,
        Foreground = BrandColors.Frozen(new SolidColorBrush(fg)),
        Background = bg,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(10, 5, 10, 5),
        Cursor = System.Windows.Input.Cursors.Hand
    };

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
