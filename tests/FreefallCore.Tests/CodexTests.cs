using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

public sealed class CodexTests
{
    private static string FakeCodexPath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake-codex.py");

    private static string TempWorkspace()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "codex-test-ws-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void ParseModelIdAndLaunchConfig()
    {
        AssertEx.Null(CodexCLI.ParseModelId(null));
        AssertEx.Null(CodexCLI.ParseModelId(""));
        AssertEx.Null(CodexCLI.ParseModelId("haiku"));
        AssertEx.Null(CodexCLI.ParseModelId("gemini/gemini-2.5-pro"));

        var def = CodexCLI.ParseModelId("codex");
        AssertEx.True(def is not null && def.Value.IsCodex && def.Value.Submodel == "");

        var def2 = CodexCLI.ParseModelId("codex/default");
        AssertEx.True(def2 is not null && def2.Value.IsCodex && def2.Value.Submodel == "");

        var custom = CodexCLI.ParseModelId("codex/gpt-6.1-terra");
        AssertEx.True(custom is not null && custom.Value.IsCodex && custom.Value.Submodel == "gpt-6.1-terra");

        string ws = TempWorkspace();
        try
        {
            var cfg = CodexCLI.MakeLaunchConfig("codex/gpt-6.1-terra", "HIGH", "Prefer Edge", FakeCodexPath, ws);
            AssertEx.Equal("gpt-6.1-terra", cfg.Model);
            AssertEx.Equal("high", cfg.Effort);
            AssertEx.Contains("Prefer Edge", cfg.SystemPrompt);
            AssertEx.Equal(ws, cfg.WorkingDirectory);

            var invalidEffortCfg = CodexCLI.MakeLaunchConfig("codex", "banana", "", FakeCodexPath, ws);
            AssertEx.Equal("", invalidEffortCfg.Model);
            AssertEx.Equal("low", invalidEffortCfg.Effort);
        }
        finally { TryDeleteDir(ws); }
    }

    [Fact]
    public async Task StatusAsyncUsesOverrideAndDetectsMissing()
    {
        var okStatus = await CodexCLI.StatusAsync(FakeCodexPath);
        AssertEx.True(okStatus.IsInstalled);
        AssertEx.True(okStatus.CanLaunch);
        AssertEx.True(okStatus.LoggedIn);
        AssertEx.Contains("1.1.12-fake", okStatus.Version ?? "");

        string missingPath = Path.Combine(AppContext.BaseDirectory, "nonexistent-codex-xyz.exe");
        string? prev = Environment.GetEnvironmentVariable("FREEFALL_CODEX_PATH");
        try
        {
            Environment.SetEnvironmentVariable("FREEFALL_CODEX_PATH", FakeCodexPath);
            AssertEx.Null(CodexCLI.Locate(missingPath), "An explicit missing path must not silently switch executables.");
            AssertEx.Equal(FakeCodexPath, CodexCLI.Locate());
        }
        finally
        {
            Environment.SetEnvironmentVariable("FREEFALL_CODEX_PATH", prev);
        }
    }

    [Fact]
    public void OnlyCompletedFinalAssistantMessageIsActionable()
    {
        const string sequence = """
            {"type":"thread.started","thread_id":"c-99"}
            {"type":"item.completed","item":{"type":"command_execution","text":"click #1"}}
            {"type":"item.completed","item":{"type":"agent_message","phase":"commentary","text":"click #2"}}
            {"type":"item.completed","item":{"type":"agent_message","phase":"final_answer","text":"say \"ok\"\ndone"}}
            {"type":"turn.completed","usage":{"input_tokens":50,"cached_input_tokens":10,"output_tokens":7}}
            """;
        var result = CodexSession.Decode(new ClaudeProcessOutput(0, sequence, "", false));
        AssertEx.Equal("say \"ok\"\ndone", result.Text);
        AssertEx.Equal("c-99", result.SessionId);
        AssertEx.Equal(50, result.InputTokens);
        AssertEx.Equal(7, result.OutputTokens);
        AssertEx.Equal(10, result.CacheReadTokens);
        AssertEx.True(CodexSession.Decode(new ClaudeProcessOutput(1, sequence, "failed", false)).IsError);
    }

