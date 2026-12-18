using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FreefallCore;

public abstract record AgentPhase
{
    private AgentPhase() { }

    public sealed record Idle() : AgentPhase;
    public sealed record Starting() : AgentPhase;
    public sealed record Thinking() : AgentPhase;
    public sealed record Acting() : AgentPhase;
    public sealed record Confirming() : AgentPhase;
    public sealed record Paused() : AgentPhase;
    public sealed record Error(string Message) : AgentPhase;

    public static readonly AgentPhase IdleInstance = new Idle();
    public static readonly AgentPhase StartingInstance = new Starting();
    public static readonly AgentPhase ThinkingInstance = new Thinking();
    public static readonly AgentPhase ActingInstance = new Acting();
    public static readonly AgentPhase ConfirmingInstance = new Confirming();
    public static readonly AgentPhase PausedInstance = new Paused();

    public bool IsBusy => this is Starting or Thinking or Acting or Confirming or Paused;
}

public enum InputSource
{
    Typed,
    Voice
}

public enum ScreenshotPolicy
{
    Auto,
    Always,
    Never
}

public sealed record AgentSettings
{
    public string Model { get; init; } = "codex";
    public string Effort { get; init; } = "low";
    public int MaxStepsPerTask { get; init; } = 40;
    public ScreenshotPolicy ScreenshotPolicy { get; init; } = ScreenshotPolicy.Auto;
    public string CustomInstructions { get; init; } = "";
    public string ClaudePath { get; init; } = "";
    public string AntigravityPath { get; init; } = "";
    public string CodexPath { get; init; } = "";
    public int SettleDelayMs { get; init; } = 120;
    public int SparseElementThreshold { get; init; } = 12;
}

public sealed record ClaudeStatus
{
    public string? CliPath { get; init; }
    public string? Version { get; init; }
    public bool LoggedIn { get; init; }
    public string? AuthMethod { get; init; }
    public string? Detail { get; init; }
    public bool IsInstalled => CliPath is not null;
    public bool CanLaunch => IsInstalled && LoggedIn;
}

public sealed record TurnMetrics(
    int? FirstTokenMs = null,
    int? FirstActionMs = null,
    int? TurnMs = null,
    int? PerceptionMs = null);

public enum MessagePriority
{
    Now,
    Next,
    Later
}

public sealed record TurnResult
{
    public const string OutputLimitReason = "max_tokens";
    public const string ModelAPIErrorReason = "model_api_error";

