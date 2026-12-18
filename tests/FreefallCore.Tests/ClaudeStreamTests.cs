using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace FreefallCore.Tests;

public sealed class ClaudeStreamDecoderTests
{
    // Real CLI output samples.
    public const string InitLine =
        """{"type":"system","subtype":"init","cwd":"/tmp","session_id":"6ed7f3c0-7eb0-40cf-8bf4-77ffb19644a4","tools":[],"mcp_servers":[],"model":"claude-haiku-5-5","permissionMode":"default","apiKeySource":"none"}""";

    public const string DeltaLine =
        """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"click #3\n"}}}""";

    public const string SyntheticLine =
        """{"type":"assistant","message":{"id":"x","model":"<synthetic>","role":"assistant","content":[{"type":"text","text":"Not logged in · Please run /login"}],"stop_reason":"stop_sequence"}}""";

    public const string AuthErrorResultLine =
        """{"type":"result","subtype":"success","is_error":true,"duration_ms":161,"duration_api_ms":0,"result":"Not logged in · Please run /login","stop_reason":"stop_sequence","session_id":"e","total_cost_usd":0,"usage":{"input_tokens":0,"output_tokens":0,"cache_read_input_tokens":0},"terminal_reason":"api_error"}""";

    [Fact]
    public void TestRealSamples()
    {
        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.Initialized("6ed7f3c0-7eb0-40cf-8bf4-77ffb19644a4", "claude-haiku-5-5"),
            ClaudeStreamDecoder.Decode(InitLine));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.TextDelta("click #3\n"),
            ClaudeStreamDecoder.Decode(DeltaLine));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.Assistant("Not logged in · Please run /login", IsSynthetic: true),
            ClaudeStreamDecoder.Decode(SyntheticLine));

        var resultEvent = ClaudeStreamDecoder.Decode(AuthErrorResultLine) as ClaudeEvent.Result;
        AssertEx.NotNull(resultEvent, "expected a result");
        TurnResult result = resultEvent!.TurnResult;

        AssertEx.True(result.IsError);
        AssertEx.Equal("success", result.Subtype);
        AssertEx.Equal("Not logged in · Please run /login", result.Text);
        AssertEx.Equal(161, result.DurationMs);
        AssertEx.Equal(0, result.ApiDurationMs);
        AssertEx.Equal(0.0, result.CostUSD);
        AssertEx.Equal(0, result.InputTokens);
        AssertEx.Equal(0, result.OutputTokens);
        AssertEx.Equal(0, result.CacheReadTokens);
        AssertEx.Equal("api_error", result.TerminalReason);
        AssertEx.True(result.LooksLikeAuthError);
    }

    [Fact]
    public void TestStreamEvents()
    {
        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.MessageStart(),
            ClaudeStreamDecoder.Decode("""{"type":"stream_event","event":{"type":"message_start","message":{}}}"""));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.MessageStop(),
            ClaudeStreamDecoder.Decode("""{"type":"stream_event","event":{"type":"message_stop"}}"""));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.BlockStart("thinking"),
            ClaudeStreamDecoder.Decode("""{"type":"stream_event","event":{"type":"content_block_start","index":0,"content_block":{"type":"thinking"}}}"""));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.Other("stream_event/content_block_delta"),
            ClaudeStreamDecoder.Decode("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"hm"}}}"""));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.Other("stream_event/message_delta"),
            ClaudeStreamDecoder.Decode("""{"type":"stream_event","event":{"type":"message_delta"}}"""));
    }

    [Fact]
    public void TestAssistantJoinsTextBlocksOnly()
    {
        const string line =
            """{"type":"assistant","message":{"model":"claude-haiku-5-5","content":[{"type":"thinking","thinking":"x"},{"type":"text","text":"click #1\n"},{"type":"text","text":"done"}]}}""";
        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.Assistant("click #1\ndone", IsSynthetic: false),
            ClaudeStreamDecoder.Decode(line));
    }

    [Fact]
    public void TestSuccessResultAndErrorsArray()
    {
        const string ok =
            """{"type":"result","subtype":"success","is_error":false,"duration_ms":1200,"result":"done","total_cost_usd":0.0021,"usage":{"input_tokens":12,"output_tokens":3,"cache_read_input_tokens":900},"terminal_reason":"completed"}""";
        var okEvent = AssertEx.NotNull(ClaudeStreamDecoder.Decode(ok) as ClaudeEvent.Result);
        TurnResult r = okEvent.TurnResult;
        AssertEx.False(r.IsError);
        AssertEx.ApproxEqual(0.0021, r.CostUSD ?? 0, 1e-12);
        AssertEx.Equal(900, r.CacheReadTokens);
        AssertEx.Null(r.CacheCreationTokens);
        AssertEx.Equal(915, r.ConversationTokens);
        AssertEx.False(r.LooksLikeAuthError);

        const string cached =
            """{"type":"result","subtype":"success","is_error":false,"usage":{"input_tokens":5,"output_tokens":10,"cache_read_input_tokens":100,"cache_creation_input_tokens":2000}}""";
        var cachedEvent = AssertEx.NotNull(ClaudeStreamDecoder.Decode(cached) as ClaudeEvent.Result);
        TurnResult c = cachedEvent.TurnResult;
        AssertEx.Equal(2000, c.CacheCreationTokens);
        AssertEx.Equal(2115, c.ConversationTokens);

        const string interrupted =
            """{"type":"result","subtype":"error_during_execution","errors":["aborted","by user"],"terminal_reason":"interrupted"}""";
        var intEvent = AssertEx.NotNull(ClaudeStreamDecoder.Decode(interrupted) as ClaudeEvent.Result);
        TurnResult i = intEvent.TurnResult;
        AssertEx.True(i.IsError, "is_error falls back to the error_ subtype");
        AssertEx.Equal("aborted; by user", i.Text);
        AssertEx.Equal("interrupted", i.TerminalReason);
    }

    [Fact]
    public void TestControlMessages()
    {
        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.ControlResponse("r1", true, null),
            ClaudeStreamDecoder.Decode("""{"type":"control_response","response":{"subtype":"success","request_id":"r1"}}"""));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.ControlResponse("r2", false, "nope"),
            ClaudeStreamDecoder.Decode("""{"type":"control_response","response":{"subtype":"error","request_id":"r2","error":"nope"}}"""));

        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.ControlRequest("q1", "can_use_tool"),
            ClaudeStreamDecoder.Decode("""{"type":"control_request","request_id":"q1","request":{"subtype":"can_use_tool"}}"""));
    }

    [Fact]
    public void TestJunkAndUnknownLines()
    {
        AssertEx.Null(ClaudeStreamDecoder.Decode(""));
        AssertEx.Null(ClaudeStreamDecoder.Decode("   \n"));
        AssertEx.Null(ClaudeStreamDecoder.Decode("Warning: something"));
        AssertEx.Null(ClaudeStreamDecoder.Decode("[1,2,3]"));
        AssertEx.Null(ClaudeStreamDecoder.Decode("""{"no_type":1}"""));
        AssertEx.Equal<ClaudeEvent?>(new ClaudeEvent.Other("rate_limit_event"), ClaudeStreamDecoder.Decode("""{"type":"rate_limit_event"}"""));
        AssertEx.Equal<ClaudeEvent?>(new ClaudeEvent.Other("system/status"), ClaudeStreamDecoder.Decode("""{"type":"system","subtype":"status"}"""));
    }
}

