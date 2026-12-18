using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Freefall.Actuation;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using Freefall.UI;
using FreefallCore;
using Microsoft.Win32;

namespace Freefall.App;

/// <summary>
/// Wires all Windows subsystems (Permissions, Perception, Overlay, Input, Launcher, Executor, Panel,
/// Voice, TTS, ActivityMonitor, HotKey, TrayIcon, Settings, Onboarding, and AgentController).
/// </summary>
public sealed class AppDelegate : IPanelDelegate, IDisposable
{
    private sealed class AgentUiFanout : IAgentUI
    {
        private readonly IPanelPresenting _panel;
        private readonly ReplySpeaker _speaker;
        private readonly SpeechListener _speech;
        public Action? OnTaskStarted { get; set; }

        public AgentUiFanout(IPanelPresenting panel, ReplySpeaker speaker, SpeechListener speech)
        {
            _panel = panel;
            _speaker = speaker;
            _speech = speech;
        }

        public void AgentPhaseChanged(AgentPhase phase) => _panel.AgentPhaseChanged(phase);
        public void AgentActivity(string? text) => _panel.AgentActivity(text);
        public void AgentError(string text) => _panel.AgentError(text);
        public Task<bool> AgentConfirmAsync(string question) => _panel.AgentConfirmAsync(question);
        public void AgentMetrics(TurnMetrics metrics) => _panel.AgentMetrics(metrics);

        public void AgentSaid(string text)
        {
            _panel.AgentSaid(text);
            if (!_speech.IsListening) _speaker.Speak(text);
        }

        public void AgentTaskStarted(string instruction)
        {
            _speaker.Stop();
            OnTaskStarted?.Invoke();
            _panel.AgentTaskStarted(instruction);
        }
    }

    private readonly AppSettings _settings;
    private readonly APIKeyStore _apiKeys;
    private readonly PermissionsManager _permissions;
    private readonly PerceptionEngine _perception;
    private readonly OverlayController _overlay;
    private readonly InputController _input;
    private readonly AppLauncher _launcher;
    private readonly ActionExecutor _executor;
    private readonly CommandPanelController _panel;
    private readonly ReplySpeaker _speaker;
    private readonly SpeechListener _speech;
    private readonly AgentUiFanout _uiFanout;
    private readonly ModelSessionRouter _session;
    private readonly AgentController _agent;
    private readonly UserActivityMonitor _activity;
    private readonly TrayIconController _tray;
    private readonly SettingsWindowController _settingsWindow;

    private OnboardingWindowController? _onboarding;
    private GlobalHotKey? _hotKey;
    private int _statusRequest;
    private ClaudeStatus _cliStatus = new();
    private string? _detectedCodexPath;
    private Task? _codexLookupTask;
    private CancellationTokenSource? _settingsDebounceCts;
    private CancellationTokenSource? _annotationFadeCts;
    private DateTimeOffset _lastSetupRefresh = DateTimeOffset.MinValue;
    private (string PresetId, string Model, Uri BaseUrl, HTTPModelConfig Config)? _launchedApi;
    private bool _disposed;

