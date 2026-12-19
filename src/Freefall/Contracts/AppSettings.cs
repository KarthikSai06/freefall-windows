using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using FreefallCore;

namespace Freefall.Contracts;

public enum MouseSpeed
{
    Instant,
    Fast,
    Balanced,
    Deliberate
}

public static class MouseSpeedExtensions
{
    public static string Title(this MouseSpeed speed) => speed switch
    {
        MouseSpeed.Instant => "Instant",
        MouseSpeed.Fast => "Fast",
        MouseSpeed.Balanced => "Balanced",
        MouseSpeed.Deliberate => "Deliberate",
        _ => "Fast"
    };

    public static double GlideDurationSeconds(this MouseSpeed speed) => speed switch
    {
        MouseSpeed.Instant => 0,
        MouseSpeed.Fast => 0.07,
        MouseSpeed.Balanced => 0.18,
        MouseSpeed.Deliberate => 0.45,
        _ => 0.07
    };
}

public enum HotKeyPreset
{
    ControlAltSpace,
    ControlSpace,
    AltSpace,
    ControlShiftSpace
}

public static class HotKeyPresetExtensions
{
    public static string DisplayName(this HotKeyPreset preset) => preset switch
    {
        HotKeyPreset.ControlAltSpace => "Ctrl+Alt+Space",
        HotKeyPreset.ControlSpace => "Ctrl+Space",
        HotKeyPreset.AltSpace => "Alt+Space",
        HotKeyPreset.ControlShiftSpace => "Ctrl+Shift+Space",
        _ => "Ctrl+Alt+Space"
    };

    public static (uint Modifiers, uint VirtualKey) Win32KeySpec(this HotKeyPreset preset)
    {
        const uint modAlt = 0x0001;
        const uint modControl = 0x0002;
        const uint modShift = 0x0004;
        const uint vkSpace = 0x20;
        return preset switch
        {
            HotKeyPreset.ControlAltSpace => (modControl | modAlt, vkSpace),
            HotKeyPreset.ControlSpace => (modControl, vkSpace),
            HotKeyPreset.AltSpace => (modAlt, vkSpace),
            HotKeyPreset.ControlShiftSpace => (modControl | modShift, vkSpace),
            _ => (modControl | modAlt, vkSpace)
        };
    }
}

public enum ProviderImageMode
{
    Automatic,
    Always,
    Never
}

public static class ProviderImageModeExtensions
{
    public static string Title(this ProviderImageMode mode) => mode switch
    {
        ProviderImageMode.Automatic => "Automatic",
        ProviderImageMode.Always => "On",
        ProviderImageMode.Never => "Off",
        _ => "Automatic"
    };
}

public sealed record ModelChoice(string Id, string Title)
{
    public static readonly IReadOnlyList<ModelChoice> Codex = new[]
    {
        new ModelChoice("codex", "ChatGPT account default"),
        new ModelChoice("codex/gpt-6.3-astra", "GPT-6.3 Astra"),
        new ModelChoice("codex/gpt-6.2-astra", "GPT-6.2 Astra"),
        new ModelChoice("codex/gpt-6.2-sol", "GPT-6.2 Sol"),
        new ModelChoice("codex/gpt-6.1-terra", "GPT-6.1 Terra"),
    };

    public static string DisplayName(string modelId)
    {
        if (AntigravityCLI.ParseModelId(modelId) is { } agy)
            return agy.Length == 0 ? "Default (Antigravity)" : $"{agy} (Antigravity)";
        if (CodexCLI.ParseModelId(modelId) is { } codex)
            return string.IsNullOrEmpty(codex.Submodel) ? "Default (Codex)" : $"{codex.Submodel} (Codex)";
        var parsed = AppSettings.ParseModelId(modelId);
        if (parsed is not null)
        {
            var preset = ModelPreset.Preset(parsed.Value.PresetId);
            string title = preset?.Title ?? parsed.Value.PresetId;
            return $"{parsed.Value.Model} ({title})";
        }
        return modelId;
    }

