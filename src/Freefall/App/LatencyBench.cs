using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Freefall.Contracts;
using FreefallCore;

namespace Freefall.App;

internal static class LatencyBench
{
    private const string CannedScreen = """
        <screen time="12:00:00">
        app: Microsoft Edge  window: "New Tab"
        canvas: 1280x800  cursor: 640,400
        elements:
        #1 button "Back" @24,42
        #2 field "Search or enter web address" @512,42 640x32 (focused)
        #3 button "New tab" @260,12
        running apps: Microsoft Edge, File Explorer
        </screen>
        """;

    private static readonly string[] Tasks =
    {
        "search the web for the weather in Paris",
        "open Wikipedia",
        "open a new tab"
    };

    public static async Task<int> RunAsync(DebugOptions opts, string? rawModels, AppSettings settings, APIKeyStore keys)
    {
        if (opts.Problem is not null)
        {
            Console.Error.WriteLine($"error: {opts.Problem}");
            return 2;
        }

        var models = !string.IsNullOrWhiteSpace(rawModels)
            ? rawModels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : new List<string> { opts.ModelId ?? settings.Model };

        if (models.Count == 0 || models.Any(m => !AppSettings.IsSupportedModel(m)))
        {
            Console.Error.WriteLine("Benchmark models must use codex, openai/, openrouter/ or groq/.");
            return 2;
        }
        string? codexPath = null;
        if (models.Any(CodexCLI.IsCodexModel))
        {
            codexPath = await CodexCLI.ResolveAsync(settings.CodexPath);
            if (codexPath is null)
            {
                Console.Error.WriteLine("error: Codex CLI (codex) not found for Codex bench model.");
                return 1;
            }
        }

        Console.WriteLine("Freefall latency bench");
        Console.WriteLine("Each model gets a fresh, pre-warmed session (idle 3 s, as in the app), then 3 instructions.");

        int pad = Math.Clamp(models.Max(m => m.Length), 9, 40);
        Console.WriteLine($"{"model".PadRight(pad)} turn  first token  first command  turn total  commands");

        bool anyFailed = false;
        foreach (string model in models)
        {
            IClaudeSessioning session;
            if (CodexCLI.IsCodexModel(model))
            {
                session = new CodexSession(() => CodexCLI.MakeLaunchConfig(model, settings.Effort, settings.CustomInstructions, codexPath!));
            }
            else
            {
                var (cfg, err) = opts.ApiModelConfig(model, settings, keys);
                if (cfg is null)
                {
                    Console.Error.WriteLine($"{model}: {err}");
                    anyFailed = true;
                    continue;
                }
                Console.WriteLine($"# {model}: {cfg.ProviderName} at {cfg.BaseUrl}, screenshots {(cfg.SendsImages ? "on" : "off")}");
                session = new HTTPModelSession(() => cfg);
            }
            try
            {
                session.Start();
                if (session is HTTPModelSession http) await http.WarmUpAsync();
                await Task.Delay(3000);

                for (int i = 0; i < Tasks.Length; i++)
                {
                    var res = await RunSingleTurnAsync(session, Tasks[i]);
                    string nameCol = i == 0 ? model.PadRight(pad) : new string(' ', pad);
                    if (res.Error is not null)
                    {
                        Console.WriteLine($"{nameCol}  {i + 1,2}   error: {res.Error}");
                        anyFailed = true;
                        break;
                    }
                    Console.WriteLine(
                        $"{nameCol}  {i + 1,2}   {Fmt(res.FirstTokenMs),11}  {Fmt(res.FirstActionMs),13}  {Fmt(res.TurnMs),10}  {string.Join(" | ", res.Commands)}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{model}: {ex.Message}");
                anyFailed = true;
            }
            finally
            {
                session.Shutdown();
            }
        }
        return anyFailed ? 1 : 0;
    }

    private static async Task<(int? FirstTokenMs, int? FirstActionMs, int TurnMs, List<string> Commands, string? Error)>
        RunSingleTurnAsync(IClaudeSessioning session, string instruction)
    {
        var tcs = new TaskCompletionSource<(int?, int?, int, List<string>, string?)>();
        var parser = new StreamingActionParser();
        var commands = new List<string>();
        long start = Stopwatch.GetTimestamp();
        int? firstToken = null;
        int? firstAction = null;

        session.EventHandler = evt =>
        {
            switch (evt)
            {
                case ClaudeEvent.TextDelta td:
                    firstToken ??= (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    foreach (var p in parser.Feed(td.Text))
                    {
                        if (p is ParseResult.Action a)
                        {
                            firstAction ??= (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            commands.Add(a.Value.ShortDescription);
                        }
                    }
                    break;

                case ClaudeEvent.Result r:
                    foreach (var p in parser.Finish())
                    {
                        if (p is ParseResult.Action a)
                        {
                            firstAction ??= (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            commands.Add(a.Value.ShortDescription);
                        }
                    }
                    int turnMs = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    tcs.TrySetResult((firstToken, firstAction, turnMs, commands, r.TurnResult.IsError ? (r.TurnResult.Text ?? "error") : null));
                    break;
            }
        };

        session.Send(TurnMessage.Task(instruction, CannedScreen), null);
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
        cts.Token.Register(() => tcs.TrySetResult((firstToken, firstAction, 60_000, commands, "timed out after 60 s")));
        return await tcs.Task;
    }

    private static string Fmt(int? ms) => ms is null ? "—" : (ms.Value >= 1000 ? $"{ms.Value / 1000.0:F2} s" : $"{ms.Value} ms");
}
