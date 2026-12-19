using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Actuation;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.App;

public sealed class DebugOptions
{
    public static readonly string[] ModeFlags =
    {
        "--check-codex", "--check-gemini", "--check-agy", "--check-agy-vision", "--bench", "--list-models", "--dry-run", "--run-task",
        "--dump-screen", "--panel-snapshot", "--screenshot", "--act"
    };

    public string? ModelId { get; }
    public Uri? BaseUrl { get; }
    public string? Problem { get; }
    private readonly string[] _args;

    public DebugOptions(string[] args)
    {
        _args = args;
        ModelId = ValueAfter("--model", args);
        if (HasFlag("--model") && !AppSettings.IsSupportedModel(ModelId))
            Problem = "Use --model codex, agy, openai/<model>, gemini/<model>, openrouter/<model> or groq/<model>.";
        if (HasFlag("--base-url") && ValueAfter("--base-url", args) is null)
            Problem = "--base-url requires a URL.";
        if (ValueAfter("--base-url", args) is { } rawBase)
        {
            var parsed = AppSettings.ParseBaseUrl(rawBase);
            if (parsed is null)
                Problem = $"--base-url needs an http:// or https:// URL, got {rawBase}";
            else
                BaseUrl = parsed;
        }
    }

    public static string? ValueAfter(string flag, string[] args)
    {
        int idx = Array.IndexOf(args, flag);
        if (idx < 0 || idx + 1 >= args.Length) return null;
        string next = args[idx + 1];
        return next.StartsWith("--", StringComparison.Ordinal) ? null : next;
    }

    public bool HasFlag(string flag) => Array.IndexOf(_args, flag) >= 0;

    public (HTTPModelConfig? Config, string? Error) ApiModelConfig(string rawModelId, AppSettings settings, APIKeyStore keys)
    {
        if (Problem is not null) return (null, Problem);
        var parsed = AppSettings.ParseModelId(rawModelId);
        if (parsed is null)
            return (null, $"Unknown model prefix in \"{rawModelId}\".");

        var preset = ModelPreset.Preset(parsed.Value.PresetId);
        if (preset is null)
            return (null, $"Unknown provider \"{parsed.Value.PresetId}\".");

        var url = BaseUrl ?? settings.ResolvedBaseUrl(preset);
        if (url is null)
            return (null, $"Missing Base URL for {preset.Title}. Pass --base-url or configure it in Settings.");

        string key = "";
        if (keys.EnvironmentKey(preset.Id) is { } envKey)
        {
            key = envKey;
        }
        else if (BaseUrl is null)
        {
            key = keys.Key(preset.Id);
            if (key.Length == 0 && preset == ModelPreset.Gemini)
                key = APIKeyStore.GoogleEnvironmentKey()?.Value ?? "";
        }
        else if (preset.NeedsApiKey)
        {
            return (null, $"--base-url never uses a saved key: set {APIKeyStore.EnvironmentVariable(preset.Id)} for this run.");
        }

        var cfg = preset.MakeConfig(
            model: parsed.Value.Model,
            apiKey: key,
            systemPrompt: SystemPrompt.Build(settings.CustomInstructions),
            baseUrl: url.AbsoluteUri);
        var mode = settings.ImageMode(preset);
        cfg = cfg with
        {
            SendsImages = mode switch
            {
                ProviderImageMode.Always => true,
                ProviderImageMode.Never => false,
                _ => !preset.IsTextOnly(parsed.Value.Model)
            }
        };
        if (cfg.ValidationError() is { } valErr)
            return (null, valErr.Message);

        return (cfg, null);
    }
}

internal static class DebugCommands
{
    internal static async Task<IClaudeSessioning?> CreateCliAsync(string model, AppSettings settings)
    {
        bool agy = AntigravityCLI.IsAntigravityModel(model);
        string title = agy ? "Antigravity CLI (agy)" : "Codex CLI (codex)";
        var path = agy ? await AntigravityCLI.ResolveAsync(settings.AntigravityPath)
            : await CodexCLI.ResolveAsync(settings.CodexPath);
        if (path is null)
        {
            Console.Error.WriteLine($"Could not find {title}. Check its path in Settings.");
            return null;
        }
        Console.WriteLine($"model: {model} via {title} ({path})");
        return agy ? new AntigravitySession(() => AntigravityCLI.MakeLaunchConfig(model, settings.CustomInstructions, path))
            : new CodexSession(() => CodexCLI.MakeLaunchConfig(model, settings.Effort, settings.CustomInstructions, path));
    }