    public static string ShortName(string modelId)
    {
        if (AntigravityCLI.ParseModelId(modelId) is { } agy)
            return agy.Length == 0 ? "Antigravity" : $"{agy} (Antigravity)";
        if (CodexCLI.ParseModelId(modelId) is { } codex)
            return string.IsNullOrEmpty(codex.Submodel) ? "Codex" : $"{codex.Submodel} (codex)";
        var parsed = AppSettings.ParseModelId(modelId);
        if (parsed is not null)
        {
            string m = parsed.Value.Model;
            int slash = m.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < m.Length) return m[(slash + 1)..];
            return string.IsNullOrEmpty(m) ? (ModelPreset.Preset(parsed.Value.PresetId)?.Title ?? modelId) : m;
        }
        return modelId;
    }
}

public sealed record ModelMenuSection(string Title, IReadOnlyList<ModelChoice> Choices);

public sealed class AppSettings : INotifyPropertyChanged
{
    public const string AntigravityProviderId = "agy";
    public const string CodexProviderId = "codex";
    public static readonly IReadOnlyList<int> ScreenshotWidthOptions = new[] { 1024, 1280, 1568 };

    private static AppSettings? _shared;
    public static AppSettings Shared => _shared ??= new AppSettings();

    private readonly string? _settingsPath;
    private bool _suppressSave;

    private string _model = CodexProviderId;
    private Dictionary<string, string> _providerBaseUrls = new();
    private Dictionary<string, string> _providerImageModes = new();
    private Dictionary<string, string> _providerModels = new();
    private string _effort = "low";
    private MouseSpeed _mouseSpeed = MouseSpeed.Fast;
    private ScreenshotPolicy _screenshotPolicy = ScreenshotPolicy.Auto;
    private int _screenshotWidth = 1280;
    private int _maxStepsPerTask = 40;
    private string _customInstructions = "";
    private string _antigravityPath = "";
    private string _codexPath = "";
    private string _voiceLocale = "";
    private double _voiceCommitPause = 0.7;
    private bool _speakReplies = false;
    private HotKeyPreset _hotKey = HotKeyPreset.ControlAltSpace;
    private bool _keepAnnotations = true;
    private bool _pauseOnUserInput = true;
    private bool _hasCompletedOnboarding = false;
    private WindowBoundsData? _settingsWindowBounds;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppSettings(string? settingsPath = null, bool inMemory = false)
    {
        _settingsPath = inMemory ? null : (settingsPath ?? Path.Combine(FreefallPaths.DataDirectory, "settings.json"));
        if (_settingsPath is not null && File.Exists(_settingsPath))
        {
            LoadFromFile(_settingsPath);
        }
    }

    public string Model
    {
        get => _model;
        set
        {
            if (!IsSupportedModel(value))
                throw new ArgumentException("Choose Codex, Antigravity, OpenAI, Gemini, OpenRouter or Groq.", nameof(value));
            if (_model == value) return;
            _model = value;
            RememberModel(value);
            SaveAndNotify();
        }
    }

    public IReadOnlyDictionary<string, string> ProviderBaseUrls => _providerBaseUrls;
    public IReadOnlyDictionary<string, string> ProviderImageModes => _providerImageModes;
    public IReadOnlyDictionary<string, string> ProviderModels => _providerModels;

    public string Effort
    {
        get => _effort;
        set { if (_effort != value) { _effort = value; SaveAndNotify(); } }
    }

    public MouseSpeed MouseSpeed
    {
        get => _mouseSpeed;
        set { if (_mouseSpeed != value) { _mouseSpeed = value; SaveAndNotify(); } }
    }

    public ScreenshotPolicy ScreenshotPolicy
    {
        get => _screenshotPolicy;
        set { if (_screenshotPolicy != value) { _screenshotPolicy = value; SaveAndNotify(); } }
    }

    public int ScreenshotWidth
    {
        get => _screenshotWidth;
        set { if (_screenshotWidth != value) { _screenshotWidth = value; SaveAndNotify(); } }
    }

    public int MaxStepsPerTask
    {
        get => _maxStepsPerTask;
        set { if (_maxStepsPerTask != value) { _maxStepsPerTask = value; SaveAndNotify(); } }
    }

    public string CustomInstructions
    {
        get => _customInstructions;
        set { if (_customInstructions != value) { _customInstructions = value; SaveAndNotify(); } }
    }

    public string AntigravityPath
    {
        get => _antigravityPath;
        set { if (_antigravityPath != value) { _antigravityPath = value; SaveAndNotify(); } }
    }

