using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

/// <summary>Runs <see cref="ClaudeSession"/> against <c>Fixtures/fake-claude.py</c>, a scripted stand-in for the CLI.</summary>
public sealed class ClaudeSessionTests : IDisposable
{
    private static readonly string FakeCli = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake-claude.py");

    private readonly string _tempDir;
    private ClaudeSession? _session;
    private readonly List<ClaudeEvent> _events = new();
    private readonly List<string?> _terminations = new();
    private ClaudeLaunchConfig? _config;

    public ClaudeSessionTests()
    {
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-tmp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _config = MakeConfig();
    }

    public void Dispose()
    {
        _session?.Shutdown();
        _session = null;
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private ClaudeLaunchConfig MakeConfig(
        string model = "fake-model",
        string? executablePath = null,
        string? systemPrompt = null) =>
        new()
        {
            ExecutablePath = executablePath ?? FakeCli,
            Model = model,
            Effort = "low",
            SystemPrompt = systemPrompt ?? SystemPrompt.Build(),
            WorkingDirectory = _tempDir,
        };

    private ClaudeSession MakeSession(bool prewarm)
    {
        var session = new ClaudeSession(
            () => _config,
            prewarmStandby: prewarm,
            standbyDelayAfterInit: TimeSpan.FromMilliseconds(30),
            standbyDelayAfterPromotion: TimeSpan.FromMilliseconds(30));
        session.EventHandler = evt => _events.Add(evt);
        session.TerminationHandler = tail => _terminations.Add(tail);
        _session = session;
        return session;
    }

    private List<TurnResult> Results() =>
        _events.OfType<ClaudeEvent.Result>().Select(r => r.TurnResult).ToList();

    private string Deltas(int afterIndex = 0) =>
        string.Concat(_events.Skip(afterIndex).OfType<ClaudeEvent.TextDelta>().Select(d => d.Text));

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    // MARK: Tests

    [Fact]
    public async Task TestSpawnAndOrderedStreaming()
    {
        var session = MakeSession(prewarm: false);
        AssertEx.False(session.IsRunning);
        session.Send("hello world", null, null);
        AssertEx.True(session.IsRunning);
        await TestAsync.WaitUntil(() => Results().Count == 1, "result");

        AssertEx.Equal("say \"hello\"\ndone", Deltas());
        var init = AssertEx.NotNull(_events.FirstOrDefault() as ClaudeEvent.Initialized, "init first");
        AssertEx.Equal("fake-model", init.Model);
        AssertEx.Equal($"fake-{AssertEx.NotNull(session.ActivePid)}", init.SessionId);

        int start = _events.FindIndex(e => e is ClaudeEvent.MessageStart);
        int firstDelta = _events.FindIndex(e => e is ClaudeEvent.TextDelta);
        int assistant = _events.FindIndex(e => e is ClaudeEvent.Assistant);
        int stop = _events.FindIndex(e => e is ClaudeEvent.MessageStop);
        int result = _events.FindIndex(e => e is ClaudeEvent.Result);
        AssertEx.True(
            0 < start && start < firstDelta && firstDelta < assistant && assistant < stop && stop < result,
            $"events arrive in order: [{string.Join(", ", _events)}]");

        AssertEx.False(Results()[0].IsError);
        AssertEx.Null(session.StandbyPid, "no standby without prewarming");
        AssertEx.Equal(0, _terminations.Count);
    }

    [Fact]
    public async Task TestMessagesStayInOrderAndImagesAndHugeLinesWork()
    {
        var session = MakeSession(prewarm: false);
        byte[] image = Enumerable.Range(0, 300_000).Select(i => (byte)(i & 0xFF)).ToArray();
        session.Send("BIG first", image, null);
        session.Send("second", null, null);
        await TestAsync.WaitUntil(() => Results().Count == 2, "two results");

        AssertEx.True(_events.Contains(new ClaudeEvent.Other("big_payload")), "a 3 MB line is decoded");
        AssertEx.Equal("say \"BIG +image\"\ndonesay \"second\"\ndone", Deltas());
    }

    [Fact]
    public async Task TestInterrupt()
    {
        var session = MakeSession(prewarm: false);
        session.Send("SLOW please", null, null);
        await TestAsync.WaitUntil(() => Deltas().Length > 0, "first delta");
        session.Interrupt();
        await TestAsync.WaitUntil(() => Results().Count == 1, "interrupted result");

        AssertEx.Equal("interrupted", Results()[0].TerminalReason);
        AssertEx.Equal("error_during_execution", Results()[0].Subtype);
        AssertEx.True(_events.Any(e => e is ClaudeEvent.ControlResponse { Success: true }));
        AssertEx.DoesNotContain("step 39", Deltas());
        AssertEx.True(session.IsRunning);
    }

    [Fact]
    public async Task TestControlRequestsAreDeclinedAutomaticallyAndForwarded()
    {
        var session = MakeSession(prewarm: false);
        session.Send("CONTROL", null, null);
        await TestAsync.WaitUntil(() => Results().Count == 1, "result");

        AssertEx.True(_events.Contains(new ClaudeEvent.ControlRequest("req-1", "can_use_tool")));
        AssertEx.Equal("say \"got error\"\ndone", Deltas());
    }

    [Fact]
    public async Task TestRestartPromotesTheWarmStandby()
    {
        var session = MakeSession(prewarm: true);
        session.Start();
        await TestAsync.WaitUntil(() => session.StandbyIsInitialized, "standby ready");

        int firstPid = AssertEx.NotNull(session.ActivePid);
        int standbyPid = AssertEx.NotNull(session.StandbyPid);
        AssertEx.NotEqual(firstPid, standbyPid);
        AssertEx.Equal(1, _events.Count(e => e is ClaudeEvent.Initialized), "the standby's events are not forwarded");

        int mark = _events.Count;
        session.Restart(null);
        AssertEx.Equal(standbyPid, session.ActivePid, "promoted instantly");
        await TestAsync.WaitUntil(() => _events.Count > mark, "re-emitted init");
        AssertEx.Equal<ClaudeEvent>(new ClaudeEvent.Initialized($"fake-{standbyPid}", "fake-model"), _events[mark]);
        await TestAsync.WaitUntil(() => !IsAlive(firstPid), "old process gone");

        session.Send("promoted", null, null);
        await TestAsync.WaitUntil(() => Results().Count == 1, "result");
        AssertEx.Equal("say \"promoted\"\ndone", Deltas(mark));

        await TestAsync.WaitUntil(() => session.StandbyPid is not null && session.StandbyPid != standbyPid, "next standby");
        AssertEx.Equal(0, _terminations.Count, "intentional restarts are not reported");
    }

    [Fact]
    public async Task TestRestartWithDifferentConfigLaunchesFresh()
    {
        var session = MakeSession(prewarm: true);
        session.Start();
        await TestAsync.WaitUntil(() => session.StandbyIsInitialized, "standby ready");
        int standbyPid = AssertEx.NotNull(session.StandbyPid);

        _config = MakeConfig(model: "other-model");
        session.Restart(null);
        AssertEx.NotEqual(standbyPid, session.ActivePid);
        await TestAsync.WaitUntil(() => !IsAlive(standbyPid), "stale standby gone");
        await TestAsync.WaitUntil(
            () => _events.Contains(new ClaudeEvent.Initialized($"fake-{session.ActivePid ?? 0}", "other-model")),
            "new init");
        AssertEx.Equal(0, _terminations.Count);
    }

    [Fact]
    public async Task TestShutdownTerminatesEverything()
    {
        var session = MakeSession(prewarm: true);
        session.Start();
        await TestAsync.WaitUntil(() => session.StandbyIsInitialized, "standby ready");
        int[] pids = { AssertEx.NotNull(session.ActivePid), AssertEx.NotNull(session.StandbyPid) };

        session.Shutdown();
        AssertEx.False(session.IsRunning);
        AssertEx.Null(session.StandbyPid);
        await TestAsync.WaitUntil(() => pids.All(pid => !IsAlive(pid)), "processes exit");
        await TestAsync.Settle(50);
        AssertEx.Equal(0, _terminations.Count, "shutdown is not reported as a crash");
    }

    [Fact]
    public async Task TestUnexpectedExitReportsStderrAndRelaunches()
    {
        var session = MakeSession(prewarm: false);
        session.Send("CRASH now", null, null);
        await TestAsync.WaitUntil(() => _terminations.Count == 1, "termination");
        AssertEx.Contains("fake crash: something went wrong", _terminations[0] ?? "");
        AssertEx.False(session.IsRunning);

        session.Send("again", null, null);
        await TestAsync.WaitUntil(() => Results().Count == 1, "result after relaunch");
        AssertEx.False(Results()[0].IsError);
    }

    [Fact]
    public void TestMissingCLI()
    {
        _config = null;
        var session = MakeSession(prewarm: false);
        var ex1 = AssertEx.Throws<ClaudeSessionException>(() => session.Send("hi", null, null));
        AssertEx.Equal(ClaudeSessionErrorKind.CliNotFound, ex1.Kind);

        AssertEx.Throws<ClaudeSessionException>(() => session.Restart(null));

        var bad = MakeConfig() with { ExecutablePath = Path.Combine(_tempDir, "nonexistent", "claude.exe") };
        var ex2 = AssertEx.Throws<ClaudeSessionException>(() => session.Restart(bad));
        AssertEx.Equal(ClaudeSessionErrorKind.LaunchFailed, ex2.Kind);

        AssertEx.False(session.IsRunning);
        session.Interrupt(); // No-op when nothing runs.
    }

    [Fact]
    public async Task TestCmdWrapperLaunchAndShutdown()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string wrapper = Path.Combine(_tempDir, "fake-claude-wrapper.cmd");
        File.WriteAllText(
            wrapper,
            $"@echo off\r\npython \"{FakeCli}\" %*\r\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        _config = MakeConfig(model: "wrapper-model", executablePath: wrapper, systemPrompt: "test prompt");
        var session = MakeSession(prewarm: false);
        session.Send("wrapped", null, null);
        await TestAsync.WaitUntil(() => Results().Count == 1, "wrapper result");

        AssertEx.Equal("say \"wrapped\"\ndone", Deltas());
        var init = AssertEx.NotNull(_events.OfType<ClaudeEvent.Initialized>().FirstOrDefault());
        AssertEx.Equal("wrapper-model", init.Model);

        int wrapperPid = AssertEx.NotNull(session.ActivePid);
        session.Shutdown();
        await TestAsync.WaitUntil(() => !IsAlive(wrapperPid), "wrapper process exit");
        await TestAsync.Settle(50);
        AssertEx.Equal(0, _terminations.Count);
    }
}