public sealed class ClaudeStreamEncoderTests
{
    private static JsonElement ParseJsonLine(string line)
    {
        AssertEx.True(line.EndsWith('\n'));
        AssertEx.Equal(1, line.Count(c => c == '\n'), "exactly one line");
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void TestTextMessage()
    {
        var obj = ParseJsonLine(ClaudeStreamEncoder.UserMessage("line one\nline \"two\""));
        AssertEx.Equal("user", obj.GetProperty("type").GetString());
        AssertEx.Equal(JsonValueKind.Null, obj.GetProperty("parent_tool_use_id").ValueKind);
        AssertEx.False(obj.TryGetProperty("priority", out _));

        var message = obj.GetProperty("message");
        AssertEx.Equal("user", message.GetProperty("role").GetString());
        var content = message.GetProperty("content");
        AssertEx.Equal(1, content.GetArrayLength());
        AssertEx.Equal("text", content[0].GetProperty("type").GetString());
        AssertEx.Equal("line one\nline \"two\"", content[0].GetProperty("text").GetString());
    }

    [Fact]
    public void TestImageGoesFirstAndPriority()
    {
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00 };
        var obj = ParseJsonLine(ClaudeStreamEncoder.UserMessage("look", jpeg, MessagePriority.Now));
        AssertEx.Equal("now", obj.GetProperty("priority").GetString());

        var content = obj.GetProperty("message").GetProperty("content");
        AssertEx.Equal(2, content.GetArrayLength());
        AssertEx.SequenceEqual(
            new[] { "image", "text" },
            new[] { content[0].GetProperty("type").GetString(), content[1].GetProperty("type").GetString() });

        var source = content[0].GetProperty("source");
        AssertEx.Equal("base64", source.GetProperty("type").GetString());
        AssertEx.Equal("image/jpeg", source.GetProperty("media_type").GetString());
        AssertEx.Equal(Convert.ToBase64String(jpeg), source.GetProperty("data").GetString());
    }