    public string SelectedCliPath
    {
        get => IsAntigravitySelected ? AntigravityPath : CodexPath;
        set { if (IsAntigravitySelected) AntigravityPath = value; else if (IsCodexSelected) CodexPath = value; }
    }

    public string CodexPath
    {
        get => _codexPath;
        set { if (_codexPath != value) { _codexPath = value; SaveAndNotify(); } }
    }

    public string VoiceLocale
    {
        get => _voiceLocale;
        set { if (_voiceLocale != value) { _voiceLocale = value; SaveAndNotify(); } }
    }

    public double VoiceCommitPause
    {
        get => _voiceCommitPause;
        set { if (Math.Abs(_voiceCommitPause - value) > 1e-9) { _voiceCommitPause = value; SaveAndNotify(); } }
    }

    public bool SpeakReplies
    {
        get => _speakReplies;
        set { if (_speakReplies != value) { _speakReplies = value; SaveAndNotify(); } }
    }

    public HotKeyPreset HotKey
    {
        get => _hotKey;
        set { if (_hotKey != value) { _hotKey = value; SaveAndNotify(); } }
    }

    public bool KeepAnnotations
    {
        get => _keepAnnotations;
        set { if (_keepAnnotations != value) { _keepAnnotations = value; SaveAndNotify(); } }
    }

    public bool PauseOnUserInput
    {
        get => _pauseOnUserInput;
        set { if (_pauseOnUserInput != value) { _pauseOnUserInput = value; SaveAndNotify(); } }
    }

    public bool HasCompletedOnboarding
    {
        get => _hasCompletedOnboarding;
        set { if (_hasCompletedOnboarding != value) { _hasCompletedOnboarding = value; SaveAndNotify(); } }
    }

    public WindowBoundsData? SettingsWindowBounds
    {
        get => _settingsWindowBounds;
        set { _settingsWindowBounds = value; SaveOnly(); }
    }

    public ModelPreset? ApiPreset
    {
        get
        {
            var parsed = ParseModelId(Model);
            return parsed is not null ? ModelPreset.Preset(parsed.Value.PresetId) : null;
        }
    }

    public bool IsCodexSelected => CodexCLI.IsCodexModel(Model);

    public bool IsAntigravitySelected => AntigravityCLI.IsAntigravityModel(Model);
    public bool IsCliSelected => IsAntigravitySelected || IsCodexSelected;
    public string SelectedCliTitle => IsAntigravitySelected ? "Antigravity CLI" : "Codex CLI";

    public static bool IsSupportedModel(string? id) =>
        AntigravityCLI.IsAntigravityModel(id) || CodexCLI.IsCodexModel(id) ||
        (id is not null && ParseModelId(id) is { } parsed && !string.IsNullOrWhiteSpace(parsed.Model) &&
         (parsed.PresetId != "gemini" || GeminiModels.SupportsChat(parsed.Model)));

    public string SelectedProviderId => ApiPreset?.Id ?? (IsAntigravitySelected ? AntigravityProviderId : CodexProviderId);

    public string SelectedModelName
    {
        get
        {
            if (AntigravityCLI.ParseModelId(Model) is { } agy) return agy;
            if (CodexCLI.ParseModelId(Model) is { } codex)
                return codex.Submodel;
            var parsed = ParseModelId(Model);
            return parsed is not null ? parsed.Value.Model : Model;
        }
    }

    public string BaseUrl(ModelPreset preset)
    {
        if (!preset.AllowsCustomBaseUrl) return preset.BaseUrl;
        if (_providerBaseUrls.TryGetValue(preset.Id, out var saved) && !string.IsNullOrWhiteSpace(saved))
            return saved;
        return preset.IsLocal ? preset.BaseUrl : "";
    }

    public Uri? ResolvedBaseUrl(ModelPreset preset)
    {
        string raw = BaseUrl(preset);
        return ParseBaseUrl(raw);
    }

    public void SetBaseUrl(string raw, ModelPreset preset)
    {
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
            _providerBaseUrls.Remove(preset.Id);
        else
            _providerBaseUrls[preset.Id] = trimmed;
        SaveAndNotify(nameof(ProviderBaseUrls));
    }