    [Fact]
    public void ToolResultsAndIncompleteTurnsAreIgnored()
    {
        foreach (string output in new[]
        {
            """{"type":"item.completed","item":{"type":"agent_message","text":"click #1"}}""",
            """{"type":"item.completed","item":{"type":"command_execution","text":"click #1"}}""" + "\n" +
            """{"type":"turn.completed"}""",
            """{"type":"item.completed","item":{"type":"agent_message","phase":"commentary","text":"click #1"}}""" + "\n" +
            """{"type":"turn.completed"}"""
        })
            AssertEx.True(CodexSession.Decode(new ClaudeProcessOutput(0, output, "", false)).IsError);
    }

    [Fact]
    public async Task ConnectionCheckUsesARealSessionWithoutDesktop()
    {
        AssertEx.Contains("Connected", await CodexCLI.TestConnectionAsync(FakeCodexPath, "codex", "low"));
        AssertEx.Equal("visible", await CodexCLI.AvailableModelsAsync(FakeCodexPath));
    }

    [Fact]
    public async Task SessionChainsConversationsSavesAndCleansScreenshotAndResetsOnRestart()
    {
        string ws = TempWorkspace();
        try
        {
            var events = new List<ClaudeEvent>();
            var tcs = new TaskCompletionSource<TurnResult>();

            using var session = new CodexSession(() =>
                CodexCLI.MakeLaunchConfig("codex/gpt-6.1-terra", "medium", "CustomRule", FakeCodexPath, ws));
            session.EventHandler = ev =>
            {
                events.Add(ev);
                if (ev is ClaudeEvent.Result tc) tcs.TrySetResult(tc.TurnResult);
            };

            session.Start();
            AssertEx.True(session.IsRunning);

            // Turn 1 with screenshot JPEG -> sends system prompt, saves screen.jpg, omits --conversation, cleans up screen.jpg
            session.Send("ECHO_META turn1", new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            var r1 = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertEx.False(r1.IsError);
            AssertEx.Contains("conv=none|sys=True|model=gpt-6.1-terra|effort=medium|shot=True", r1.Text ?? "");
            AssertEx.Equal("conv-codex-1001", r1.SessionId);
            AssertEx.False(Directory.EnumerateFiles(ws, "*.jpg").Any(), "Screenshot must be cleaned up after turn.");

            // Turn 2 receives local history and a fresh system prompt
            tcs = new TaskCompletionSource<TurnResult>();
            session.Send("ECHO_META turn2", null);
            var r2 = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertEx.False(r2.IsError);
            AssertEx.Contains("conv=history|sys=True|model=gpt-6.1-terra|effort=medium|shot=False", r2.Text ?? "");

            // Restart resets conversation ID
            session.Restart();
            tcs = new TaskCompletionSource<TurnResult>();
            session.Send("ECHO_META turn3", null);
            var r3 = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertEx.Contains("conv=none|sys=True", r3.Text ?? "");
        }
        finally { TryDeleteDir(ws); }
    }

    [Fact]
    public async Task SessionHandlesErrorResultCrashAndPriorityInterrupt()
    {
        string ws = TempWorkspace();
        try
        {
            var tcs = new TaskCompletionSource<TurnResult>();
            using var session = new CodexSession(() =>
                CodexCLI.MakeLaunchConfig("codex", "low", "", FakeCodexPath, ws));
            session.EventHandler = ev =>
            {
                if (ev is ClaudeEvent.Result tc) tcs.TrySetResult(tc.TurnResult);
            };

            session.Start();

            // JSON error result
            session.Send("ERROR_EVENT", null);
            var errRes = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertEx.True(errRes.IsError);
            AssertEx.Contains("Mock backend quota exceeded", errRes.Text ?? "");

            // Non-zero crash without result JSON
            tcs = new TaskCompletionSource<TurnResult>();
            session.Send("CRASH", null);
            var crashRes = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertEx.True(crashRes.IsError);
            AssertEx.Contains("fatal mock codex crash", crashRes.Text ?? "");

            // Priority.Now interrupts slow turn promptly
            var allResults = new List<TurnResult>();
            var doneTcs = new TaskCompletionSource();
            session.EventHandler = ev =>
            {
                if (ev is ClaudeEvent.Result tc)
                {
                    allResults.Add(tc.TurnResult);
                    if (!tc.TurnResult.IsError) doneTcs.TrySetResult();
                }
            };
            var sw = Stopwatch.StartNew();
            session.Send("SLOW", null);
            await Task.Delay(250);
            session.Send("fast steer", null, MessagePriority.Now);
            await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertEx.True(sw.ElapsedMilliseconds < 4000, $"Expected fast interrupt, took {sw.ElapsedMilliseconds}ms");
            AssertEx.True(allResults.Count >= 2);
            AssertEx.True(allResults[0].IsError);
            AssertEx.False(allResults[^1].IsError);
        }
        finally { TryDeleteDir(ws); }
    }

    [Fact]
    public async Task SessionRetriesAutomaticallyWithoutEffortWhenModelRejectsEffort()
    {
        string ws = TempWorkspace();
        try
        {
            var tcs = new TaskCompletionSource<TurnResult>();
            using var session = new CodexSession(() =>
                CodexCLI.MakeLaunchConfig("codex", "high", "", FakeCodexPath, ws));
            session.EventHandler = ev =>
            {
                if (ev is ClaudeEvent.Result tc) tcs.TrySetResult(tc.TurnResult);
            };

            session.Start();
            session.Send("RETRY_EFFORT turn1", null);
            var r1 = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssertEx.False(r1.IsError, $"Expected automatic retry without --effort, got error: {r1.Text}");
            AssertEx.Contains("effort=none", (r1.Text ?? "").Replace("effort=|", "effort=none|"));
        }
        finally { TryDeleteDir(ws); }
    }

    [Fact]
    public void LoginEnvironmentDoesNotForwardApiCredentials()
    {
        var env = CodexCLI.LoginEnvironment(new Dictionary<string,string>
        {
            ["CODEX_API_KEY"] = "fake", ["OPENAI_API_KEY"] = "fake", ["FREEFALL_GROQ_API_KEY"] = "fake"
        });
        AssertEx.False(env.Keys.Any(key => key.EndsWith("API_KEY")));
    }

    [Fact]
    public async Task AgentControllerRunsMultiStepTaskWithCodexSession()
    {
        string ws = TempWorkspace();
        try
        {
            using var session = new CodexSession(() =>
                CodexCLI.MakeLaunchConfig("codex", "low", "", FakeCodexPath, ws));
            var perception = new MockPerception();
            var executor = new MockExecutor();
            var ui = new MockUI();
            var settings = new AgentSettings { Model = "codex", SettleDelayMs = 0 };

            var controller = new AgentController(session, perception, executor, ui, () => settings)
            {
                LocateCliAsync = _ => Task.FromResult(true)
            };

            controller.Submit("AGENT_STEP1 test task", InputSource.Typed);

            long started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started).TotalSeconds < 10)
            {
                if (!controller.Phase.IsBusy && ui.Said.Count > 0) break;
                await Task.Delay(20);
            }

            AssertEx.False(controller.Phase.IsBusy, $"Phase stayed {controller.Phase}");
            AssertEx.True(executor.Performed.Count >= 1);
            AssertEx.Contains("Click #1", executor.Performed[0].ShortDescription);
            AssertEx.True(ui.Said.Contains("Clicked it"));
        }
        finally { TryDeleteDir(ws); }
    }
}