    public AppDelegate(AppSettings settings, APIKeyStore apiKeys)
    {
        _settings = settings;
        _apiKeys = apiKeys;

        _permissions = new PermissionsManager();
        _perception = new PerceptionEngine(_settings);
        _overlay = new OverlayController();
        _input = new InputController();
        _launcher = new AppLauncher();
        _executor = new ActionExecutor(_perception, _overlay, _settings, _input, _launcher);

        _panel = new CommandPanelController(_settings, _apiKeys, _overlay) { Delegate = this };
        _speaker = new ReplySpeaker(_settings);
        _speech = new SpeechListener(_settings);
        _uiFanout = new AgentUiFanout(_panel, _speaker, _speech);

        _session = new ModelSessionRouter(
            selectBackend: () => _settings.IsAntigravitySelected ? SessionBackend.Antigravity :
                _settings.IsCodexSelected ? SessionBackend.Codex : SessionBackend.Http,
            makeAntigravity: () => new AntigravitySession(() =>
                AntigravityCLI.Locate(_settings.AntigravityPath) is { } exe
                    ? AntigravityCLI.MakeLaunchConfig(_settings.Model, _settings.CustomInstructions, exe) : null),
            makeCodex: () => new CodexSession(() => MakeCodexLaunchConfig()),
            makeHttp: () => new HTTPModelSession(() => MakeHttpSessionConfig()));

        _agent = new AgentController(_session, _perception, _executor, _uiFanout, () => _settings.ToAgentSettings())
        {
            OnPhaseChange = OnAgentPhaseChanged
        };
        _uiFanout.OnTaskStarted = () =>
        {
            _annotationFadeCts?.Cancel();
            _overlay.ClearAnnotations();
        };

        _activity = new UserActivityMonitor();
        WireSpeech();
        WireActivityMonitor();

        _tray = new TrayIconController(_settings.HotKey.DisplayName())
        {
            OnOpen = ShowPanel,
            OnNewConversation = NewConversation,
            OnSettings = ShowSettings,
            OnOnboarding = ShowOnboarding,
            OnQuit = () => Application.Current?.Shutdown()
        };

        _settingsWindow = new SettingsWindowController(
            _settings,
            _apiKeys,
            _permissions,
            () => _cliStatus,
            () => _ = RefreshSetupAsync());

        _settings.PropertyChanged += OnSettingsChanged;
        _apiKeys.RevisionChanged += OnKeysChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _perception.Start();
        RegisterHotKey();
        _codexLookupTask = LocateCodexInBackgroundAsync();
        _ = RefreshSetupAsync();
        _agent.Prewarm();

        bool needsOnboarding = !_settings.HasCompletedOnboarding ||
                               _permissions.State(PermissionKind.ScreenRecording) != PermissionState.Granted ||
                               _permissions.State(PermissionKind.Accessibility) != PermissionState.Granted;
        if (needsOnboarding) ShowOnboarding();
        else ShowPanel();
    }

    public void ShowPanel()
    {
        _panel.FocusInput();
        _agent.Prewarm();
        _session.WarmUp();
        RefreshSetupHintIfStale();
    }

    public void TogglePanel() => _panel.Toggle();

    public void ShowSettings() => _settingsWindow.Show();

    public void ShowOnboarding()
    {
        _onboarding ??= new OnboardingWindowController(
            _settings,
            _apiKeys,
            _permissions,
            () => _cliStatus,
            () => _ = RefreshSetupAsync())
        {
            OnFinish = () =>
            {
                _onboarding?.Dispose();
                _onboarding = null;
                _perception.Stop();
                _perception.Start();
                _ = RefreshSetupAsync();
                ShowPanel();
            }
        };
        _onboarding.Show();
    }

    public void NewConversation()
    {
        _agent.NewConversation();
        _overlay.ClearAnnotations();
        _overlay.HideAgentCursor();
        _panel.Model.ClearConversation();
    }

    // IPanelDelegate
    public void PanelSubmitted(string text) => _ = SubmitToAgentAsync(text, InputSource.Typed);
    public void PanelRequestedStop() => _agent.Stop();
    public void PanelToggledVoice() => _ = ToggleVoiceAsync();
    public void PanelRequestedNewConversation() => NewConversation();
    public void PanelRequestedSettings() => ShowSettings();
    public void PanelSelectedModel(string modelId)
    {
        _settings.Model = modelId;
        _settingsWindow.SyncSelection();
        _onboarding?.RefreshStatus();
        if (_settings.ApiPreset is { } preset && !_apiKeys.HasKey(preset.Id))
            ShowSettings();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _settings.PropertyChanged -= OnSettingsChanged;
        _apiKeys.RevisionChanged -= OnKeysChanged;
        _agent.OnPhaseChange = null;
        _agent.Stop();
        _settingsDebounceCts?.Cancel();
        _annotationFadeCts?.Cancel();
        _hotKey?.Dispose();
        _speech.Dispose();
        _speaker.Dispose();
        _activity.Dispose();
        _perception.Dispose();
        _session.Shutdown();
        _tray.Dispose();
        _panel.Dispose();
        _settingsWindow.Dispose();
        _onboarding?.Dispose();
        _overlay.Dispose();
    }