    public ProviderImageMode ImageMode(ModelPreset preset)
    {
        if (_providerImageModes.TryGetValue(preset.Id, out var raw) &&
            Enum.TryParse<ProviderImageMode>(raw, ignoreCase: true, out var mode))
            return mode;
        return ProviderImageMode.Automatic;
    }

    public void SetImageMode(ProviderImageMode mode, ModelPreset preset)
    {
        if (mode == ProviderImageMode.Automatic)
            _providerImageModes.Remove(preset.Id);
        else
            _providerImageModes[preset.Id] = mode.ToString();
        SaveAndNotify(nameof(ProviderImageModes));
    }

    public string SavedModel(string providerId) =>
        _providerModels.TryGetValue(providerId, out var m) ? m : "";

    public static (string PresetId, string Model)? ParseModelId(string modelId)
    {
        int slash = modelId.IndexOf('/');
        if (slash <= 0) return null;
        string prefix = modelId[..slash];
        if (ModelPreset.Preset(prefix) is null) return null;
        string name = modelId[(slash + 1)..];
        return (prefix, prefix == "gemini" ? GeminiModels.Normalize(name) : name);
    }

    public static string MakeModelId(string presetId, string model) =>
        $"{presetId}/{(presetId == "gemini" ? GeminiModels.Normalize(model) : model)}";

    private IReadOnlyList<string>? _geminiCatalog;
    public IReadOnlyList<string> GeminiCatalog => _geminiCatalog ?? ModelPreset.Gemini.Models;

    internal void SetGeminiCatalog(IReadOnlyList<string>? models)
    {
        _geminiCatalog = models is { Count: > 0 } ? models.ToArray() : null;
        SaveOnly();
    }

    public void SelectProvider(string providerId)
    {
        if (providerId == AntigravityProviderId)
        {
            string saved = SavedModel(providerId);
            Model = AntigravityCLI.IsAntigravityModel(saved) ? saved : AntigravityProviderId;
            return;
        }
        if (providerId == CodexProviderId)
        {
            string savedCodex = SavedModel(CodexProviderId);
            Model = CodexCLI.IsCodexModel(savedCodex) ? savedCodex : CodexProviderId;
            return;
        }
        var preset = ModelPreset.Preset(providerId);
        if (preset is null) return;
        string savedModel = SavedModel(preset.Id);
        string chosen = !string.IsNullOrEmpty(savedModel) ? savedModel : preset.DefaultModel;
        if (preset == ModelPreset.Gemini && !preset.SupportsChat(chosen)) chosen = preset.DefaultModel;
        Model = MakeModelId(preset.Id, chosen);
    }

    public bool IsAiReady(Func<string, bool> hasApiKey, ClaudeStatus cliStatus) =>
        IsCliSelected ? cliStatus.CanLaunch :
        ApiPreset is { } preset && !string.IsNullOrWhiteSpace(SelectedModelName) && hasApiKey(preset.Id);

    public IReadOnlyList<ModelMenuSection> ModelMenuSections()
    {
        var codexChoices = new List<ModelChoice>(ModelChoice.Codex);
        string savedCodex = SavedModel(CodexProviderId);
        if (!string.IsNullOrEmpty(savedCodex) &&
            CodexCLI.IsCodexModel(savedCodex) &&
            !codexChoices.Any(c => c.Id == savedCodex))
        {
            codexChoices.Add(new ModelChoice(savedCodex, ModelChoice.DisplayName(savedCodex)));
        }
        if (IsCodexSelected && !codexChoices.Any(c => c.Id == Model))
        {
            codexChoices.Add(new ModelChoice(Model, ModelChoice.DisplayName(Model)));
        }

        var agyChoices = new List<ModelChoice> { new(AntigravityProviderId, "Antigravity account default") };
        string savedAgy = SavedModel(AntigravityProviderId);
        if (AntigravityCLI.IsAntigravityModel(savedAgy) && savedAgy != AntigravityProviderId)
            agyChoices.Add(new ModelChoice(savedAgy, ModelChoice.DisplayName(savedAgy)));

        var sections = new List<ModelMenuSection>
        {
            new("Codex CLI", codexChoices),
            new("Antigravity CLI", agyChoices),
        };

        var currentPreset = ApiPreset;
        foreach (var preset in ModelPreset.All)
        {
            bool isCurrent = currentPreset?.Id == preset.Id;
            var names = new List<string>();
            if (isCurrent && !string.IsNullOrWhiteSpace(SelectedModelName))
                names.Add(SelectedModelName);
            string saved = SavedModel(preset.Id);
            if (!string.IsNullOrWhiteSpace(saved) && !names.Contains(saved))
                names.Add(saved);
            var suggestions = preset == ModelPreset.Gemini ? GeminiCatalog.Where(preset.SupportsChat) : preset.Models;
            foreach (var suggested in suggestions)
            {
                if (!names.Contains(suggested))
                    names.Add(suggested);
            }
            if (names.Count == 0 && !string.IsNullOrWhiteSpace(preset.DefaultModel))
                names.Add(preset.DefaultModel);
            if (names.Count == 0) continue;

            var choices = names.Select(n => new ModelChoice(MakeModelId(preset.Id, n), n)).ToList();
            sections.Add(new ModelMenuSection(preset.Title, choices));
        }
        return sections;
    }