    [Fact]
    public void TestControlLines()
    {
        var interrupt = ParseJsonLine(ClaudeStreamEncoder.Interrupt("abc"));
        AssertEx.Equal("control_request", interrupt.GetProperty("type").GetString());
        AssertEx.Equal("abc", interrupt.GetProperty("request_id").GetString());
        AssertEx.Equal("interrupt", interrupt.GetProperty("request").GetProperty("subtype").GetString());

        var declined = ParseJsonLine(ClaudeStreamEncoder.ControlError("q1", "no tools"));
        AssertEx.Equal("control_response", declined.GetProperty("type").GetString());
        var response = declined.GetProperty("response");
        AssertEx.Equal("error", response.GetProperty("subtype").GetString());
        AssertEx.Equal("q1", response.GetProperty("request_id").GetString());
        AssertEx.Equal("no tools", response.GetProperty("error").GetString());
    }

    [Fact]
    public void TestRoundTripThroughDecoderForControlResponse()
    {
        string line = ClaudeStreamEncoder.ControlError("q9", "x");
        AssertEx.Equal<ClaudeEvent?>(
            new ClaudeEvent.ControlResponse("q9", false, "x"),
            ClaudeStreamDecoder.Decode(line));
    }
}

public sealed class ClaudeLaunchConfigTests
{
    [Fact]
    public void TestArguments()
    {
        var config = new ClaudeLaunchConfig
        {
            ExecutablePath = "/x/claude",
            Model = "haiku",
            Effort = "low",
            SystemPrompt = "PROMPT",
            WorkingDirectory = "/tmp",
            ExtraArguments = new[] { "--debug" },
        };

        var args = config.Arguments().ToList();
        string? ValueAfter(string flag)
        {
            int idx = args.IndexOf(flag);
            return idx >= 0 && idx + 1 < args.Count ? args[idx + 1] : null;
        }

        AssertEx.Equal("-p", args[0]);
        AssertEx.Equal("stream-json", ValueAfter("--input-format"));
        AssertEx.Equal("stream-json", ValueAfter("--output-format"));
        AssertEx.True(args.Contains("--include-partial-messages"));
        AssertEx.True(args.Contains("--verbose"));
        AssertEx.Equal("haiku", ValueAfter("--model"));
        AssertEx.Equal("low", ValueAfter("--effort"));
        AssertEx.Equal("", ValueAfter("--tools"));
        AssertEx.Equal("PROMPT", ValueAfter("--system-prompt"));
        AssertEx.True(args.Contains("--no-session-persistence"));
        AssertEx.Equal("--debug", args[^1]);
    }

