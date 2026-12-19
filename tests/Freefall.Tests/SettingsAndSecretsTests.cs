using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Freefall.App;
using Freefall.Contracts;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Tests;

public sealed class SettingsAndSecretsTests
{
    [Fact]
    public void SecretStoreEncryptsWithDpapiAndIsolatesAccounts()
    {
        string dir = TestTemp.CreateDir("secret");
        try
        {
            string storePath = Path.Combine(dir, "keys.dpapi");
            var store = new SecretStore(storePath);

            AssertEx.False(store.Exists("openai"));
            AssertEx.Null(store.Read("openai"));

            const string secret = "AIzaSyTestSecretKeyValue12345";
            AssertEx.True(store.Save(secret, "openai"));
            AssertEx.True(store.Save("sk-codex-other", "openrouter"));

            AssertEx.True(store.Exists("openai"));
            AssertEx.Equal(secret, store.Read("openai"));
            AssertEx.Equal("sk-codex-other", store.Read("openrouter"));

            // Ciphertext on disk must NEVER store the plaintext API key
            string rawDisk = File.ReadAllText(storePath);
            AssertEx.DoesNotContain(secret, rawDisk);
            AssertEx.DoesNotContain("sk-codex-other", rawDisk);

            // Saving empty value deletes the entry cleanly
            AssertEx.True(store.Save("", "openai"));
            AssertEx.False(store.Exists("openai"));
            AssertEx.Null(store.Read("openai"));
            AssertEx.Equal("sk-codex-other", store.Read("openrouter"));
        }
        finally { TestTemp.DeleteDir(dir); }
    }