    public bool IsError { get; init; }
    public string Subtype { get; init; } = "";
    public string? Text { get; init; }
    public int? DurationMs { get; init; }
    public int? ApiDurationMs { get; init; }
    public double? CostUSD { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? CacheReadTokens { get; init; }
    public int? CacheCreationTokens { get; init; }
    public string? TerminalReason { get; init; }
    public string? SessionId { get; init; }

    public int? ConversationTokens
    {
        get
        {
            int[]? counts = null;
            var list = new List<int>(4);
            if (InputTokens.HasValue) list.Add(InputTokens.Value);
            if (CacheReadTokens.HasValue) list.Add(CacheReadTokens.Value);
            if (CacheCreationTokens.HasValue) list.Add(CacheCreationTokens.Value);
            if (OutputTokens.HasValue) list.Add(OutputTokens.Value);
            if (list.Count == 0) return null;
            int sum = 0;
            foreach (int v in list) sum += v;
            _ = counts;
            return sum;
        }
    }

    public bool LooksLikeAuthError
    {
        get
        {
            if (string.IsNullOrEmpty(Text)) return false;
            string t = Text.ToLowerInvariant();
            string[] needles =
            {
                "not logged in", "please run /login", "/login",
                "invalid api key", "authentication", "unauthorized",
                "oauth", "credit balance"
            };
            foreach (string needle in needles)
            {
                if (t.Contains(needle, StringComparison.Ordinal))
                    return true;
            }
            return ContainsStatusCode401(t);
        }
    }

    private static bool ContainsStatusCode401(string lowerText)
    {
        int idx = 0;
        while ((idx = lowerText.IndexOf("401", idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsAsciiDigit(lowerText[idx - 1]);
            bool rightOk = idx + 3 == lowerText.Length || !char.IsAsciiDigit(lowerText[idx + 3]);
            if (leftOk && rightOk) return true;
            idx += 3;
        }
        return false;
    }
}

public abstract record ClaudeEvent
{
    private ClaudeEvent() { }

    public sealed record Initialized(string? SessionId, string? Model) : ClaudeEvent;
    public sealed record MessageStart() : ClaudeEvent;
    public sealed record BlockStart(string Type) : ClaudeEvent;
    public sealed record TextDelta(string Text) : ClaudeEvent;
    public sealed record MessageStop() : ClaudeEvent;
    public sealed record Assistant(string Text, bool IsSynthetic) : ClaudeEvent;
    public sealed record Result(TurnResult TurnResult) : ClaudeEvent;
    public sealed record ControlResponse(string? RequestId, bool Success, string? Error) : ClaudeEvent;
    public sealed record ControlRequest(string RequestId, string Subtype) : ClaudeEvent;
    public sealed record Other(string Type) : ClaudeEvent;
}

public sealed record ClaudeLaunchConfig : IEquatable<ClaudeLaunchConfig>
{
    public string ExecutablePath { get; init; } = "";
    public string Model { get; init; } = "haiku";
    public string Effort { get; init; } = "low";
    public string SystemPrompt { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    public IReadOnlyList<string> ExtraArguments { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Arguments()
    {
        var args = new List<string>
        {
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--model", Model,
            "--effort", Effort,
            "--tools", "",
            "--strict-mcp-config",
            "--mcp-config", "{\"mcpServers\":{}}",
            "--safe-mode",
            "--disable-slash-commands",
            "--no-session-persistence",
            "--system-prompt", SystemPrompt,
        };
        args.AddRange(ExtraArguments);
        return args;
    }

    public bool Equals(ClaudeLaunchConfig? other)
    {
        if (other is null) return false;
        if (ExecutablePath != other.ExecutablePath ||
            Model != other.Model ||
            Effort != other.Effort ||
            SystemPrompt != other.SystemPrompt ||
            WorkingDirectory != other.WorkingDirectory)
            return false;

        if (!ExtraArguments.SequenceEqual(other.ExtraArguments))
            return false;

        if (Environment is null && other.Environment is null) return true;
        if (Environment is null || other.Environment is null) return false;
        if (Environment.Count != other.Environment.Count) return false;
        foreach (var kv in Environment)
        {
            if (!other.Environment.TryGetValue(kv.Key, out var val) || val != kv.Value)
                return false;
        }
        return true;
    }

    public override int GetHashCode() =>
        HashCode.Combine(ExecutablePath, Model, Effort, SystemPrompt, WorkingDirectory, ExtraArguments.Count);
}

public interface IPerceiving
{
    Task<ScreenObservation> ObserveAsync(bool includeScreenshot, CancellationToken ct = default);

    async Task<ScreenObservation> ObserveAsync(Func<ScreenObservation, bool> needsScreenshot, CancellationToken ct = default)
    {
        var first = await ObserveAsync(includeScreenshot: false, ct);
        if (first.ScreenshotJpeg is null && first.ScreenRecordingAvailable && needsScreenshot(first))
        {
            return await ObserveAsync(includeScreenshot: true, ct);
        }
        return first;
    }
}

public interface IActionExecuting
{
    IActionExecutorDelegate? Delegate { get; set; }
    bool IsPaused { get; set; }
    void Enqueue(AgentAction action);
    Task DrainAsync(CancellationToken ct = default);
    void CancelAll();
    IReadOnlyList<string> TakeFeedback();
}

public interface IActionExecutorDelegate
{
    void ExecutorWillPerform(AgentAction action, string description);
    void ExecutorDidFail(AgentAction action, string error);
    Task<bool> ExecutorNeedsConfirmationAsync(string message);
    void ExecutorDidSay(string text);
}

public interface IAgentUI
{
    void AgentPhaseChanged(AgentPhase phase);
    void AgentActivity(string? text);
    void AgentSaid(string text);
    void AgentError(string text);
    Task<bool> AgentConfirmAsync(string question);
    void AgentMetrics(TurnMetrics metrics);
    void AgentTaskStarted(string instruction);
}

public interface IClaudeSessioning
{
    Action<ClaudeEvent>? EventHandler { get; set; }
    Action<string?>? TerminationHandler { get; set; }
    bool IsRunning { get; }
    void Start();
    void Send(string text, byte[]? imageJpeg, MessagePriority? priority = null);
    void Interrupt();
    void Restart(ClaudeLaunchConfig? config = null);
    void Shutdown();
}
