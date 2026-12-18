using System.Diagnostics;
using System.Text.Json;

namespace FreefallCore;

/// <summary>One isolated codex exec per turn. Only completed assistant replies may drive Freefall.</summary>
public sealed class CodexSession(Func<CodexLaunchConfig?> configProvider) : AccountCliSession(configProvider, "Codex", CodexCLI.StatusAsync)
{
    private protected override async Task<TurnResult> InvokeAsync(Conversation session, Turn turn, string prompt, CancellationToken ct)
    {
        var cfg = session.Config;
        var args = new List<string> { "exec", "--ignore-user-config", "--ephemeral", "--sandbox", "read-only",
            "--skip-git-repo-check", "--json", "--color", "never" };
        if (!string.IsNullOrWhiteSpace(cfg.Model)) args.AddRange(["--model", cfg.Model]);
        string? imagePath = null;
        try
        {
            if (turn.Image is { Length: > 0 })
            {
                imagePath = Path.GetFullPath(Path.Combine(cfg.WorkingDirectory, $"frame-{Guid.NewGuid():N}.jpg"));
                await File.WriteAllBytesAsync(imagePath, turn.Image, ct).ConfigureAwait(false);
                args.AddRange(["--image", imagePath]);
            }

            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                var invocation = new List<string>(args);
                if (!session.OmitEffort) invocation.AddRange(["-c", $"model_reasoning_effort=\"{cfg.Effort}\""]);
                invocation.Add("-");
                var output = await ClaudeProcessRunner.RunAsync(cfg.ExecutablePath, invocation,
                    CodexCLI.LoginEnvironment(cfg.Environment), cfg.WorkingDirectory, TimeSpan.FromSeconds(90),
                    ct, prompt).ConfigureAwait(false);
                if (output is null) return new TurnResult { IsError = true, Text = "Could not start Codex CLI." };
                if (output.TimedOut) return new TurnResult { IsError = true, Text = "Codex timed out after 90 seconds. Check your connection and try again." };
                var result = Decode(output);
                if (result.IsError && !session.OmitEffort && result.Text is { } error &&
                    error.Contains("effort", StringComparison.OrdinalIgnoreCase) &&
                    error.Contains("not supported", StringComparison.OrdinalIgnoreCase))
                {
                    session.OmitEffort = true;
                    continue;
                }
                return result with { DurationMs = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds };
            }
        }
        finally
        {
            if (imagePath is not null)
            {
                try { File.Delete(imagePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static TurnResult Decode(ClaudeProcessOutput output)
    {
        bool complete = false, failed = false;
        string? response = null, error = null, thread = null;
        int? input = null, cached = null, generated = null;
        using var lines = new StringReader(output.Stdout);
        while (lines.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var ev = doc.RootElement;
            switch (String(ev, "type"))
            {
                case "thread.started": thread = String(ev, "thread_id"); break;
                case "item.completed" when ev.TryGetProperty("item", out var item):
                    if (String(item, "type") == "agent_message" && String(item, "phase") is null or "final_answer")
                        response = String(item, "text");
                    break;
                case "error": error = String(ev, "message"); break;
                case "turn.failed":
                    failed = true;
                    if (ev.TryGetProperty("error", out var value)) error = String(value, "message") ?? error;
                    break;
                case "turn.completed":
                    complete = true;
                    if (ev.TryGetProperty("usage", out var usage))
                    {
                        input = Number(usage, "input_tokens");
                        cached = Number(usage, "cached_input_tokens");
                        generated = Number(usage, "output_tokens");
                    }
                    break;
            }
        }
        if (output.Status != 0 || failed || !complete || string.IsNullOrWhiteSpace(response))
        {
            error ??= output.Stderr.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            return new TurnResult { IsError = true, Text = error?.TruncatedForDisplay(500) ?? "No complete answer from Codex. Check codex login status." };
        }
        return new TurnResult { Text = response, SessionId = thread, InputTokens = input,
            OutputTokens = generated, CacheReadTokens = cached, Subtype = "success" };

        static string? String(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static int? Number(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.TryGetInt32(out int n) ? n : null;
    }
}