    public static Uri? ParseBaseUrl(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            bool isLocal = trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                           trimmed.StartsWith("127.", StringComparison.Ordinal) ||
                           trimmed.StartsWith("192.168.", StringComparison.Ordinal) ||
                           trimmed.StartsWith("10.", StringComparison.Ordinal) ||
                           trimmed.StartsWith("[::1]", StringComparison.Ordinal);
            trimmed = (isLocal ? "http://" : "https://") + trimmed;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;
        if (string.IsNullOrEmpty(uri.Host)) return null;
        return uri;
    }

    public AgentSettings ToAgentSettings() => ToAgentSettings(Model);

    public AgentSettings ToAgentSettings(string modelId)
    {
        var policy = ScreenshotPolicy;
        if (ParseModelId(modelId) is { } parsed && ModelPreset.Preset(parsed.PresetId) is { } preset)
        {
            var mode = ImageMode(preset);
            if (mode == ProviderImageMode.Never ||
                (mode == ProviderImageMode.Automatic && preset.IsTextOnly(parsed.Model)))
                policy = ScreenshotPolicy.Never;
        }
        return new AgentSettings
        {
            Model = modelId,
            Effort = Effort,
            MaxStepsPerTask = MaxStepsPerTask,
            ScreenshotPolicy = policy,
            CustomInstructions = CustomInstructions,
            AntigravityPath = AntigravityPath,
            CodexPath = CodexPath
        };
    }

    private void RememberModel(string modelId)
    {
        if (AntigravityCLI.IsAntigravityModel(modelId))
        {
            _providerModels[AntigravityProviderId] = modelId;
            return;
        }
        if (CodexCLI.IsCodexModel(modelId))
        {
            _providerModels[CodexProviderId] = modelId;
            return;
        }
        var parsed = ParseModelId(modelId);
        if (parsed is not null)
        {
            if (!string.IsNullOrEmpty(parsed.Value.Model))
                _providerModels[parsed.Value.PresetId] = parsed.Value.Model;
        }
    }

