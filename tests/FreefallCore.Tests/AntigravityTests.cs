using System.Text.Json;

namespace FreefallCore.Tests;

public sealed class AntigravityTests
{
    private static string Fake => Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake-agy.py");

    [Fact]
    public void ModelNamesAndCredentialIsolation()
    {
        AssertEx.Equal("", AntigravityCLI.ParseModelId("agy/default"));
        AssertEx.Equal("", AntigravityCLI.ParseModelId(" AGY "));
        AssertEx.Equal("test-low", AntigravityCLI.ParseModelId("agy/test-low"));
        AssertEx.Null(AntigravityCLI.ParseModelId("codex/test-low"));
        AssertEx.Null(AntigravityCLI.Locate(Fake + ".missing"));
        var source = new Dictionary<string, string>();
        foreach (string key in new[] { "OPENAI_API_KEY", "FREEFALL_GROQ_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY",
                     "GOOGLE_APPLICATION_CREDENTIALS", "ANTIGRAVITY_API_KEY", "AGY_API_KEY", "GROQ_API_KEY" })
            source[key] = "test";
        var clean = AntigravityCLI.LoginEnvironment(source);
        foreach (var key in source.Keys) AssertEx.False(clean.ContainsKey(key));
    }

    [Fact]
    public async Task AccountCheckAndLiveModelCatalog()
    {
        var status = await AntigravityCLI.StatusAsync(Fake);
        AssertEx.True(status.CanLaunch);
        AssertEx.DoesNotContain("secret@", status.Detail ?? "");
        AssertEx.Equal($"test-low{Environment.NewLine}test-high", await AntigravityCLI.AvailableModelsAsync(Fake));
        AssertEx.Contains("Connected", await AntigravityCLI.TestConnectionAsync(Fake, "agy"));
        var before = Environment.GetEnvironmentVariable("FAKE_AGY_SIGNED_OUT");
        try
        {
            Environment.SetEnvironmentVariable("FAKE_AGY_SIGNED_OUT", "1");
            var signedOut = await AntigravityCLI.StatusAsync(Fake);
            AssertEx.False(signedOut.CanLaunch);
            AssertEx.Contains("agy login", signedOut.Detail ?? "");
        }
        finally { Environment.SetEnvironmentVariable("FAKE_AGY_SIGNED_OUT", before); }
    }

    [Fact]
    public void IncompleteOrFailedResultsCannotTriggerActions()
    {
        foreach (var reason in new[] { "cancelled", "max_tokens", "refusal", "error", "" })
        {
            var data = JsonSerializer.SerializeToElement(new { stopReason = reason });
            var result = AntigravitySession.Decode(data, "click #42", "sid");
            AssertEx.True(result.IsError);
            AssertEx.DoesNotContain("click", result.Text ?? "");
        }
        var end = JsonSerializer.SerializeToElement(new { stopReason = "end_turn" });
        AssertEx.True(AntigravitySession.Decode(end, " ", "sid").IsError);
    }

    [Fact]
    public async Task FailedRpcAndToolRequestsDiscardAllBufferedActions()
    {
        using var session = new AntigravitySession(() => AntigravityCLI.MakeLaunchConfig("agy", "", Fake));
        var results = System.Threading.Channels.Channel.CreateUnbounded<TurnResult>();
        int commands = 0;
        session.EventHandler = ev =>
        {
            if (ev is ClaudeEvent.TextDelta) commands++;
            if (ev is ClaudeEvent.Result r) results.Writer.TryWrite(r.TurnResult);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (string kind in new[] { "ERROR_TEST", "PERMISSION_TEST", "TOOL_TEST" })
        {
            session.Send(kind, null);
            var result = await results.Reader.ReadAsync(timeout.Token);
            AssertEx.True(result.IsError);
            AssertEx.Equal(0, commands);
        }
    }

    [Fact]
    public async Task NoImageCapabilityReturnsAnActionableError()
    {
        var previous = Environment.GetEnvironmentVariable("FAKE_AGY_NO_IMAGE");
        try
        {
            Environment.SetEnvironmentVariable("FAKE_AGY_NO_IMAGE", "1");
            using var session = new AntigravitySession(() => AntigravityCLI.MakeLaunchConfig("agy", "", Fake));
            var completion = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.EventHandler = ev =>
            {
                if (ev is ClaudeEvent.Result r) completion.TrySetResult(r.TurnResult);
            };
            session.Send("IMAGE_TEST", [1, 2, 3]);
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(12));
            AssertEx.True(result.IsError);
            AssertEx.Contains("Screenshots", result.Text ?? "");
        }
        finally { Environment.SetEnvironmentVariable("FAKE_AGY_NO_IMAGE", previous); }
    }

    [Fact]
    public async Task ReusesSessionDeliversOnlyFinalAnswersAndResetsOnFailure()
    {
        using var session = new AntigravitySession(() => AntigravityCLI.MakeLaunchConfig("agy/test-low", "", Fake));
        var replies = new List<string>();
        var results = System.Threading.Channels.Channel.CreateUnbounded<TurnResult>();
        session.EventHandler = ev =>
        {
            if (ev is ClaudeEvent.TextDelta delta) replies.Add(delta.Text);
            if (ev is ClaudeEvent.Result r) results.Writer.TryWrite(r.TurnResult);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        session.Send("<user>first\n\u2603 IMAGE_TEST</user>", [1, 2, 3]);
        session.Send("second", null);
        var first = await results.Reader.ReadAsync(timeout.Token);
        var next = await results.Reader.ReadAsync(timeout.Token);
        AssertEx.False(first.IsError, first.Text);
        AssertEx.Equal(15, first.InputTokens);
        AssertEx.Equal(first.SessionId, next.SessionId);
        AssertEx.Equal(2, replies.Count);
        AssertEx.Equal("say \"test-low-1\"\ndone\n", replies[0]);
        AssertEx.Equal("say \"test-low-2\"\ndone\n", replies[1]);
        session.Send("<user>new IMAGE_TEST</user>", [1, 2, 3]);
        var third = await results.Reader.ReadAsync(timeout.Token);
        AssertEx.Equal(first.SessionId, third.SessionId);
        AssertEx.Contains("test-low-3", third.Text ?? "");
        session.Send("FAIL_TEST", null);
        AssertEx.True((await results.Reader.ReadAsync(timeout.Token)).IsError);
        AssertEx.Equal(3, replies.Count);
        session.Send("retry", null);
        var retry = await results.Reader.ReadAsync(timeout.Token);
        AssertEx.Contains("test-low-1", retry.Text ?? "");
    }

    [Fact]
    public async Task InterruptUnblocksAnUnresponsiveProcessAndAllowsRetry()
    {
        var dir = Directory.CreateTempSubdirectory("freefall-agy-");
        try
        {
            using var session = new AntigravitySession(() => AntigravityCLI.MakeLaunchConfig("agy", "", Fake, dir.FullName));
            var results = System.Threading.Channels.Channel.CreateUnbounded<TurnResult>();
            session.EventHandler = ev =>
            {
                if (ev is ClaudeEvent.Result r) results.Writer.TryWrite(r.TurnResult);
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            session.Send("STALL_TEST", null);
            while (!File.Exists(Path.Combine(dir.FullName, "waiting"))) await Task.Delay(30, timeout.Token);
            session.Interrupt();
            AssertEx.Equal("interrupted", (await results.Reader.ReadAsync(timeout.Token)).Subtype);
            session.Send("retry", null);
            AssertEx.Contains("default-1", (await results.Reader.ReadAsync(timeout.Token)).Text ?? "");
        }
        finally { dir.Delete(recursive: true); }
    }
}
