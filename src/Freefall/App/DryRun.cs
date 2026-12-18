using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Freefall.Contracts;
using Freefall.Perception;
using FreefallCore;

namespace Freefall.App;

internal static class DryRun
{
    public static async Task<int> RunAsync(
        DebugOptions opts,
        string taskInstruction,
        AppSettings settings,
        APIKeyStore keys,
        PerceptionEngine perception)
    {
        string instruction = string.IsNullOrWhiteSpace(taskInstruction) ? "What's on my screen?" : taskInstruction;
        string modelId = opts.ModelId ?? settings.Model;

        IClaudeSessioning session;
        if (CodexCLI.IsCodexModel(modelId))
        {
            var codexPath = await CodexCLI.ResolveAsync(settings.CodexPath);
            if (codexPath is null)
            {
                Console.Error.WriteLine("error: Codex CLI (codex) not found. Specify --model <provider>/<model> or install codex.");
                return 2;
            }
            Console.WriteLine($"model: {modelId} via Codex CLI ({codexPath})\n");
            session = new CodexSession(() => CodexCLI.MakeLaunchConfig(modelId, settings.Effort, settings.CustomInstructions, codexPath));
        }
        else if (AppSettings.ParseModelId(modelId) is not null)
        {
            var (cfg, err) = opts.ApiModelConfig(modelId, settings, keys);
            if (cfg is null)
            {
                Console.Error.WriteLine($"error: {err}");
                return 2;
            }
            Console.WriteLine($"model: {cfg.Model} on {cfg.ProviderName} ({cfg.BaseUrl}), screenshots {(cfg.SendsImages ? "on" : "off")}\n");
            session = new HTTPModelSession(() => cfg);
        }
        else
        {
            Console.Error.WriteLine("Unknown model. Use codex, openai/<model>, openrouter/<model> or groq/<model>.");
            return 2;
        }

        var initialObs = await perception.ObserveAsync(includeScreenshot: false);
        Console.WriteLine(ObservationFormatter.Format(initialObs));
        Console.WriteLine($"\nUser: {instruction}\n");

        var executor = new PrintingExecutor();
        var ui = new PrintingUI();
        var agentSettings = settings.ToAgentSettings(modelId) with { MaxStepsPerTask = 0 };
        var agent = new AgentController(session, perception, executor, ui, () => agentSettings);

        try
        {
            agent.Submit(instruction, InputSource.Typed);
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalSeconds < 60.0)
            {
                if (!agent.Phase.IsBusy) break;
                await Task.Delay(100);
            }
            if (agent.Phase.IsBusy)
            {
                agent.Stop();
                Console.Error.WriteLine("Dry run timed out after 60 seconds.");
                return 3;
            }
            return agent.Phase is AgentPhase.Error ? 1 : 0;
        }
        finally
        {
            session.Shutdown();
        }
    }

    private sealed class PrintingExecutor : IActionExecuting
    {
        private readonly long _startTick = Stopwatch.GetTimestamp();
        public IActionExecutorDelegate? Delegate { get; set; }
        public bool IsPaused { get; set; }
        public void Enqueue(AgentAction action)
        {
            if (action.IsControl) return;
            int ms = (int)Stopwatch.GetElapsedTime(_startTick).TotalMilliseconds;
            Console.WriteLine($"{ms,6} ms  {action.ShortDescription}");
            if (action is AgentAction.Say s) Delegate?.ExecutorDidSay(s.Text);
        }
        public Task DrainAsync(System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public void CancelAll() { }
        public IReadOnlyList<string> TakeFeedback() => Array.Empty<string>();
    }

    private sealed class PrintingUI : IAgentUI
    {
        public void AgentPhaseChanged(AgentPhase phase) { }
        public void AgentActivity(string? text) { }
        public void AgentSaid(string text) => Console.WriteLine($"          say: {text}");
        public void AgentError(string text) => Console.Error.WriteLine($"error: {text}");
        public Task<bool> AgentConfirmAsync(string question)
        {
            Console.WriteLine($"          confirm: {question} → (dry run: declined)");
            return Task.FromResult(false);
        }
        public void AgentMetrics(TurnMetrics m) =>
            Console.WriteLine($"\nfirst token: {Fmt(m.FirstTokenMs)}   first command: {Fmt(m.FirstActionMs)}   turn: {Fmt(m.TurnMs)}");
        public void AgentTaskStarted(string instruction) { }
        private static string Fmt(int? ms) => ms is { } v ? $"{v} ms" : "—";
    }
}