    private void SaveAndNotify([CallerMemberName] string? propertyName = null)
    {
        SaveOnly();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void SaveOnly()
    {
        if (_suppressSave || _settingsPath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var dto = new SettingsDto
            {
                Model = _model,
                ProviderBaseUrls = _providerBaseUrls,
                ProviderImageModes = _providerImageModes,
                ProviderModels = _providerModels,
                GeminiCatalog = _geminiCatalog,
                Effort = _effort,
                MouseSpeed = _mouseSpeed.ToString(),
                ScreenshotPolicy = _screenshotPolicy.ToString(),
                ScreenshotWidth = _screenshotWidth,
                MaxStepsPerTask = _maxStepsPerTask,
                CustomInstructions = _customInstructions,
                AntigravityPath = _antigravityPath,
                CodexPath = _codexPath,
                VoiceLocale = _voiceLocale,
                VoiceCommitPause = _voiceCommitPause,
                SpeakReplies = _speakReplies,
                HotKey = _hotKey.ToString(),
                KeepAnnotations = _keepAnnotations,
                PauseOnUserInput = _pauseOnUserInput,
                HasCompletedOnboarding = _hasCompletedOnboarding,
                SettingsWindowBounds = _settingsWindowBounds
            };
            string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            string temp = _settingsPath + $".{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _settingsPath, overwrite: true);
        }
        catch
        {
            // Ignore write failures
        }
    }

    private void LoadFromFile(string path)
    {
        try
        {
            _suppressSave = true;
            string json = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize<SettingsDto>(json);
            if (dto is null) return;

            bool supported = IsSupportedModel(dto.Model);
            _model = supported ? dto.Model! : CodexProviderId;
            if (dto.ProviderImageModes is not null)
                _providerImageModes = dto.ProviderImageModes.Where(p => ModelPreset.Preset(p.Key) is not null)
                    .ToDictionary();
            if (dto.GeminiCatalog is { Count: > 0 })
                _geminiCatalog = dto.GeminiCatalog.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray();
            if (dto.ProviderModels is not null)
                _providerModels = dto.ProviderModels.Where(p => p.Key == CodexProviderId
                    ? CodexCLI.IsCodexModel(p.Value)
                    : p.Key == AntigravityProviderId ? AntigravityCLI.IsAntigravityModel(p.Value)
                    : p.Key == "gemini" ? !string.IsNullOrWhiteSpace(p.Value) && GeminiModels.SupportsChat(p.Value)
                    : ModelPreset.Preset(p.Key) is not null && !string.IsNullOrWhiteSpace(p.Value)).ToDictionary();
            RememberModel(_model);
            if (supported && !string.IsNullOrWhiteSpace(dto.Effort)) _effort = dto.Effort;
            if (Enum.TryParse<MouseSpeed>(dto.MouseSpeed, true, out var ms)) _mouseSpeed = ms;
            if (Enum.TryParse<ScreenshotPolicy>(dto.ScreenshotPolicy, true, out var sp)) _screenshotPolicy = sp;
            _screenshotWidth = ScreenshotWidthOptions.Contains(dto.ScreenshotWidth) ? dto.ScreenshotWidth : 1280;
            _maxStepsPerTask = dto.MaxStepsPerTask > 0 ? dto.MaxStepsPerTask : 40;
            if (dto.CustomInstructions is not null) _customInstructions = dto.CustomInstructions;
            if (dto.AntigravityPath is not null) _antigravityPath = dto.AntigravityPath;
            if (dto.CodexPath is not null) _codexPath = dto.CodexPath;
            if (dto.VoiceLocale is not null) _voiceLocale = dto.VoiceLocale;
            _voiceCommitPause = dto.VoiceCommitPause > 0 ? dto.VoiceCommitPause : 0.7;
            _speakReplies = dto.SpeakReplies;
            if (Enum.TryParse<HotKeyPreset>(dto.HotKey, true, out var hk)) _hotKey = hk;
            _keepAnnotations = dto.KeepAnnotations;
            _pauseOnUserInput = dto.PauseOnUserInput;
            _hasCompletedOnboarding = supported && dto.HasCompletedOnboarding;
            _settingsWindowBounds = dto.SettingsWindowBounds;
        }
        catch
        {
            // Fall back to defaults on corrupt file
        }
        finally
        {
            _suppressSave = false;
        }
    }

    private sealed class SettingsDto
    {
        public string? Model { get; set; }
        public Dictionary<string, string>? ProviderBaseUrls { get; set; }
        public Dictionary<string, string>? ProviderImageModes { get; set; }
        public Dictionary<string, string>? ProviderModels { get; set; }
        public IReadOnlyList<string>? GeminiCatalog { get; set; }
        public string? Effort { get; set; }
        public string? MouseSpeed { get; set; }
        public string? ScreenshotPolicy { get; set; }
        public int ScreenshotWidth { get; set; } = 1280;
        public int MaxStepsPerTask { get; set; } = 40;
        public string? CustomInstructions { get; set; }
        public string? AntigravityPath { get; set; }
        public string? CodexPath { get; set; }
        public string? VoiceLocale { get; set; }
        public double VoiceCommitPause { get; set; } = 0.7;
        public bool SpeakReplies { get; set; }
        public string? HotKey { get; set; }
        public bool KeepAnnotations { get; set; } = true;
        public bool PauseOnUserInput { get; set; } = true;
        public bool HasCompletedOnboarding { get; set; }
        public WindowBoundsData? SettingsWindowBounds { get; set; }
    }
}

public sealed record WindowBoundsData(double Left, double Top, double Width, double Height);