    [Fact]
    public void ApiKeyStoreSupportsEnvOverrideCachingAndRevisions()
    {
        string dir = TestTemp.CreateDir("apikeys");
        string envVar = APIKeyStore.EnvironmentVariable("custom-openai");
        string? prevEnv = Environment.GetEnvironmentVariable(envVar);
        try
        {
            var store = new APIKeyStore(new SecretStore(Path.Combine(dir, "keys.dpapi")));
            int revisions = 0;
            store.RevisionChanged += () => revisions++;

            AssertEx.Equal("FREEFALL_CUSTOM_OPENAI_API_KEY", envVar);
            Environment.SetEnvironmentVariable(envVar, null);

            AssertEx.False(store.HasKey("custom-openai"));
            store.SetKey("sk-stored-key", "custom-openai");
            AssertEx.True(store.HasKey("custom-openai"));
            AssertEx.Equal("sk-stored-key", store.Key("custom-openai"));
            AssertEx.False(store.KeyIsFromEnvironment("custom-openai"));
            AssertEx.Equal(1, revisions);

            // EnvironmentKey always reads FREEFALL_<PROVIDER>_API_KEY (used by CLI tools);
            // OverrideKey is intentionally restricted to DEBUG builds so Release GUI uses DPAPI only.
            Environment.SetEnvironmentVariable(envVar, "  sk-env-override  ");
            AssertEx.Equal("sk-env-override", store.EnvironmentKey("custom-openai"));
            if (APIKeyStore.AllowsEnvironmentOverride)
            {
                AssertEx.True(store.KeyIsFromEnvironment("custom-openai"));
                AssertEx.Equal("sk-env-override", store.Key("custom-openai"));
            }
            else
            {
                AssertEx.False(store.KeyIsFromEnvironment("custom-openai"));
                AssertEx.Equal("sk-stored-key", store.Key("custom-openai"));
            }

            Environment.SetEnvironmentVariable(envVar, null);
            AssertEx.Null(store.EnvironmentKey("custom-openai"));
            AssertEx.Equal("sk-stored-key", store.Key("custom-openai"));

            store.SetKey("", "custom-openai");
            AssertEx.False(store.HasKey("custom-openai"));
            AssertEx.Equal(2, revisions);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, prevEnv);
            TestTemp.DeleteDir(dir);
        }
    }

    [Fact]
    public void AppSettingsPersistsOnDiskAndSupportsCodexAndHttp()
    {
        string dir = TestTemp.CreateDir("settings");
        try
        {
            string settingsPath = Path.Combine(dir, "settings.json");
            var s1 = new AppSettings(settingsPath);
            s1.SelectProvider(AppSettings.CodexProviderId);
            AssertEx.True(s1.IsCodexSelected);
            AssertEx.Equal("codex", s1.SelectedProviderId);

            s1.Model = "codex/gpt-6.1-terra";
            s1.Effort = "high";
            s1.MouseSpeed = MouseSpeed.Balanced;
            s1.ScreenshotPolicy = ScreenshotPolicy.Always;
            s1.ScreenshotWidth = 1568;
            s1.CustomInstructions = "Use Windows Terminal";
            s1.CodexPath = @"D:\tools\codex.exe";
            s1.HasCompletedOnboarding = true;

            // Reload from JSON
            var s2 = new AppSettings(settingsPath);
            AssertEx.Equal("codex/gpt-6.1-terra", s2.Model);
            AssertEx.Equal("gpt-6.1-terra", s2.SelectedModelName);
            AssertEx.Equal("high", s2.Effort);
            AssertEx.Equal(MouseSpeed.Balanced, s2.MouseSpeed);
            AssertEx.Equal(ScreenshotPolicy.Always, s2.ScreenshotPolicy);
            AssertEx.Equal(1568, s2.ScreenshotWidth);
            AssertEx.Equal("Use Windows Terminal", s2.CustomInstructions);
            AssertEx.Equal(@"D:\tools\codex.exe", s2.CodexPath);
            AssertEx.True(s2.HasCompletedOnboarding);

            // Switch to HTTP preset and check BaseUrl normalization & menu sections
            s2.SelectProvider("openai");
            AssertEx.True(s2.ApiPreset?.Id == "openai");
            AssertEx.False(s2.IsCodexSelected);
            var localUri = AppSettings.ParseBaseUrl("localhost:11434/v1");
            AssertEx.Equal("http", localUri?.Scheme);
            var remoteUri = AppSettings.ParseBaseUrl("api.example.com/v1");
            AssertEx.Equal("https", remoteUri?.Scheme);

            var sections = s2.ModelMenuSections();
            AssertEx.True(sections.Any(sec => sec.Title == "Codex CLI"));
            AssertEx.Equal(6, sections.Count);
            AssertEx.True(sections.Any(sec => sec.Title == "OpenAI"));

            // Readiness across providers
            s2.SelectProvider(AppSettings.CodexProviderId);
            AssertEx.False(s2.IsAiReady(_ => false, new ClaudeStatus { LoggedIn = false }));
            AssertEx.True(s2.IsAiReady(_ => false, new ClaudeStatus { CliPath = "codex.exe", LoggedIn = true }));
        }
        finally { TestTemp.DeleteDir(dir); }
    }

    [Fact]
    public void AntigravityAccountPersistsSeparatelyAndRespectsScreenshotPolicy()
    {
        string dir = TestTemp.CreateDir("agy-settings");
        try
        {
            string path = Path.Combine(dir, "settings.json");
            var settings = new AppSettings(path) { Model = "codex/test", CodexPath = @"C:\Codex\codex.exe" };
            settings.SelectProvider("agy");
            AssertEx.True(settings.IsAntigravitySelected && settings.IsCliSelected);
            AssertEx.Equal("", settings.SelectedModelName);
            AssertEx.Null(settings.ApiPreset);
            AssertEx.Null(new DebugOptions(["--model", "agy/default"]).Problem);
            AssertEx.False(settings.IsAiReady(_ => true, new ClaudeStatus()));
            AssertEx.True(settings.IsAiReady(_ => false, new ClaudeStatus { CliPath = "agy.exe", LoggedIn = true }));
            settings.SelectedCliPath = @"D:\Apps\agy.exe";
            settings.Model = "agy/model-low";
            settings.SelectProvider("groq");
            var restored = new AppSettings(path);
            restored.SelectProvider("agy");
            AssertEx.Equal("agy/model-low", restored.Model);
            AssertEx.Equal("model-low", restored.SelectedModelName);
            AssertEx.Equal(@"D:\Apps\agy.exe", restored.SelectedCliPath);
            AssertEx.Equal(ScreenshotPolicy.Auto, restored.ToAgentSettings().ScreenshotPolicy);
            foreach (var policy in Enum.GetValues<ScreenshotPolicy>())
            {
                restored.ScreenshotPolicy = policy;
                AssertEx.Equal(policy, restored.ToAgentSettings().ScreenshotPolicy);
                AssertEx.Equal(policy, restored.ToAgentSettings("agy/default").ScreenshotPolicy);
            }
            restored.ScreenshotPolicy = ScreenshotPolicy.Always;
            AssertEx.True(restored.ModelMenuSections().Any(sec => sec.Title == "Antigravity CLI"));
            restored.SelectProvider("codex");
            AssertEx.Equal("codex/test", restored.Model);
            AssertEx.Equal(@"C:\Codex\codex.exe", restored.SelectedCliPath);
            AssertEx.Equal(ScreenshotPolicy.Always, restored.ToAgentSettings("agy").ScreenshotPolicy);
        }
        finally { TestTemp.DeleteDir(dir); }
    }

    [Fact]
    public void ModelSessionRouterSwitchesCleanlyBetweenAccountClisAndHttp()
    {
        var backend = SessionBackend.Codex;
        var codexSess = new StubSession();
        var agySess = new StubSession();
        var httpCfg = ModelPreset.OpenAI.MakeConfig(apiKey: "test");
        var httpSess = new HTTPModelSession(() => httpCfg);

        var events = new List<ClaudeEvent>();
        var router = new ModelSessionRouter(
            () => backend,
            () => codexSess,
            () => agySess,
            () => httpSess);
        router.EventHandler = ev => events.Add(ev);

        router.Start();
        AssertEx.True(codexSess.IsRunning);
        AssertEx.NotNull(codexSess.EventHandler);

        backend = SessionBackend.Antigravity;
        router.Restart();
        AssertEx.False(codexSess.IsRunning);
        AssertEx.Null(codexSess.EventHandler);
        AssertEx.True(agySess.IsRunning);
        AssertEx.NotNull(agySess.EventHandler);

        backend = SessionBackend.Http;
        router.Restart();
        AssertEx.False(codexSess.IsRunning);
        AssertEx.Null(codexSess.EventHandler);
        AssertEx.False(agySess.IsRunning);
        AssertEx.Null(agySess.EventHandler);
        AssertEx.True(httpSess.IsRunning);

        router.Shutdown();
        AssertEx.False(router.IsRunning);
        AssertEx.False(codexSess.IsRunning);
        AssertEx.False(httpSess.IsRunning);
    }

    [Fact]
    public void ProviderSetupProducesAccurateHints()
    {
        var settings = new AppSettings(inMemory: true);
        var keys = new APIKeyStore { UsesKeychain = false };

        settings.SelectProvider(AppSettings.CodexProviderId);
        string? missingCodex = ProviderSetup.SetupHint(settings, keys, new ClaudeStatus());
        AssertEx.Contains("Codex CLI", missingCodex ?? "");

        string? readyCodex = ProviderSetup.SetupHint(
            settings, keys, new ClaudeStatus { CliPath = "codex.exe", LoggedIn = true });
        AssertEx.Null(readyCodex);

        settings.SelectProvider("openai");
        string? missingKey = ProviderSetup.SetupHint(settings, keys, new ClaudeStatus());
        AssertEx.Contains("API key", missingKey ?? "");
    }

    [Fact]
    public void ObsoleteProvidersGoBackToSetupAndNeverRunAsCli()
    {
        string dir = TestTemp.CreateDir("migration");
        try
        {
            string path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """
                {"Model":"ollama/anything","HasCompletedOnboarding":true,"ProviderModels":{"ollama":"anything","groq":"openai/gpt-oss-120b"}}
                """);
            var settings = new AppSettings(path);
            AssertEx.Equal("codex", settings.Model);
            AssertEx.False(settings.HasCompletedOnboarding);
            AssertEx.Equal("", settings.SavedModel("ollama"));
            foreach (string model in new[] { "haiku", "sonnet", "opus", "gemini/gemini-embedding-001", "ollama/m", "groq/", "unknown" })
            {
                AssertEx.False(AppSettings.IsSupportedModel(model));
                AssertEx.NotNull(new DebugOptions(["--model", model]).Problem);
            }
            settings.SelectProvider("groq");
            AssertEx.Equal("groq/openai/gpt-oss-120b", settings.Model);
            AssertEx.Equal("openai/gpt-oss-120b", settings.SelectedModelName);
            AssertEx.Equal(ScreenshotPolicy.Never, settings.ToAgentSettings().ScreenshotPolicy);
            AssertEx.Equal(6, settings.ModelMenuSections().Count);
        }
        finally { TestTemp.DeleteDir(dir); }
    }

    [Fact]
    public void CorruptKeyStoreIsPreserved()
    {
        string dir = TestTemp.CreateDir("broken-keys");
        try
        {
            string path = Path.Combine(dir, "keys.dpapi");
            File.WriteAllText(path, "broken");
            var store = new SecretStore(path);
            AssertEx.False(store.Save("test-only", "groq"));
            AssertEx.Equal("broken", File.ReadAllText(path));
        }
        finally { TestTemp.DeleteDir(dir); }
    }

    [Fact]
    public void GeminiRemembersTheFullCatalogAndOnlyOffersChatModelsForTasks()
    {
        string dir = TestTemp.CreateDir("gemini-settings");
        try
        {
            string path = Path.Combine(dir, "settings.json");
            var settings = new AppSettings(path);
            settings.SelectProvider("gemini");
            AssertEx.Equal(ModelPreset.Gemini.DefaultModel, settings.SelectedModelName);
            settings.SetGeminiCatalog(["gemini-future", "gemini-embedding-001", "gemini-live-1"]);
            settings.Model = AppSettings.MakeModelId("gemini", "models/gemini-future");
            AssertEx.True(settings.IsAiReady(id => id == "gemini", new ClaudeStatus()));
            settings.SelectProvider("agy");
            var restored = new AppSettings(path);
            restored.SelectProvider("gemini");
            AssertEx.Equal("gemini/gemini-future", restored.Model);
            AssertEx.Equal(3, restored.GeminiCatalog.Count);
            var choice = restored.ModelMenuSections().Single(s => s.Title == "Google Gemini").Choices.Single();
            AssertEx.Equal(restored.Model, choice.Id);
            AssertEx.Equal(ScreenshotPolicy.Auto, restored.ToAgentSettings().ScreenshotPolicy);
            restored.SetImageMode(ProviderImageMode.Never, ModelPreset.Gemini);
            AssertEx.Equal(ScreenshotPolicy.Never, restored.ToAgentSettings().ScreenshotPolicy);
            AssertEx.Equal(ScreenshotPolicy.Auto, restored.ToAgentSettings("agy").ScreenshotPolicy);
            AssertEx.Equal("FREEFALL_GEMINI_API_KEY", APIKeyStore.EnvironmentVariable("gemini"));
        }
        finally { TestTemp.DeleteDir(dir); }
    }

    private static IEnumerable<T> FindControls<T>(DependencyObject parent) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is T control) yield return control;
            foreach (var nested in FindControls<T>(child)) yield return nested;
        }
    }

    [Fact]
    public void GeminiPickerShowsTheEntireCatalogAndCanSwitchChatModels()
    {
        var settings = new AppSettings(inMemory: true);
        settings.SelectProvider("gemini");
        var setup = new Freefall.UI.ProviderSetupPanel(settings, new APIKeyStore { UsesKeychain = false },
            ModelPreset.Gemini, compact: false, () => { });
        var models = FindControls<ComboBox>(setup).Single(box => box.IsTextSearchEnabled && box.Items.Count > 3);
        AssertEx.Equal(settings.GeminiCatalog.Count, models.Items.Count);
        AssertEx.True(models.Items.OfType<ComboBoxItem>().Any(item => !item.IsEnabled &&
            item.Content.ToString()!.Contains("embedding")));
        models.SelectedItem = "gemini-pro-latest";
        AssertEx.Equal("gemini/gemini-pro-latest", settings.Model);
    }

    [Fact]
    public async Task CompactPanelStaysSmallRestoresDraftAndExpandsForApproval()
    {
        using var panel = new Freefall.UI.CommandPanelController(new AppSettings(inMemory: true), new APIKeyStore { UsesKeychain = false });
        panel.Show();
        var window = System.Windows.Application.Current.Windows.Cast<System.Windows.Window>().Single(w => w.Title == "Freefall");
        panel.RestoreDraft("draft");
        panel.AgentTaskStarted("review this");
        panel.AgentPhaseChanged(AgentPhase.ThinkingInstance);
        void Click(string name) => FindControls<Button>(window).Single(b => AutomationProperties.GetName(b) == name)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click("Minimize to icon");
        panel.AgentActivity("Working…");
        panel.AgentSaid(new string('A', 500));
        panel.AgentPhaseChanged(AgentPhase.ActingInstance);
        window.UpdateLayout();
        AssertEx.True(panel.IsCompact && panel.IsVisible);
        AssertEx.True(window.ActualWidth <= 48 && window.ActualHeight <= 48);
        Click("Restore Freefall");
        AssertEx.False(panel.IsCompact);
        panel.MinimizeToIcon();
        panel.Toggle();
        AssertEx.False(panel.IsCompact);
        AssertEx.True(window.ActualWidth > 300);
        AssertEx.Equal("draft", panel.Model.InputText);
        AssertEx.Equal(2, panel.Model.Messages.Count);
        panel.MinimizeToIcon();
        panel.AgentPhaseChanged(AgentPhase.ConfirmingInstance);
        var reply = panel.AgentConfirmAsync("Continue?");
        AssertEx.False(panel.IsCompact);
        panel.MinimizeToIcon();
        AssertEx.False(panel.IsCompact);
        AssertEx.False(reply.IsCompleted);
        panel.AgentPhaseChanged(AgentPhase.IdleInstance);
        AssertEx.False(await reply);
    }

    [Fact]
    public async Task PanelUsesTheSavedModelAndCancelsPendingQuestions()
    {
        var settings = new AppSettings(inMemory: true) { Model = "groq/openai/gpt-oss-120b" };
        using var panel = new Freefall.UI.CommandPanelController(settings, new APIKeyStore { UsesKeychain = false });
        AssertEx.Equal("gpt-oss-120b", panel.Model.ShortModelName);
        panel.AgentPhaseChanged(AgentPhase.ConfirmingInstance);
        var question = panel.AgentConfirmAsync("Continue?");
        panel.AgentPhaseChanged(AgentPhase.IdleInstance);
        AssertEx.False(await question.WaitAsync(TimeSpan.FromSeconds(2)));
        AssertEx.Null(panel.Model.PendingConfirmation);
        panel.Hide();
        panel.Show();
        AssertEx.True(panel.IsVisible);
    }

    [Fact]
    public async Task TrayStartsAndReopensWindowsWithoutKeys()
    {
        var settings = new AppSettings(inMemory: true) { Model = "codex", HasCompletedOnboarding = true };
        using var controller = new AppDelegate(settings, new APIKeyStore { UsesKeychain = false });
        await Task.Delay(200);
        controller.TogglePanel();
        controller.ShowPanel();
        controller.ShowSettings();
        controller.PanelSelectedModel("groq/openai/gpt-oss-120b");
        controller.PanelSelectedModel("agy");
        AssertEx.True(settings.IsAntigravitySelected);
        controller.NewConversation();
        controller.PanelSelectedModel("codex");
        controller.NewConversation();
        controller.ShowOnboarding();
        await Task.Delay(250);
        AssertEx.True(System.Windows.Application.Current.Windows.OfType<System.Windows.Window>()
            .Any(w => w.IsVisible && w.Title == "Freefall Settings"));
        AssertEx.Equal("codex", settings.Model);
    }

    private sealed class StubSession : IClaudeSessioning
    {
        public Action<ClaudeEvent>? EventHandler { get; set; }
        public Action<string?>? TerminationHandler { get; set; }
        public bool IsRunning { get; private set; }
        public void Start() => IsRunning = true;
        public void Send(string text, byte[]? imageJpeg, MessagePriority? priority = null) => Start();
        public void Interrupt() { }
        public void Restart(ClaudeLaunchConfig? config = null) => Start();
        public void Shutdown() => IsRunning = false;
    }
}