    public static async Task<int> CheckGeminiAsync(DebugOptions opts, AppSettings settings, APIKeyStore keys)
    {
        var model = opts.ModelId ?? (settings.ApiPreset == ModelPreset.Gemini
            ? settings.Model : AppSettings.MakeModelId("gemini", ModelPreset.Gemini.DefaultModel));
        if (AppSettings.ParseModelId(model)?.PresetId != "gemini")
        {
            Console.Error.WriteLine("Choose --model gemini/<model> for the Gemini connection check.");
            return 2;
        }
        var (cfg, error) = opts.ApiModelConfig(model, settings, keys);
        if (cfg is null) { Console.Error.WriteLine(error); return 2; }
        var result = await HTTPModelSession.TestConnectionAsync(cfg);
        Console.WriteLine(result.Message);
        return result.Ok && result.FirstTokenMs.HasValue ? 0 : 1;
    }

    public static async Task<int> RunListModelsAsync(DebugOptions opts, string[] args, AppSettings settings, APIKeyStore keys)
    {
        if (opts.Problem is not null)
        {
            Console.Error.WriteLine($"error: {opts.Problem}");
            return 2;
        }

        string target = DebugOptions.ValueAfter("--list-models", args) ?? settings.Model;
        string prefix = target.Contains('/') ? target[..target.IndexOf('/')] : target;
        if (AntigravityCLI.IsAntigravityModel(target) || CodexCLI.IsCodexModel(target))
        {
            try
            {
                Console.WriteLine(AntigravityCLI.IsAntigravityModel(target)
                    ? await AntigravityCLI.AvailableModelsAsync(settings.AntigravityPath)
                    : await CodexCLI.AvailableModelsAsync(settings.CodexPath));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
        var preset = ModelPreset.Preset(prefix);
        if (preset is null)
        {
            Console.Error.WriteLine($"Unknown provider {prefix}. Providers: codex, agy, {string.Join(", ", ModelPreset.All.Select(p => p.Id))}");
            return 2;
        }

        string modelId = AppSettings.MakeModelId(preset.Id, preset.DefaultModel);
        var (cfg, err) = opts.ApiModelConfig(modelId, settings, keys);
        if (cfg is null)
        {
            Console.Error.WriteLine($"error: {err}");
            return 2;
        }

        try
        {
            var models = await HTTPModelSession.ListModelsAsync(cfg, opts.BaseUrl is null ? preset.ModelsUrl : null);
            Console.WriteLine($"{models.Count} models from {cfg.ProviderName} ({cfg.BaseUrl}):");
            foreach (var m in models) Console.WriteLine(m);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    public static async Task<int> RunDumpScreenAsync(PerceptionEngine perception)
    {
        string text = await perception.DebugDumpAsync();
        Console.WriteLine(text);
        return 0;
    }

    public static async Task<int> RunScreenshotAsync(PerceptionEngine perception, string outPath)
    {
        var obs = await perception.ObserveAsync(includeScreenshot: true);
        if (obs.ScreenshotJpeg is null || obs.ScreenshotJpeg.Length == 0)
        {
            Console.Error.WriteLine("error: failed to capture screenshot");
            return 1;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        await File.WriteAllBytesAsync(outPath, obs.ScreenshotJpeg);
        Console.WriteLine($"Wrote {obs.ScreenshotJpeg.Length} bytes to {outPath}");
        return 0;
    }

    public static async Task<int> RunActAsync(PerceptionEngine perception, ActionExecutor executor, string commands)
    {
        var screen = await perception.ObserveAsync(includeScreenshot: false);
        bool declined = false;
        var ui = new TaskRunnerUI(_ => declined = true);
        var reporter = new CliActionDelegate(ui);
        executor.Delegate = reporter;
        var actions = new List<AgentAction>();
        string? opened = null;
        foreach (string line in commands.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (ActionParser.Parse(line) is not ParseResult.Action parsed)
            {
                Console.Error.WriteLine("Invalid command. No actions were executed.");
                return 2;
            }
            if (parsed.Value.IsControl) break;
            if (RiskGate.Question(parsed.Value, screen, opened) is { } question)
                actions.Add(new AgentAction.Confirm(question));
            if (parsed.Value is AgentAction.Open open) opened = open.Target;
            actions.Add(parsed.Value);
        }
        foreach (var action in actions) executor.Enqueue(action);
        await executor.DrainAsync();
        foreach (string fb in executor.TakeFeedback())
            Console.WriteLine($"feedback: {fb}");
        return declined ? 4 : reporter.Failed ? 1 : 0;
    }

    public static async Task<int> RunTaskAsync(
        DebugOptions opts,
        string instruction,
        AppSettings settings,
        APIKeyStore keys,
        PerceptionEngine perception,
        ActionExecutor executor,
        UserActivityMonitor activity)
    {
        if (string.IsNullOrWhiteSpace(instruction))
        {
            Console.Error.WriteLine("Usage: Freefall --run-task \"<instruction>\" [--model <id>] [--base-url <url>]");
            return 2;
        }

        string modelId = opts.ModelId ?? settings.Model;
        IClaudeSessioning session;

        if (AntigravityCLI.IsAntigravityModel(modelId) || CodexCLI.IsCodexModel(modelId))
        {
            var cli = await DebugCommands.CreateCliAsync(modelId, settings);
            if (cli is null) return 2;
            session = cli;
        }
        else if (AppSettings.ParseModelId(modelId) is not null)
        {
            var (cfg, err) = opts.ApiModelConfig(modelId, settings, keys);
            if (cfg is null)
            {
                Console.Error.WriteLine($"error: {err}");
                return 2;
            }
            Console.WriteLine($"model: {cfg.Model} on {cfg.ProviderName} ({cfg.BaseUrl}), screenshots {(cfg.SendsImages ? "on" : "off")}");
            session = new HTTPModelSession(() => cfg);
        }
        else
        {
            Console.Error.WriteLine("Unknown model. Use codex, agy, openai/<model>, gemini/<model>, openrouter/<model> or groq/<model>.");
            return 2;
        }

        Console.WriteLine("To abort: press Escape twice, or move the mouse or type.");
        Console.WriteLine($"task: {instruction}");

        bool declined = false;
        bool stoppedByUser = false;
        var ui = new TaskRunnerUI(_ => declined = true);
        var agentSettings = settings.ToAgentSettings(modelId);
        var agent = new AgentController(session, perception, executor, ui, () => agentSettings);

        activity.AgentActive = true;
        activity.OnDoubleEscape = () => { stoppedByUser = true; agent.Stop(); };
        activity.OnUserTakeover = () => { if (settings.PauseOnUserInput) { stoppedByUser = true; agent.Stop(); } };
        activity.Start();

        try
        {
            agent.Submit(instruction, InputSource.Typed);

            long started = Stopwatch.GetTimestamp();
            int limit = session is AntigravitySession ? 300 : 120;
            while (Stopwatch.GetElapsedTime(started).TotalSeconds < limit)
            {
                if (!agent.Phase.IsBusy) break;
                await Task.Delay(100);
            }

            if (stoppedByUser)
            {
                Console.WriteLine("          stopped by user");
                return 5;
            }
            if (declined)
            {
                Console.WriteLine("          stopped at confirmation (declined in --run-task)");
                return 4;
            }
            if (agent.Phase is AgentPhase.Error errPhase)
            {
                Console.Error.WriteLine($"error: {errPhase.Message}");
                return 1;
            }
            if (agent.Phase.IsBusy)
            {
                agent.Stop();
                Console.Error.WriteLine($"error: timed out after {limit} s");
                return 3;
            }

            Console.WriteLine("done");
            return 0;
        }
        finally
        {
            activity.Stop();
            session.Shutdown();
        }
    }

    private sealed class CliActionDelegate : IActionExecutorDelegate
    {
        private readonly TaskRunnerUI _ui;
        public CliActionDelegate(TaskRunnerUI ui) => _ui = ui;
        public void ExecutorWillPerform(AgentAction action, string description) => Console.WriteLine($"  {description}");
        public bool Failed { get; private set; }
        public void ExecutorDidFail(AgentAction action, string error)
        {
            Failed = true;
            Console.Error.WriteLine($"  FAILED {action.ShortDescription}: {error}");
        }
        public Task<bool> ExecutorNeedsConfirmationAsync(string message) => _ui.AgentConfirmAsync(message);
        public void ExecutorDidSay(string text) => Console.WriteLine($"  say: {text}");
    }
}

internal sealed class TaskRunnerUI : IAgentUI
{
    private readonly long _startTick = Stopwatch.GetTimestamp();
    private readonly Action<string> _onDeclined;

    public TaskRunnerUI(Action<string> onDeclined) => _onDeclined = onDeclined;

    public void AgentPhaseChanged(AgentPhase phase) =>
        Console.WriteLine($"          [{phase.GetType().Name.ToLowerInvariant()}]");

    public void AgentActivity(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            int ms = (int)Stopwatch.GetElapsedTime(_startTick).TotalMilliseconds;
            Console.WriteLine($"{ms,6} ms  {text}");
        }
    }

    public void AgentSaid(string text) => Console.WriteLine($"          say: {text}");
    public void AgentError(string text) => Console.Error.WriteLine($"error: {text}");

    public Task<bool> AgentConfirmAsync(string question)
    {
        Console.WriteLine($"          confirm: {question} → (declined automatically)");
        _onDeclined(question);
        return Task.FromResult(false);
    }

    public void AgentMetrics(TurnMetrics m) =>
        Console.WriteLine($"\nfirst token: {Fmt(m.FirstTokenMs)}   first command: {Fmt(m.FirstActionMs)}   turn: {Fmt(m.TurnMs)}");

    public void AgentTaskStarted(string instruction) { }

    private static string Fmt(int? ms) => ms is { } v ? $"{v} ms" : "—";
}