    [Fact]
    public void TestSanitizedEnvironment()
    {
        var baseInput = new Dictionary<string, string>
        {
            ["HOME"] = OperatingSystem.IsWindows() ? @"C:\Users\me" : "/Users/me",
            ["PATH"] = OperatingSystem.IsWindows() ? @"C:\Windows\System32;C:\bin" : "/usr/bin:/bin",
            ["CLAUDECODE"] = "1",
            ["CLAUDE_CODE_ENTRYPOINT"] = "cli",
            ["CLAUDE_AGENT_SDK_VERSION"] = "1",
            ["CLAUDE_EFFORT"] = "max",
            ["ANTHROPIC_API_KEY"] = "k",
            ["LANG"] = "en_US.UTF-8",
        };
        if (OperatingSystem.IsWindows())
        {
            baseInput["USERPROFILE"] = @"C:\Users\me";
            baseInput["LOCALAPPDATA"] = @"C:\Users\me\AppData\Local";
            baseInput["APPDATA"] = @"C:\Users\me\AppData\Roaming";
        }

        var env = ClaudeCLI.SanitizedEnvironment(baseInput);
        AssertEx.False(env.ContainsKey("CLAUDECODE"));
        AssertEx.False(env.ContainsKey("CLAUDE_CODE_ENTRYPOINT"));
        AssertEx.False(env.ContainsKey("CLAUDE_AGENT_SDK_VERSION"));
        AssertEx.False(env.ContainsKey("CLAUDE_EFFORT"));
        AssertEx.Equal("k", env["ANTHROPIC_API_KEY"]);
        AssertEx.Equal("en_US.UTF-8", env["LANG"]);

        // A parent session's own variables go; the user's provider and credentials stay.
        var provider = ClaudeCLI.SanitizedEnvironment(new Dictionary<string, string>
        {
            ["CLAUDE_CODE_SESSION_ID"] = "s",
            ["CLAUDE_CODE_SSE_PORT"] = "1234",
            ["CLAUDE_CODE_USE_BEDROCK"] = "1",
            ["CLAUDE_CODE_USE_VERTEX"] = "1",
            ["CLAUDE_CODE_SKIP_BEDROCK_AUTH"] = "1",
            ["CLAUDE_CODE_OAUTH_TOKEN"] = "t",
            ["CLAUDE_CODE_CLIENT_CERT"] = "/c.pem",
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
            ["AWS_REGION"] = "us-east-1",
        });

        AssertEx.False(provider.ContainsKey("CLAUDE_CODE_SESSION_ID"));
        AssertEx.False(provider.ContainsKey("CLAUDE_CODE_SSE_PORT"));
        foreach (string key in new[]
                 {
                     "CLAUDE_CODE_USE_BEDROCK",
                     "CLAUDE_CODE_USE_VERTEX",
                     "CLAUDE_CODE_SKIP_BEDROCK_AUTH",
                     "CLAUDE_CODE_OAUTH_TOKEN",
                     "CLAUDE_CODE_CLIENT_CERT",
                     "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC",
                     "AWS_REGION",
                 })
        {
            AssertEx.True(provider.ContainsKey(key), $"Expected {key} to be preserved");
        }

        if (OperatingSystem.IsWindows())
        {
            AssertEx.Equal(
                @"C:\Users\me\.local\bin;C:\Users\me\.claude\local;C:\Users\me\AppData\Local\Programs\claude;C:\Users\me\AppData\Roaming\npm;C:\Users\me\.bun\bin;C:\Windows\System32;C:\bin",
                env["PATH"]);

            // No duplicates when PATH already has them (including case-insensitive matches).
            var again = ClaudeCLI.SanitizedEnvironment(new Dictionary<string, string>
            {
                ["USERPROFILE"] = @"C:\h",
                ["LOCALAPPDATA"] = @"C:\h\AppData\Local",
                ["APPDATA"] = @"C:\h\AppData\Roaming",
                ["PATH"] = @"c:\h\AppData\Roaming\npm;C:\bin",
            });
            AssertEx.Equal(
                @"C:\h\.local\bin;C:\h\.claude\local;C:\h\AppData\Local\Programs\claude;C:\h\.bun\bin;c:\h\AppData\Roaming\npm;C:\bin",
                again["PATH"]);
        }
        else
        {
            AssertEx.Equal(
                "/Users/me/.local/bin:/Users/me/.claude/local:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin",
                env["PATH"]);

            var again = ClaudeCLI.SanitizedEnvironment(new Dictionary<string, string>
            {
                ["HOME"] = "/h",
                ["PATH"] = "/opt/homebrew/bin:/usr/bin",
            });
            AssertEx.Equal(
                "/h/.local/bin:/h/.claude/local:/usr/local/bin:/opt/homebrew/bin:/usr/bin",
                again["PATH"]);
        }
    }