    private async Task SubmitToAgentAsync(string text, InputSource source)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return;
        if (_settings.IsCodexSelected && _codexLookupTask is { IsCompleted: false } codexLookup)
        {
            await codexLookup;
        }
        if (_disposed) return;
        if (!_agent.Phase.IsBusy && _settings.ApiPreset is { } preset && !_apiKeys.HasKey(preset.Id))
        {
            _panel.AgentError($"Save your {preset.Title} key, then submit your request again.");
            _panel.RestoreDraft(trimmed);
            ShowSettings();
            return;
        }
        _agent.Submit(trimmed, source);
    }

    private async Task ToggleVoiceAsync()
    {
        if (_speech.IsListening)
        {
            _speech.StopAndCommit();
            _panel.SetListening(false);
            return;
        }
        _speaker.Stop();
        try
        {
            await _speech.StartAsync();
            _panel.SetListening(true);
            _agent.Prewarm();
        }
        catch (Exception ex)
        {
            _panel.SetListening(false);
            _panel.AgentError(ex.Message);
        }
    }

    private void WireSpeech()
    {
        _speech.OnPartial = txt => _panel.SetLiveTranscript(string.IsNullOrWhiteSpace(txt) ? null : txt);
        _speech.OnUtterance = txt =>
        {
            _panel.SetLiveTranscript(null);
            _ = SubmitToAgentAsync(txt, InputSource.Voice);
        };
        _speech.OnLevel = lvl => _panel.SetVoiceLevel(lvl);
        _speech.OnError = err =>
        {
            _panel.SetListening(false);
            _panel.AgentError(err);
        };
    }

    private void WireActivityMonitor()
    {
        _activity.OnDoubleEscape = () =>
        {
            if (_agent.Phase.IsBusy) _agent.Stop();
        };
        _activity.OnUserTakeover = () =>
        {
            if (_settings.PauseOnUserInput) _agent.UserTookOver();
        };
        _activity.OnUserIdle = () =>
        {
            if (_agent.Phase is AgentPhase.Paused) _agent.UserResumed();
        };
        _activity.Start();
    }

    private void OnAgentPhaseChanged(AgentPhase phase)
    {
        _activity.AgentActive = phase.IsBusy;
        _overlay.SetWorking(phase.IsBusy && phase is not AgentPhase.Paused);

        if (phase is AgentPhase.Idle)
        {
            _overlay.HideAgentCursor();
            ScheduleAnnotationFadeIfNeeded();
            RefreshSetupHintIfStale();
        }
        else if (phase is AgentPhase.Error)
        {
            _overlay.HideAgentCursor();
            _ = RefreshSetupAsync();
        }
        else
        {
            _annotationFadeCts?.Cancel();
        }
    }

    private async void ScheduleAnnotationFadeIfNeeded()
    {
        if (_settings.KeepAnnotations) return;
        _annotationFadeCts?.Cancel();
        _annotationFadeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _annotationFadeCts = cts;
        try
        {
            await Task.Delay(8000, cts.Token);
            if (!cts.IsCancellationRequested && !_agent.Phase.IsBusy && !_settings.KeepAnnotations)
                _overlay.ClearAnnotations();
        }
        catch (OperationCanceledException) { }
    }

    private void RegisterHotKey()
    {
        _hotKey?.Dispose();
        _hotKey = GlobalHotKey.Register(_settings.HotKey, TogglePanel);
        if (_hotKey is null)
        {
            _panel.AgentError($"The shortcut {_settings.HotKey.DisplayName()} is used by another app. Pick another one in Settings.");
        }
    }

    private async Task LocateCodexInBackgroundAsync()
    {
        string? path = await CodexCLI.ResolveAsync(_settings.CodexPath);
        if (_disposed) return;
        _detectedCodexPath = path;
        if (_settings.IsCodexSelected && path is not null && !_agent.Phase.IsBusy && !_session.IsRunning)
        {
            _agent.Prewarm();
        }
    }

    private async Task RefreshSetupAsync()
    {
        _lastSetupRefresh = DateTimeOffset.UtcNow;
        int request = ++_statusRequest;
        var status = _settings.IsAntigravitySelected
            ? await AntigravityCLI.StatusAsync(_settings.AntigravityPath)
            : _settings.IsCodexSelected ? await CodexCLI.StatusAsync(_settings.CodexPath) : new ClaudeStatus();
        if (_disposed || request != _statusRequest) return;
        _cliStatus = status;
        _panel.SetSetupHint(ProviderSetup.SetupHint(_settings, _apiKeys, _cliStatus));
        _settingsWindow.RefreshCliStatus();
        _onboarding?.RefreshStatus();
    }

    private void RefreshSetupHintIfStale()
    {
        if (DateTimeOffset.UtcNow - _lastSetupRefresh > TimeSpan.FromSeconds(5))
            _ = RefreshSetupAsync();
        else
            _panel.SetSetupHint(ProviderSetup.SetupHint(_settings, _apiKeys, _cliStatus));
    }

    private void OnKeysChanged()
    {
        _panel.SetSetupHint(ProviderSetup.SetupHint(_settings, _apiKeys, _cliStatus));
        _onboarding?.RefreshStatus();
    }

    private async void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.HotKey))
        {
            RegisterHotKey();
            _tray.UpdateHotKeyName(_settings.HotKey.DisplayName());
            return;
        }

        if (e.PropertyName is nameof(AppSettings.Model) or nameof(AppSettings.Effort) or
            nameof(AppSettings.CustomInstructions) or
            nameof(AppSettings.CodexPath) or nameof(AppSettings.AntigravityPath) or
            nameof(AppSettings.ProviderBaseUrls) or nameof(AppSettings.ProviderImageModes))
        {
            if (e.PropertyName is nameof(AppSettings.Model) or nameof(AppSettings.CodexPath) or nameof(AppSettings.AntigravityPath))
            {
                ++_statusRequest;
                _cliStatus = new ClaudeStatus { Detail = $"Checking {_settings.SelectedCliTitle}…" };
                _settingsWindow.RefreshCliStatus();
                _onboarding?.RefreshStatus();
            }
            _panel.SetModel(_settings.Model);
            _panel.SetSetupHint(ProviderSetup.SetupHint(_settings, _apiKeys, _cliStatus));
            _settingsDebounceCts?.Cancel();
            _settingsDebounceCts?.Dispose();
            var cts = new CancellationTokenSource();
            _settingsDebounceCts = cts;
            try
            {
                await Task.Delay(600, cts.Token);
                if (cts.IsCancellationRequested) return;
                _agent.SettingsChanged();
                if (_settings.IsCliSelected) await RefreshSetupAsync();
            }
            catch (OperationCanceledException) { }
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _perception.InvalidateDisplays();
            _overlay.RebuildScreens();
            _panel.ResetPosition();
        });
    }

    private CodexLaunchConfig? MakeCodexLaunchConfig()
    {
        string? exe = !string.IsNullOrWhiteSpace(_settings.CodexPath)
            ? CodexCLI.Locate(_settings.CodexPath)
            : (_detectedCodexPath ?? CodexCLI.Locate(""));
        if (exe is null) return null;
        return CodexCLI.MakeLaunchConfig(_settings.Model, _settings.Effort, _settings.CustomInstructions, exe);
    }

    private HTTPModelConfig MakeHttpSessionConfig()
    {
        if (!_session.IsLaunchingApi && _agent.Phase.IsBusy && _launchedApi is { } pinned)
        {
            return pinned.Config with { ApiKey = _apiKeys.Key(pinned.PresetId) };
        }

        var preset = _settings.ApiPreset ?? ModelPreset.OpenAI;
        string model = _settings.SelectedModelName;
        if (string.IsNullOrWhiteSpace(model)) model = preset.DefaultModel;
        var baseUrl = _settings.ResolvedBaseUrl(preset) ?? new Uri(preset.BaseUrl);
        string key = _apiKeys.Key(preset.Id);
        var cfg = preset.MakeConfig(
            model: model,
            apiKey: key,
            systemPrompt: SystemPrompt.Build(_settings.CustomInstructions),
            baseUrl: baseUrl.AbsoluteUri);
        var mode = _settings.ImageMode(preset);
        cfg = cfg with
        {
            SendsImages = mode switch
            {
                ProviderImageMode.Always => true,
                ProviderImageMode.Never => false,
                _ => !preset.IsTextOnly(model)
            }
        };
        _launchedApi = (preset.Id, model, baseUrl, cfg);
        return cfg;
    }
}