    [Fact]
    public void TestSystemPromptAndTurnMessages()
    {
        string normalizedBase = SystemPrompt.Base.Replace("\r\n", "\n");
        AssertEx.Equal(normalizedBase, SystemPrompt.Build());
        AssertEx.Equal(normalizedBase, SystemPrompt.Build("  \n "));
        AssertEx.True(SystemPrompt.Build("Be brief").EndsWith("# The user's preferences\nBe brief", StringComparison.Ordinal));
        AssertEx.Equal("<screen/>\n\n<user>go</user>", TurnMessage.Task("go", "<screen/>"));

        string steer = TurnMessage.Steer("stop", "<s/>");
        AssertEx.Contains("New instruction while you were working", steer);
        AssertEx.True(steer.EndsWith("\n<user>stop</user>", StringComparison.Ordinal));

        AssertEx.Contains("inside <user> tags", SystemPrompt.Base);
        AssertEx.Contains("key shift+enter", SystemPrompt.Base);
        AssertEx.True(TurnMessage.Continuation("<s/>").StartsWith("<s/>\n\nContinue the task.", StringComparison.Ordinal));

        string reminder = TurnMessage.FormatReminder("<s/>", new[] { "a", "b", "c", "d" });
        AssertEx.Contains("(a; b; c)", reminder);
        AssertEx.DoesNotContain("d)", reminder);
    }
}

public sealed class ClaudeLineSplitterTests
{
    private static IReadOnlyList<string> Feed(ClaudeLineSplitter splitter, string s) =>
        splitter.Append(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void TestSplitsAcrossChunksAndStripsCR()
    {
        var splitter = new ClaudeLineSplitter();
        AssertEx.SequenceEqual(new[] { "{\"a\":1}" }, Feed(splitter, "{\"a\":1}\n{\"b\""));
        AssertEx.SequenceEqual(new[] { "{\"b\":2}" }, Feed(splitter, ":2}\r\n\n"));
        AssertEx.SequenceEqual(Array.Empty<string>(), Feed(splitter, "tail"));
        AssertEx.Equal("tail", splitter.Finish());
        AssertEx.Null(splitter.Finish());
    }

    [Fact]
    public void TestMultiByteCharactersSplitAcrossChunks()
    {
        var splitter = new ClaudeLineSplitter();
        byte[] bytes = Encoding.UTF8.GetBytes("héllo · wörld\n");
        var lines = new List<string>();
        for (int i = 0; i < bytes.Length; i++)
        {
            lines.AddRange(splitter.Append(bytes.AsSpan(i, 1)));
        }
        AssertEx.SequenceEqual(new[] { "héllo · wörld" }, lines);
    }

    [Fact]
    public void TestLargeLineInManySmallChunks()
    {
        var splitter = new ClaudeLineSplitter();
        string big = new('x', 3 * 1024 * 1024);
        byte[] data = Encoding.UTF8.GetBytes(big + "\nnext\n");
        var lines = new List<string>();
        int i = 0;
        while (i < data.Length)
        {
            int end = Math.Min(i + 4096, data.Length);
            lines.AddRange(splitter.Append(data.AsSpan(i, end - i)));
            i = end;
        }
        AssertEx.Equal(2, lines.Count);
        AssertEx.Equal(Encoding.UTF8.GetByteCount(big), Encoding.UTF8.GetByteCount(lines[0]));
        AssertEx.Equal("next", lines[1]);
    }

    [Fact]
    public void TestStderrTailBoundsCapacityAndLineLength()
    {
        var tail = new ClaudeStderrTail(capacity: 3);
        AssertEx.Null(tail.Text);

        tail.Append("line1\nline2\r\n\nline3\nline4\n");
        AssertEx.Equal("line2\nline3\nline4", tail.Text);

        string longText = new('a', ClaudeStderrTail.MaxLineLength + 50);
        tail.Append(longText);
        AssertEx.Equal($"line3\nline4\n{new string('a', ClaudeStderrTail.MaxLineLength)}", tail.Text);
    }
}
