using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

// MARK: - Parsing (pure)

public sealed class HTTPModelStreamParsingTests
{
    private static List<HTTPStreamEvent> DecodeSse(IEnumerable<byte[]> chunks)
    {
        var splitter = new HTTPLineSplitter();
        var parser = new SSEParser();
        var events = new List<HTTPStreamEvent>();
        foreach (byte[] chunk in chunks)
        {
            foreach (string line in splitter.Push(chunk))
            {
                if (parser.Feed(line) is { } message)
                    events.AddRange(AnthropicStreamDecoder.Decode(message));
            }
        }
        if (splitter.Finish() is { } rem && parser.Feed(rem) is { } lastMsg)
            events.AddRange(AnthropicStreamDecoder.Decode(lastMsg));
        if (parser.Finish() is { } tail)
            events.AddRange(AnthropicStreamDecoder.Decode(tail));
        return events;
    }

    private static string Texts(IEnumerable<HTTPStreamEvent> events) =>
        string.Concat(events.OfType<HTTPStreamEvent.Text>().Select(t => t.Value));

    [Fact]
    public void TestSSEAcrossArbitraryChunkBoundaries()
    {
        string body = SSE.Start(input: 321, cacheRead: 300) + ": keep-alive\n\n" + SSE.Ping + SSE.Thinking("secret plan")
            + SSE.TextBlockStart(1) + SSE.Text("click #3\n", index: 1) + SSE.Text("type \"café ✓ 日本🙂\"\n", index: 1)
            + SSE.Text("done", index: 1) + SSE.BlockStop(1) + SSE.End(output: 17);

        var expected = DecodeSse(new[] { Encoding.UTF8.GetBytes(body) });
        AssertEx.Equal("click #3\ntype \"café ✓ 日本🙂\"\ndone", Texts(expected));
        AssertEx.Equal((HTTPStreamEvent)HTTPStreamEvent.StartedInstance, expected.First());
        AssertEx.Equal((HTTPStreamEvent)HTTPStreamEvent.FinishedInstance, expected.Last());
        AssertEx.True(expected.Contains(new HTTPStreamEvent.Usage(new HTTPUsage(input: 321, output: 1, cacheRead: 300))));
        AssertEx.True(expected.Contains(new HTTPStreamEvent.Usage(new HTTPUsage(output: 17))));
        AssertEx.True(expected.Contains(new HTTPStreamEvent.StopReason("end_turn")));
        AssertEx.DoesNotContain("secret", Texts(expected));

        string crlf = body.Replace("\n", "\r\n", StringComparison.Ordinal);
        foreach (string variant in new[] { body, crlf })
        {
            byte[] data = Encoding.UTF8.GetBytes(variant);
            var rng = new SplitMix64(42);
            for (int iter = 0; iter < 60; iter++)
            {
                var chunks = new List<byte[]>();
                int offset = 0;
                while (offset < data.Length)
                {
                    int size = rng.NextInt(1, 19);
                    int len = Math.Min(size, data.Length - offset);
                    var slice = new byte[len];
                    Buffer.BlockCopy(data, offset, slice, 0, len);
                    chunks.Add(slice);
                    offset += len;
                }
                AssertEx.SequenceEqual(expected, DecodeSse(chunks));
            }

            // One byte at a time (splits every multi-byte character).
            var singleBytes = data.Select(b => new[] { b }).ToList();
            AssertEx.SequenceEqual(expected, DecodeSse(singleBytes));
        }
    }

    [Fact]
    public void TestSSEFieldRules()
    {
        var parser = new SSEParser();
        AssertEx.Null(parser.Feed(": comment"));
        AssertEx.Null(parser.Feed("event: a"));
        AssertEx.Null(parser.Feed("data:one"));
        AssertEx.Null(parser.Feed("data: two"));
        AssertEx.Null(parser.Feed("id: 7"));
        AssertEx.Null(parser.Feed("retry: 100"));
        AssertEx.Equal(new SSEParser.Message("a", "one\ntwo"), parser.Feed(""));
        AssertEx.Null(parser.Feed(""));
        AssertEx.Null(parser.Feed("data: x"));
        AssertEx.Equal(new SSEParser.Message(null, "x"), parser.Feed("event: b"));
        AssertEx.Null(parser.Feed("data: y"));
        AssertEx.Equal(new SSEParser.Message("b", "y"), parser.Finish());
        AssertEx.Null(parser.Finish());

        var splitter = new HTTPLineSplitter();
        AssertEx.SequenceEqual(new[] { "a", "" }, splitter.Push(Encoding.UTF8.GetBytes("a\r\n\nb")));
        AssertEx.Equal("b", splitter.Finish());
        AssertEx.Null(splitter.Finish());
    }

    [Fact]
    public void TestAnthropicDecoderIgnoresNonTextDeltasAndThrowsOnErrorEvents()
    {
        static List<HTTPStreamEvent> Decode(string json, string? ev = null) =>
            AnthropicStreamDecoder.Decode(new SSEParser.Message(ev, json));

        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), Decode("""{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hmm"}}"""));
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), Decode("""{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"x"}}"""));
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), Decode("""{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{"}}"""));
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), Decode("""{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}"""));
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), Decode("""{"type":"ping"}"""));
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), Decode("[DONE]"));
        AssertEx.SequenceEqual(new HTTPStreamEvent[] { new HTTPStreamEvent.Text("hi") }, Decode("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"hi"}}"""));

        var apiErr = AssertEx.Throws<HTTPModelFailure.Api>(() =>
            Decode("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""));
        AssertEx.Equal(new HTTPModelFailure.Api(null, "overloaded_error", "Overloaded", null), apiErr);

        // The event name is used when the JSON has no type.
        AssertEx.Throws<HTTPModelFailure.Api>(() =>
            Decode("""{"error":{"type":"api_error","message":"boom"}}""", ev: "error"));
    }

    [Fact]
    public void TestOllamaDecoder()
    {
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), OllamaStreamDecoder.Decode(NDJSON.Chunk("", thinking: "let me think")));
        AssertEx.SequenceEqual(new HTTPStreamEvent[] { new HTTPStreamEvent.Text("click #1\n") }, OllamaStreamDecoder.Decode(NDJSON.Chunk("click #1\n")));
        AssertEx.SequenceEqual(
            new HTTPStreamEvent[]
            {
                new HTTPStreamEvent.Usage(new HTTPUsage(input: 50, output: 5)),
                new HTTPStreamEvent.StopReason("stop"),
                HTTPStreamEvent.FinishedInstance
            },
            OllamaStreamDecoder.Decode(NDJSON.Done(prompt: 50, eval: 5, reason: "stop")));
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), OllamaStreamDecoder.Decode("   "));

        var err = AssertEx.Throws<HTTPModelFailure.Api>(() =>
            OllamaStreamDecoder.Decode("""{"error":"model 'x' not found"}"""));
        AssertEx.Equal(new HTTPModelFailure.Api(null, null, "model 'x' not found", null), err);
    }
}

// MARK: - Pure configuration, history and error-message tests

public sealed class HTTPModelConfigAndHistoryTests
{
    private const string Key = "mm-test-KEY-0123456789abcdef";

    [Fact]
    public void TestPresets()
    {
        AssertEx.Equal("MiniMax", TransportFixtures.Minimax.Title);
        AssertEx.Equal("https://api.minimax.io/anthropic", TransportFixtures.Minimax.BaseUrl);
        AssertEx.SequenceEqual(new[] { "DeepSeek-Flash", "MiniMax-M3.1-Flash", "MiniMax-M3" }, TransportFixtures.Minimax.Models);
        AssertEx.Equal("DeepSeek-Flash", TransportFixtures.Minimax.DefaultModel);
        AssertEx.Equal("claude-haiku-5-5", TransportFixtures.Anthropic.DefaultModel);
        AssertEx.SequenceEqual(new[] { "claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5" }, TransportFixtures.Anthropic.Models);
        AssertEx.Equal(ModelBackend.Ollama, TransportFixtures.Ollama.Backend);
        AssertEx.SequenceEqual(Array.Empty<string>(), TransportFixtures.Ollama.Models);
        AssertEx.False(TransportFixtures.Ollama.NeedsApiKey);
        AssertEx.Equal("qwen3.6:27b-q4_K_M", TransportFixtures.Ollama.DefaultModel);
        AssertEx.Equal("Other Anthropic-compatible API", TransportFixtures.Custom.Title);
        AssertEx.SequenceEqual(
            new[] { "openai", "gemini", "openrouter", "groq" }, ModelPreset.All.Select(p => p.Id));
        AssertEx.Null(ModelPreset.PresetFor(new Uri("https://api.minimax.io/anthropic/"), ModelBackend.AnthropicApi));
        AssertEx.Null(ModelPreset.PresetFor(new Uri("https://gateway.example.org"), ModelBackend.AnthropicApi));
        AssertEx.SequenceEqual(
            new[] { ModelBackend.ClaudeCode, ModelBackend.AnthropicApi, ModelBackend.Ollama, ModelBackend.OpenAI },
            Enum.GetValues<ModelBackend>());

        var config = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S");
        AssertEx.Equal("DeepSeek-Flash", config.Model);
        AssertEx.True(config.DisableThinking);
        AssertEx.Equal(1024, config.MaxTokens);
        AssertEx.Null(config.Temperature);
        AssertEx.False(config.PromptCaching);
        AssertEx.False(config.CompactOlderScreens);
        AssertEx.Equal(60.0, config.RequestTimeout);
        AssertEx.Equal("MiniMax", config.ProviderName);
        AssertEx.Equal("", TransportFixtures.Ollama.MakeConfig(apiKey: "ignored", systemPrompt: "S").ApiKey);
        AssertEx.True(TransportFixtures.Ollama.MakeConfig(systemPrompt: "S").CompactOlderScreens);
        AssertEx.Equal(16384, TransportFixtures.Ollama.MakeConfig(systemPrompt: "S").OllamaContextLength);
    }

    [Fact]
    public void TestPromptCachingDefaultsToAnthropicHostsOnly()
    {
        AssertEx.True(TransportFixtures.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "S").PromptCaching);
        AssertEx.False(TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S").PromptCaching);
        AssertEx.False(TransportFixtures.Ollama.MakeConfig(systemPrompt: "S").PromptCaching);
        AssertEx.False(HTTPModelConfig.DefaultPromptCaching(ModelBackend.AnthropicApi, new Uri("https://anthropic.example.com")));
    }

    [Fact]
    public void TestValidation()
    {
        AssertEx.Null(TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S").ValidationError());
        AssertEx.Equal(
            HTTPModelSessionError.MissingApiKey("MiniMax"),
            TransportFixtures.Minimax.MakeConfig(apiKey: "  \n", systemPrompt: "S").ValidationError());
        AssertEx.Null(TransportFixtures.Ollama.MakeConfig(systemPrompt: "S").ValidationError());
        AssertEx.Equal(
            HTTPModelSessionError.MissingModel("api.example.com"),
            TransportFixtures.Custom.MakeConfig(apiKey: Key, systemPrompt: "S").ValidationError());

        var config = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S");
        config.Backend = ModelBackend.ClaudeCode;
        AssertEx.Equal(HTTPModelSessionError.UnsupportedBackend, config.ValidationError());

        config = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S", baseUrl: "ftp://x.y");
        AssertEx.Equal(HTTPModelSessionError.InvalidBaseUrl("x.y"), config.ValidationError());

        string message = HTTPModelSessionError.MissingApiKey("MiniMax").ErrorDescription;
        AssertEx.Contains("API key", message);
        AssertEx.Contains("Freefall Settings", message);
    }

    [Fact]
    public void TestConfigNeverPrintsTheAPIKey()
    {
        var config = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S");
        string text = config.ToString();
        AssertEx.DoesNotContain(Key, text);
        AssertEx.DoesNotContain("0123456789", text);
        AssertEx.Contains("DeepSeek-Flash", text);
    }

    [Fact]
    public void TestEndpointNormalization()
    {
        static string Messages(string s) => HTTPModelWire.AnthropicMessagesUrl(new Uri(s)).AbsoluteUri;
        AssertEx.Equal("https://api.minimax.io/anthropic/v1/messages", Messages("https://api.minimax.io/anthropic"));
        AssertEx.Equal("https://api.minimax.io/anthropic/v1/messages", Messages("https://api.minimax.io/anthropic/"));
        AssertEx.Equal("https://api.anthropic.com/v1/messages", Messages("https://api.anthropic.com"));
        AssertEx.Equal("https://gw.example.org/v1/messages", Messages("https://gw.example.org/v1"));
        AssertEx.Equal("https://gw.example.org/v1/messages", Messages("https://gw.example.org/v1/messages/"));

        static string Ollama(string s) => HTTPModelWire.OllamaUrl(new Uri(s), "/api/chat").AbsoluteUri;
        AssertEx.Equal("http://localhost:11434/api/chat", Ollama("http://localhost:11434"));
        AssertEx.Equal("http://localhost:11434/api/chat", Ollama("http://localhost:11434/"));
        AssertEx.Equal("http://localhost:11434/api/chat", Ollama("http://localhost:11434/v1/"));
        AssertEx.Equal("http://127.0.0.1:11434/api/chat", Ollama("http://127.0.0.1:11434/api"));
    }

    [Fact]
    public void TestNoThinkingSettingsPerModel()
    {
        AssertEx.Equal("disabled", HTTPModelWire.NoThinkingSettings("DeepSeek-Flash").Thinking);
        AssertEx.Equal("disabled", HTTPModelWire.NoThinkingSettings("claude-haiku-5-5").Thinking);
        AssertEx.Equal("between_tools", HTTPModelWire.NoThinkingSettings("claude-sonnet-5-5").Thinking);
        var opus = HTTPModelWire.NoThinkingSettings("claude-opus-5-5");
        AssertEx.Null(opus.Thinking);
        AssertEx.Equal("low", opus.Effort);

        var messages = new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Text("hi")) };
        var config = TransportFixtures.Anthropic.MakeConfig(model: "claude-opus-5-5", apiKey: Key, systemPrompt: "S");
        var body = HTTPModelWire.AnthropicBody(new HTTPModelRequestPlan(config, messages));
        AssertEx.False(body.ContainsKey("thinking"));
        var outputConfig = AssertEx.NotNull(body["output_config"] as SortedDictionary<string, object?>);
        AssertEx.Equal("low", outputConfig["effort"] as string);

        config.DisableThinking = false;
        body = HTTPModelWire.AnthropicBody(new HTTPModelRequestPlan(config, messages));
        AssertEx.False(body.ContainsKey("thinking"), "thinking left to the server's default");
        AssertEx.False(body.ContainsKey("output_config"));
        AssertEx.False(body.ContainsKey("temperature"));

        config.Temperature = 0.2;
        body = HTTPModelWire.AnthropicBody(new HTTPModelRequestPlan(config, messages));
        AssertEx.Equal(0.2, (double)body["temperature"]!);
        config.Temperature = double.NaN;
        body = HTTPModelWire.AnthropicBody(new HTTPModelRequestPlan(config, messages));
        AssertEx.False(body.ContainsKey("temperature"), "a NaN would make JSON serialization fail");

        var ollama = TransportFixtures.Ollama.MakeConfig(systemPrompt: "S");
        AssertEx.Equal(false, (bool)HTTPModelWire.OllamaBody(new HTTPModelRequestPlan(ollama, messages))["think"]!);
        ollama.DisableThinking = false;
        AssertEx.False(HTTPModelWire.OllamaBody(new HTTPModelRequestPlan(ollama, messages)).ContainsKey("think"));
    }

    [Fact]
    public void TestHistoryKeepsOnlyTheNewestScreenshotAndMergesConsecutiveUserMessages()
    {
        byte[] jpegA = { 1, 2, 3 };
        byte[] jpegB = { 4, 5, 6 };
        var history = HTTPModelHistory.AppendingUser(
            new HTTPChatMessage.Block[] { new HTTPChatMessage.Block.Jpeg(jpegA), new HTTPChatMessage.Block.Text("A") },
            Array.Empty<HTTPChatMessage>(),
            compactOlderScreens: false);
        history.Add(HTTPChatMessage.Assistant("click #1\n"));
        history = HTTPModelHistory.AppendingUser(
            new HTTPChatMessage.Block[] { new HTTPChatMessage.Block.Jpeg(jpegB), new HTTPChatMessage.Block.Text("B") },
            history,
            compactOlderScreens: false);

        AssertEx.SequenceEqual(
            new[]
            {
                HTTPChatMessage.User(new HTTPChatMessage.Block.Text(HTTPModelHistory.OmittedScreenshotNote), new HTTPChatMessage.Block.Text("A")),
                HTTPChatMessage.Assistant("click #1\n"),
                HTTPChatMessage.User(new HTTPChatMessage.Block.Jpeg(jpegB), new HTTPChatMessage.Block.Text("B"))
            },
            history);

        // The B turn produced nothing: C merges into it, and B's screenshot is replaced.
        history = HTTPModelHistory.AppendingUser(
            new HTTPChatMessage.Block[] { new HTTPChatMessage.Block.Jpeg(jpegA), new HTTPChatMessage.Block.Text("C") },
            history,
            compactOlderScreens: false);
        AssertEx.Equal(3, history.Count);
        AssertEx.Equal(
            HTTPChatMessage.User(
                new HTTPChatMessage.Block.Text(HTTPModelHistory.OmittedScreenshotNote),
                new HTTPChatMessage.Block.Text("B"),
                new HTTPChatMessage.Block.Jpeg(jpegA),
                new HTTPChatMessage.Block.Text("C")),
            history[2]);
    }

    [Fact]
    public void TestHistoryTrimmingDropsOldestPairsInBatches()
    {
        var history = new List<HTTPChatMessage>();
        for (int i = 1; i <= 61; i++)
        {
            history.Add(HTTPChatMessage.User(new HTTPChatMessage.Block.Text($"u{i}")));
            history.Add(HTTPChatMessage.Assistant($"a{i}"));
        }
        history.Add(HTTPChatMessage.User(new HTTPChatMessage.Block.Text("u62")));

        AssertEx.Equal(120, HTTPModelHistory.Trimmed(history.Take(120).ToList(), maxTurns: 60, targetTurns: 50).Count);
        var trimmed = HTTPModelHistory.Trimmed(history, maxTurns: 60, targetTurns: 50);
        AssertEx.Equal(50, trimmed.Count(m => m.Role == HTTPChatMessage.MessageRole.User));
        AssertEx.Equal(HTTPChatMessage.User(new HTTPChatMessage.Block.Text("u13")), trimmed.First());
        AssertEx.Equal(HTTPChatMessage.User(new HTTPChatMessage.Block.Text("u62")), trimmed.Last());
        for (int i = 0; i < trimmed.Count - 1; i++)
            AssertEx.NotEqual(trimmed[i].Role, trimmed[i + 1].Role);
    }

    [Fact]
    public void TestOllamaBudgetFitting()
    {
        var history = new List<HTTPChatMessage>();
        for (int i = 1; i <= 20; i++)
        {
            history.Add(HTTPChatMessage.User(new HTTPChatMessage.Block.Text($"u{i} " + new string('x', 3_000))));
            history.Add(HTTPChatMessage.Assistant($"a{i}"));
        }
        history.Add(HTTPChatMessage.User(new HTTPChatMessage.Block.Text("latest " + new string('y', 3_000))));

        AssertEx.SequenceEqual(history, HTTPModelHistory.Fitted(history, budgetTokens: 100_000));
        var fitted = HTTPModelHistory.Fitted(history, budgetTokens: 10_000);
        AssertEx.True(HTTPModelHistory.EstimatedTokens(fitted) <= 7_500);
        AssertEx.Equal(HTTPChatMessage.MessageRole.User, fitted.First().Role);
        AssertEx.Equal(history.Last(), fitted.Last());
        // The newest message is always kept, even when it alone is over budget.
        AssertEx.SequenceEqual(new[] { history.Last() }, HTTPModelHistory.Fitted(history, budgetTokens: 10));
    }

    [Fact]
    public void TestHistoryBudgetCompactsOlderScreensBeforeDroppingTurns()
    {
        var canvas = new Canvas(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));
        var elements = Enumerable.Range(1, 110)
            .Select(i => new UIElementInfo(i, "AXButton", Label: $"Button number {i}", Frame: new RectD(10, 7 * i, 40, 6)))
            .ToList();
        string screen = ObservationFormatter.Format(new ScreenObservation("Mail", canvas: canvas, elements: elements));
        var history = new List<HTTPChatMessage>
        {
            HTTPChatMessage.User(new HTTPChatMessage.Block.Text(TurnMessage.Task("email Sam", screen)))
        };
        for (int i = 1; i <= 6; i++)
        {
            history.Add(HTTPChatMessage.Assistant($"click #{i}\nlook\n"));
            history.Add(HTTPChatMessage.User(new HTTPChatMessage.Block.Text(TurnMessage.Continuation(screen))));
        }

        int size = HTTPModelHistory.EstimatedTokens(history);
        AssertEx.SequenceEqual(history, HTTPModelHistory.Budgeted(history, budgetTokens: size));

        var budgeted = HTTPModelHistory.Budgeted(history, budgetTokens: size / 2);
        AssertEx.Equal(history.Count, budgeted.Count);
        AssertEx.True(HTTPModelHistory.EstimatedTokens(budgeted) <= size / 2);
        AssertEx.True(budgeted[0].JoinedText.EndsWith("<user>email Sam</user>", StringComparison.Ordinal));
        AssertEx.DoesNotContain("#50 button", budgeted[0].JoinedText);
        AssertEx.Equal(history.Last(), budgeted.Last());

        var tight = HTTPModelHistory.Budgeted(history, budgetTokens: HTTPModelHistory.EstimatedTokens(new[] { history.Last() }) + 50);
        AssertEx.True(tight.Count < history.Count);
        AssertEx.Equal(HTTPChatMessage.MessageRole.User, tight.First().Role);
        AssertEx.Equal(history.Last(), tight.Last());

        AssertEx.Equal(120_000, TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S").EffectiveHistoryTokenBudget);
        var ollama = TransportFixtures.Ollama.MakeConfig(systemPrompt: new string('s', 3_000));
        AssertEx.Equal(16384 - 1024 - 1001 - 256, ollama.EffectiveHistoryTokenBudget);
        var custom = ollama with { HistoryTokenBudget = 5_000 };
        AssertEx.Equal(5_000, custom.EffectiveHistoryTokenBudget);
    }

    [Fact]
    public void TestCompactingOlderScreensKeepsHeaderFeedbackAndInstruction()
    {
        var canvas = new Canvas(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));
        var elements = Enumerable.Range(1, 30)
            .Select(i => new UIElementInfo(i, "AXButton", Label: $"Button {i}", Frame: new RectD(10, 20 * i, 40, 18)))
            .Concat(new[] { new UIElementInfo(31, "AXMenuBarItem", Label: "File", Frame: RectD.Empty, IsMenuBarItem: true) })
            .ToList();
        var observation = new ScreenObservation(
            appName: "Safari",
            windowTitle: "Apple",
            canvas: canvas,
            elements: elements,
            screenshotJpeg: new byte[] { 0xFF },
            runningApps: new List<string> { "Safari", "Mail" });

        string text = TurnMessage.Task("open apple.com", ObservationFormatter.Format(observation, new[] { "clicked #3 \"Go\"" }));
        string compact = HTTPModelHistory.CompactScreens(text);
        AssertEx.True(compact.StartsWith("<screen time=", StringComparison.Ordinal));
        AssertEx.Contains("app: Safari  window: \"Apple\"", compact);
        AssertEx.Contains(HTTPModelHistory.OmittedElementsNote, compact);
        AssertEx.Contains("results of your last commands:\n- clicked #3 'Go'", compact);
        AssertEx.Contains("</screen>", compact);
        AssertEx.True(compact.EndsWith("<user>open apple.com</user>", StringComparison.Ordinal));
        AssertEx.DoesNotContain("#7 button", compact);
        AssertEx.DoesNotContain("menu: ", compact);
        AssertEx.DoesNotContain("running apps", compact);
        AssertEx.True(compact.Length < text.Length / 3);
        AssertEx.Equal(compact, HTTPModelHistory.CompactScreens(compact));
        AssertEx.Equal("no screen here #1", HTTPModelHistory.CompactScreens("no screen here #1"));
    }

    [Fact]
    public void TestErrorMessagesNeverContainTheAPIKey()
    {
        var config = TransportFixtures.Minimax.MakeConfig(apiKey: $"  {Key}\n", systemPrompt: "S");
        string[] echoes =
        {
            $$$"""{"type":"error","error":{"type":"invalid_request_error","message":"bad key {{{Key}}}"}}""",
            """{"error":{"message":"key mm-test-KEY-01234… is not valid"}}""",
            $"plain text with the key {Key} in it",
            $$$"""{"base_resp":{"status_code":2013,"status_msg":"invalid params, key={{{Key}}}"}}"""
        };
        foreach (int status in new[] { 400, 401, 403, 404, 429, 500, 529 })
        {
            foreach (string body in echoes)
            {
                string message = HTTPModelErrors.Message(HTTPModelErrors.Failure(status, body), config);
                AssertEx.DoesNotContain(Key, message);
                AssertEx.DoesNotContain("KEY-0123456", message);
                AssertEx.DoesNotContain("mm-test-KEY", message);
            }
        }
        AssertEx.Equal("x [redacted] y", HTTPModelErrors.Redacted($"x {Key} y", Key));
        AssertEx.Null(HTTPModelErrors.Redacted("x mm-test-KEY-0123 y", Key));
        AssertEx.Null(HTTPModelErrors.SanitizedDetail("<html><body>502</body></html>", Key));
        AssertEx.Equal(240, HTTPModelErrors.SanitizedDetail(new string('a', 500), Key)?.Length);
    }

    [Fact]
    public void TestErrorMessageMapping()
    {
        var minimax = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S");
        var anthropic = TransportFixtures.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "S");
        var ollama = TransportFixtures.Ollama.MakeConfig(systemPrompt: "S");

        static string Msg(HTTPModelFailure failure, HTTPModelConfig cfg) =>
            HTTPModelErrors.Message(failure, cfg);

        string auth = Msg(new HTTPModelFailure.Api(401, "authentication_error", "invalid x-api-key", null), minimax);
        AssertEx.Equal("MiniMax rejected the API key (invalid api key). Check it in Freefall Settings.", auth);
        AssertEx.True(new TurnResult { IsError = true, Subtype = "error", Text = auth }.LooksLikeAuthError);
        AssertEx.True(Msg(new HTTPModelFailure.Api(403, "permission_error", null, null), anthropic)
            .StartsWith("Anthropic rejected the API key (invalid api key)", StringComparison.Ordinal));
        AssertEx.Equal(auth, Msg(new HTTPModelFailure.Api(null, null, "login fail", 1004), minimax));

        var nonAuth = new (HTTPModelFailure Failure, HTTPModelConfig Config, string Expected)[]
        {
            (new HTTPModelFailure.Api(429, "rate_limit_error", "slow down", null), minimax, "rate limiting requests (429)"),
            (new HTTPModelFailure.Api(500, "api_error", null, null), minimax, "server error (HTTP 500)"),
            (new HTTPModelFailure.Api(529, "overloaded_error", "Overloaded", null), minimax, "MiniMax is overloaded right now"),
            (new HTTPModelFailure.Api(null, "overloaded_error", "Overloaded", null), minimax, "overloaded right now"),
            (new HTTPModelFailure.Api(404, "not_found_error", "model: nope", null), minimax, "couldn't find the model \"DeepSeek-Flash\""),
            (new HTTPModelFailure.Api(402, null, null, null), minimax, "can't pay for DeepSeek-Flash"),
            (new HTTPModelFailure.Api(null, null, "insufficient balance", 1008), minimax, "can't pay"),
            (new HTTPModelFailure.Transport(TransportErrorKind.TimedOut), minimax, "MiniMax didn't respond within 60 s"),
            (new HTTPModelFailure.Transport(TransportErrorKind.NotConnectedToInternet), minimax, "You're offline"),
            (new HTTPModelFailure.Transport(TransportErrorKind.CannotFindHost), minimax, "Couldn't find api.minimax.io"),
            (new HTTPModelFailure.Transport(TransportErrorKind.NetworkConnectionLost), minimax, "connection to MiniMax was lost"),
            (HTTPModelFailure.TruncatedInstance, minimax, "closed the connection before the reply finished"),
            (new HTTPModelFailure.EmptyReply("max_tokens"), minimax, "used up its 1024 output tokens"),
            (new HTTPModelFailure.Api(404, null, "model 'qwen3.6:27b-q4_K_M' not found", null), ollama,
                "Ollama doesn't have qwen3.6:27b-q4_K_M. Run: ollama pull qwen3.6:27b-q4_K_M"),
            (new HTTPModelFailure.Transport(TransportErrorKind.CannotConnectToHost), ollama, "Ollama isn't running. Open the Ollama app or run: ollama serve"),
            (new HTTPModelFailure.Transport(TransportErrorKind.TimedOut), ollama, "Ollama didn't respond within 60 s"),
            (new HTTPModelFailure.Api(null, null, "model runner has unexpectedly stopped", null), ollama,
                "Ollama couldn't run qwen3.6:27b-q4_K_M. Details: model runner has unexpectedly stopped")
        };

        foreach (var (failure, cfg, expected) in nonAuth)
        {
            string text = Msg(failure, cfg);
            AssertEx.Contains(expected, text);
            AssertEx.False(new TurnResult { IsError = true, Subtype = "error", Text = text }.LooksLikeAuthError, text);
            string lowered = text.ToLowerInvariant();
            AssertEx.False(
                lowered.Contains("auth", StringComparison.Ordinal) ||
                lowered.Contains("login", StringComparison.Ordinal) ||
                lowered.Contains("log in", StringComparison.Ordinal),
                $"AgentController would replace this with its sign-in hint: {text}");
        }

        var remote = ollama with { BaseUrl = "http://gpu-box.lan:11434" };
        AssertEx.Contains("gpu-box.lan:11434", Msg(new HTTPModelFailure.Transport(TransportErrorKind.CannotConnectToHost), remote));
    }
}

// MARK: - Session tests (stubbed network)

public sealed class HTTPModelSessionTests : IDisposable
{
    public const string Key = "mm-test-KEY-0123456789abcdef";
    private readonly byte[] _jpeg1 = { 0xFF, 0xD8, 0xFF, 0x01 };
    private readonly byte[] _jpeg2 = { 0xFF, 0xD8, 0xFF, 0x02 };

    private readonly StubServer _server;
    private HTTPModelConfig? _config;
    private HTTPModelSession? _session;
    private readonly List<ClaudeEvent> _events = new();

    public HTTPModelSessionTests()
    {
        _server = new StubServer();
        _config = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "SYSTEM PROMPT");
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _server.Dispose();
    }

    private HTTPModelSession MakeSession(bool recordEvents = true)
    {
        var session = new HTTPModelSession(() => _config, _server);
        if (recordEvents)
            session.EventHandler = ev => _events.Add(ev);
        _session = session;
        return session;
    }

    private List<TurnResult> Results =>
        _events.OfType<ClaudeEvent.Result>().Select(r => r.TurnResult).ToList();

    private string Deltas =>
        string.Concat(_events.OfType<ClaudeEvent.TextDelta>().Select(t => t.Text));

    private List<string> SyntheticTexts =>
        _events.OfType<ClaudeEvent.Assistant>().Where(a => a.IsSynthetic).Select(a => a.Text).ToList();

    /// <summary>Events other than <see cref="ClaudeEvent.Initialized"/>.</summary>
    private List<ClaudeEvent> TurnEvents =>
        _events.Where(e => e is not ClaudeEvent.Initialized).ToList();

    private Task WaitForResultsAsync(int count) =>
        TestAsyncWait.WaitUntilAsync(() => Results.Count >= count, $"{count} result(s)");

    private static List<string> Texts(JsonElement message)
    {
        var list = new List<string>();
        if (message.ValueKind == JsonValueKind.Object &&
            message.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var t) && t.GetString() == "text" &&
                    part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    list.Add(txt.GetString()!);
                }
            }
        }
        return list;
    }

    private static List<string> Images(JsonElement message)
    {
        var list = new List<string>();
        if (message.ValueKind == JsonValueKind.Object &&
            message.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var t) && t.GetString() == "image" &&
                    part.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object &&
                    src.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
                {
                    list.Add(data.GetString()!);
                }
            }
        }
        return list;
    }

    private async Task<(string Notice, TurnResult Result)> FailingTurnAsync(StubResponse response)
    {
        _server.EnqueueChat(response);
        var session = _session ?? MakeSession();
        int targetCount = Results.Count + 1;
        session.Send("go", null, null);
        await WaitForResultsAsync(targetCount);

        var result = AssertEx.NotNull(Results.LastOrDefault());
        AssertEx.True(result.IsError);
        AssertEx.Equal("error", result.Subtype);
        AssertEx.Equal(TurnResult.ModelAPIErrorReason, result.TerminalReason);

        string notice = AssertEx.NotNull(SyntheticTexts.LastOrDefault());
        AssertEx.Equal(notice, result.Text);
        int resultIndex = _events.FindLastIndex(e => e is ClaudeEvent.Result);
        AssertEx.True(resultIndex > 0);
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.Assistant(notice, IsSynthetic: true), _events[resultIndex - 1]);
        AssertEx.DoesNotContain(Key, notice);
        return (notice, result);
    }

    // MARK: Streaming and ordering

    [Fact]
    public async Task TestStreamingTurnDeliversOrderedEventsAndOneResult()
    {
        _server.EnqueueChat(StubResponse.Sse(
            SSE.Reply(new[] { "click #3\n", "key cmd+t\n", "done" }, input: 321, output: 17, cacheRead: 300),
            chunkSize: 5));
        var session = MakeSession();
        session.Send("hello", null, null);
        AssertEx.True(session.IsRunning);
        AssertEx.Equal(0, _events.Count);
        await WaitForResultsAsync(1);

        var init = AssertEx.NotNull(_events.FirstOrDefault() as ClaudeEvent.Initialized);
        AssertEx.False(string.IsNullOrEmpty(init.SessionId));
        AssertEx.Equal("DeepSeek-Flash", init.Model);

        var turn = TurnEvents;
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.MessageStart(), turn.First());
        AssertEx.Equal(1, turn.Count(e => e is ClaudeEvent.MessageStart));
        AssertEx.SequenceEqual(
            new ClaudeEvent[]
            {
                new ClaudeEvent.TextDelta("click #3\n"),
                new ClaudeEvent.TextDelta("key cmd+t\n"),
                new ClaudeEvent.TextDelta("done")
            },
            turn.Skip(1).Take(3));
        AssertEx.SequenceEqual(
            new ClaudeEvent[]
            {
                new ClaudeEvent.MessageStop(),
                new ClaudeEvent.Assistant("click #3\nkey cmd+t\ndone", IsSynthetic: false)
            },
            turn.Skip(turn.Count - 3).Take(2));

        AssertEx.Equal(1, Results.Count);
        var result = Results[0];
        AssertEx.False(result.IsError);
        AssertEx.Equal("success", result.Subtype);
        AssertEx.Equal("click #3\nkey cmd+t\ndone", result.Text);
        AssertEx.Equal(321, result.InputTokens);
        AssertEx.Equal(17, result.OutputTokens);
        AssertEx.Equal(300, result.CacheReadTokens);
        AssertEx.NotNull(result.DurationMs);
        AssertEx.False(result.LooksLikeAuthError);

        await TestAsyncWait.SettleAsync();
        AssertEx.Equal(1, Results.Count);
    }

    [Fact]
    public async Task TestThinkingDeltasAreIgnored()
    {
        _server.EnqueueChat(StubResponse.Sse(
            SSE.Reply(new[] { "done" }, thinking: new[] { "secret reasoning about the screen" }),
            chunkSize: 11));
        MakeSession().Send("hi", null, null);
        await WaitForResultsAsync(1);
        AssertEx.Equal("done", Deltas);
        AssertEx.Equal("done", Results[0].Text);
        AssertEx.False(_events.Any(e => e.ToString().Contains("secret", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TestRequestHeadersAndBody()
    {
        using var otherServer = new StubServer();
        MakeSession().Send("open safari", _jpeg1, null);
        await WaitForResultsAsync(1);

        AssertEx.Equal(0, otherServer.Requests.Count);
        var request = AssertEx.NotNull(_server.ChatRequests.FirstOrDefault());
        AssertEx.Equal("POST", request.Method);
        AssertEx.Equal("https://api.minimax.io/anthropic/v1/messages", request.Url.AbsoluteUri);
        AssertEx.Equal(Key, request.Header("x-api-key"));
        AssertEx.Equal("2023-06-01", request.Header("anthropic-version"));
        AssertEx.Equal("application/json", request.Header("content-type"));
        AssertEx.Null(request.Header("authorization"));

        AssertEx.Equal("DeepSeek-Flash", request.JsonString("model"));
        AssertEx.Equal(1024, request.JsonInt("max_tokens"));
        AssertEx.Equal(true, request.JsonBool("stream"));
        AssertEx.Equal("SYSTEM PROMPT", request.JsonString("system"));
        var thinking = AssertEx.NotNull(request.JsonObject("thinking"));
        AssertEx.Equal("disabled", thinking.GetProperty("type").GetString());
        AssertEx.False(request.HasJsonProp("temperature"));
        AssertEx.False(request.HasJsonProp("output_config"));
        AssertEx.DoesNotContain("cache_control", request.BodyText);

        var messages = request.Messages;
        AssertEx.Equal(1, messages.Count);
        AssertEx.Equal("user", messages[0].GetProperty("role").GetString());
        var content = messages[0].GetProperty("content");
        AssertEx.Equal(2, content.GetArrayLength());
        AssertEx.Equal("image", content[0].GetProperty("type").GetString());
        var source = content[0].GetProperty("source");
        AssertEx.Equal("base64", source.GetProperty("type").GetString());
        AssertEx.Equal("image/jpeg", source.GetProperty("media_type").GetString());
        AssertEx.Equal(Convert.ToBase64String(_jpeg1), source.GetProperty("data").GetString());
        AssertEx.Equal("text", content[1].GetProperty("type").GetString());
        AssertEx.Equal("open safari", content[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task TestExampleExchangeGoesFirstOnEveryRequestButNotIntoTheHistory()
    {
        _config!.ExampleUser = "EXAMPLE TASK";
        _config.ExampleReply = "key cmd+alt+l\nlook";
        _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { "look\n" })), StubResponse.Sse(SSE.Reply(new[] { "done" })));
        var session = MakeSession();
        session.Send("A", null, null);
        await WaitForResultsAsync(1);
        session.Send("B", null, null);
        await WaitForResultsAsync(2);

        for (int index = 0; index < _server.ChatRequests.Count; index++)
        {
            var messages = _server.ChatRequests[index].Messages;
            AssertEx.Equal(2 + 1 + index * 2, messages.Count);
            AssertEx.SequenceEqual(new[] { "EXAMPLE TASK" }, Texts(messages[0]));
            AssertEx.Equal("assistant", messages[1].GetProperty("role").GetString());
            AssertEx.SequenceEqual(new[] { "key cmd+alt+l\nlook" }, Texts(messages[1]));
            AssertEx.SequenceEqual(new[] { "A" }, Texts(messages[2]));
        }
        AssertEx.Equal(4, session.HistorySnapshot.Count);
    }

    [Fact]
    public async Task TestOnlyTheLatestUserMessageKeepsItsImage()
    {
        _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { "look\n" })), StubResponse.Sse(SSE.Reply(new[] { "done" })));
        var session = MakeSession();
        session.Send("A", _jpeg1, null);
        await WaitForResultsAsync(1);
        session.Send("B", _jpeg2, null);
        await WaitForResultsAsync(2);

        var messages = AssertEx.NotNull(_server.ChatRequests.LastOrDefault()).Messages;
        AssertEx.SequenceEqual(new[] { "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.SequenceEqual(new[] { HTTPModelHistory.OmittedScreenshotNote, "A" }, Texts(messages[0]));
        AssertEx.SequenceEqual(Array.Empty<string>(), Images(messages[0]));
        AssertEx.SequenceEqual(new[] { "look\n" }, Texts(messages[1]));
        AssertEx.SequenceEqual(new[] { Convert.ToBase64String(_jpeg2) }, Images(messages[2]));
        AssertEx.SequenceEqual(new[] { "B" }, Texts(messages[2]));
    }

    [Fact]
    public async Task TestQueuedSendsRunOneAtATimeInOrder()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("first\n"), gate, SSE.BlockStop() + SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "second" })));
        var session = MakeSession();
        session.Send("A", null, null);
        session.Send("B", null, null);

        await TestAsyncWait.WaitUntilAsync(() => Deltas == "first\n", "first delta");
        await TestAsyncWait.SettleAsync();
        AssertEx.Equal(1, _server.ChatRequests.Count);
        AssertEx.Equal(1, session.QueuedTurnCount);

        gate.Open();
        await WaitForResultsAsync(2);
        AssertEx.SequenceEqual(new[] { "first\n", "second" }, Results.Select(r => r.Text!));

        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.SequenceEqual(new[] { "A" }, Texts(messages[0]));
        AssertEx.SequenceEqual(new[] { "first\n" }, Texts(messages[1]));
        AssertEx.SequenceEqual(new[] { "B" }, Texts(messages[2]));

        var turn = TurnEvents;
        int firstResult = turn.FindIndex(e => e is ClaudeEvent.Result);
        AssertEx.True(firstResult >= 0);
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.MessageStart(), turn[firstResult + 1]);
        AssertEx.False(turn.Take(firstResult).Any(e => Equals(e, new ClaudeEvent.TextDelta("second"))));
    }

    [Fact]
    public async Task TestEverySendProducesExactlyOneResultEvenWhenOneFails()
    {
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Reply(new[] { "one" })),
            StubResponse.Json(500, """{"type":"error","error":{"type":"api_error","message":"Internal server error"}}"""),
            StubResponse.Sse(SSE.Reply(new[] { "three" })));
        var session = MakeSession();
        foreach (string text in new[] { "1", "2", "3" })
            session.Send(text, null, null);

        await WaitForResultsAsync(3);
        await TestAsyncWait.SettleAsync();
        AssertEx.Equal(3, Results.Count);
        AssertEx.SequenceEqual(new[] { false, true, false }, Results.Select(r => r.IsError));
        AssertEx.Equal("one", Results[0].Text);
        AssertEx.Equal("error", Results[1].Subtype);
        AssertEx.Equal(TurnResult.ModelAPIErrorReason, Results[1].TerminalReason);
        AssertEx.Contains("server error (HTTP 500)", Results[1].Text ?? "");
        AssertEx.Equal("three", Results[2].Text);

        // The failed turn left no assistant reply: "3" was merged into "2" (roles still alternate).
        var messages = _server.ChatRequests[2].Messages;
        AssertEx.SequenceEqual(new[] { "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.SequenceEqual(new[] { "2", "3" }, Texts(messages[2]));
    }

    // MARK: Interrupts

    [Fact]
    public async Task TestInterruptMidStreamEmitsOneResultAndKeepsThePartialText()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("click #1\n") + SSE.Text("cli"), gate,
                SSE.Text("ck #2\n") + SSE.BlockStop() + SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "done" })));

        var session = MakeSession();
        session.Send("A", null, null);
        await TestAsyncWait.WaitUntilAsync(() => Deltas == "click #1\ncli", "partial text");
        int before = _events.Count;
        session.Interrupt();
        AssertEx.Equal(before, _events.Count);
        AssertEx.False(session.HasActiveTurn);

        await WaitForResultsAsync(1);
        AssertEx.Equal(before + 2, _events.Count);
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.MessageStop(), _events[before]);
        var result = Results[0];
        AssertEx.False(result.IsError);
        AssertEx.Equal("interrupted", result.Subtype);
        AssertEx.Equal("interrupted", result.TerminalReason);

        gate.Open();
        await TestAsyncWait.SettleAsync(80);
        AssertEx.Equal(before + 2, _events.Count);
        AssertEx.SequenceEqual(
            new[]
            {
                HTTPChatMessage.User(new HTTPChatMessage.Block.Text("A")),
                HTTPChatMessage.Assistant("click #1\ncli")
            },
            session.HistorySnapshot);

        session.Send("B", null, null);
        await WaitForResultsAsync(2);
        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "A" }, Texts(messages[0]));
        AssertEx.SequenceEqual(new[] { "click #1\ncli" }, Texts(messages[1]));
        AssertEx.SequenceEqual(new[] { "B" }, Texts(messages[2]));
    }

    [Fact]
    public async Task TestInterruptBeforeAnyOutputMergesTheNextUserMessage()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            new StubResponse(steps: new StubStep[]
            {
                new StubStep.Wait(gate),
                new StubStep.Data(Encoding.UTF8.GetBytes(SSE.Reply(new[] { "late" })))
            }),
            StubResponse.Sse(SSE.Reply(new[] { "done" })));

        var session = MakeSession();
        session.Send("A", _jpeg1, null);
        await TestAsyncWait.WaitUntilAsync(() => _server.ChatRequests.Count == 1, "request sent");
        session.Interrupt();
        await WaitForResultsAsync(1);

        AssertEx.SequenceEqual(
            new ClaudeEvent[] { new ClaudeEvent.Result(Results[0]) },
            TurnEvents);
        AssertEx.Equal("interrupted", Results[0].Subtype);

        session.Send("B", _jpeg2, null);
        await WaitForResultsAsync(2);
        var messages = _server.ChatRequests[1].Messages;
        AssertEx.Equal(1, messages.Count);
        AssertEx.SequenceEqual(new[] { HTTPModelHistory.OmittedScreenshotNote, "A", "B" }, Texts(messages[0]));
        AssertEx.SequenceEqual(new[] { Convert.ToBase64String(_jpeg2) }, Images(messages[0]));
        gate.Open();
    }

    [Fact]
    public async Task TestInterruptWhenIdleEmitsNothing()
    {
        var session = MakeSession();
        session.Interrupt();
        session.Start();
        await TestAsyncWait.WaitUntilAsync(() => _events.Count == 1, "initialized");
        session.Interrupt();
        await TestAsyncWait.SettleAsync();
        AssertEx.Equal(1, _events.Count);

        session.Send("A", null, null);
        await WaitForResultsAsync(1);
        int count = _events.Count;
        session.Interrupt();
        await TestAsyncWait.SettleAsync();
        AssertEx.Equal(count, _events.Count);
    }

    [Fact]
    public async Task TestInterruptLetsTheQueuedTurnRun()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("a"), gate, SSE.BlockStop() + SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "b" })));

        var session = MakeSession();
        session.Send("A", null, null);
        session.Send("B", null, null);
        await TestAsyncWait.WaitUntilAsync(() => Deltas == "a", "first text");
        session.Interrupt();
        await WaitForResultsAsync(2);

        AssertEx.SequenceEqual(new[] { "interrupted", "success" }, Results.Select(r => r.Subtype));
        AssertEx.Equal("b", Results[1].Text);
        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "A" }, Texts(messages[0]));
        AssertEx.SequenceEqual(new[] { "a" }, Texts(messages[1]));
        AssertEx.SequenceEqual(new[] { "B" }, Texts(messages[2]));
        gate.Open();
    }

    [Fact]
    public async Task TestPriorityNowInterruptsTheRunningTurn()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Start(), gate, SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "now" })));
        var session = MakeSession();
        session.Send("A", null, null);
        await TestAsyncWait.WaitUntilAsync(() => _events.Any(e => e is ClaudeEvent.MessageStart), "message start");
        session.Send("B", null, MessagePriority.Now);
        await WaitForResultsAsync(2);
        AssertEx.SequenceEqual(new[] { "interrupted", "success" }, Results.Select(r => r.Subtype));
        gate.Open();
    }

    // MARK: Errors

    [Fact]
    public async Task TestUnauthorized()
    {
        var (notice, result) = await FailingTurnAsync(StubResponse.Json(401,
            $$$"""{"type":"error","error":{"type":"authentication_error","message":"invalid api key {{{Key}}}"}}"""));
        AssertEx.Equal("MiniMax rejected the API key (invalid api key). Check it in Freefall Settings.", notice);
        AssertEx.True(result.LooksLikeAuthError);
    }

    [Fact]
    public async Task TestForbiddenOnAnthropicNamesTheProvider()
    {
        _config = TransportFixtures.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "S");
        var (notice, result) = await FailingTurnAsync(StubResponse.Json(403,
            """{"type":"error","error":{"type":"permission_error","message":"nope"}}"""));
        AssertEx.True(notice.StartsWith("Anthropic rejected the API key (invalid api key)", StringComparison.Ordinal), notice);
        AssertEx.True(result.LooksLikeAuthError);
    }

    [Fact]
    public async Task TestRateLimited()
    {
        var (notice, result) = await FailingTurnAsync(StubResponse.Json(429,
            """{"type":"error","error":{"type":"rate_limit_error","message":"Too many requests"}}"""));
        AssertEx.Equal("MiniMax is rate limiting requests (429). Wait a moment, then try again. Details: Too many requests", notice);
        AssertEx.False(result.LooksLikeAuthError);
    }

    [Fact]
    public async Task TestServerErrorAndOverloaded()
    {
        var (notice, _) = await FailingTurnAsync(StubResponse.Json(502, "<html><body>Bad gateway</body></html>"));
        AssertEx.Equal("MiniMax had a server error (HTTP 502). Try again in a moment.", notice);
        _events.Clear();
        var (overloaded, _) = await FailingTurnAsync(StubResponse.Json(529,
            """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""));
        AssertEx.Equal("MiniMax is overloaded right now. Try again in a moment.", overloaded);
    }

    [Fact]
    public async Task TestSSEErrorEventMidStreamKeepsPartialText()
    {
        var (notice, _) = await FailingTurnAsync(StubResponse.Sse(
            SSE.Start() + SSE.TextBlockStart() + SSE.Text("click #1\n") + SSE.Error("overloaded_error", "Overloaded")));
        AssertEx.Equal("MiniMax is overloaded right now. Try again in a moment.", notice);
        AssertEx.SequenceEqual(
            new ClaudeEvent[] { new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n") },
            TurnEvents.Take(2));
        AssertEx.False(TurnEvents.Any(e => e is ClaudeEvent.MessageStop), "a broken message is not reported as complete");
        AssertEx.SequenceEqual(
            new[]
            {
                HTTPChatMessage.User(new HTTPChatMessage.Block.Text("go")),
                HTTPChatMessage.Assistant("click #1\n")
            },
            _session!.HistorySnapshot);
    }

    [Fact]
    public async Task TestTimeoutsAndLostConnections()
    {
        var (timeout, _) = await FailingTurnAsync(StubResponse.Failure(TransportErrorKind.TimedOut));
        AssertEx.Equal("MiniMax didn't respond within 60 s. Check your internet connection and try again.", timeout);
        _events.Clear();

        var (lost, _) = await FailingTurnAsync(new StubResponse(steps: new StubStep[]
        {
            new StubStep.Data(Encoding.UTF8.GetBytes(SSE.Start() + SSE.TextBlockStart())),
            new StubStep.Fail(TransportErrorKind.NetworkConnectionLost)
        }));
        AssertEx.Equal("The connection to MiniMax was lost. Try again.", lost);
        _events.Clear();

        var (truncated, _) = await FailingTurnAsync(StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("click #1\n")));
        AssertEx.Equal("MiniMax closed the connection before the reply finished. Try again.", truncated);
    }

    [Fact]
    public async Task TestJSONErrorBodyWithStatus200()
    {
        var response = StubResponse.Json(200,
            """{"base_resp":{"status_code":1004,"status_msg":"login fail: Please carry the API secret key"}}""");
        response.Headers["Content-Type"] = "application/json; charset=utf-8";
        var (notice, result) = await FailingTurnAsync(response);
        AssertEx.Equal("MiniMax rejected the API key (invalid api key). Check it in Freefall Settings.", notice);
        AssertEx.True(result.LooksLikeAuthError);
    }

    [Fact]
    public async Task TestNonStreamingJSONReplyIsAccepted()
    {
        _server.EnqueueChat(StubResponse.Json(200, """
            {"id":"msg_1","type":"message","role":"assistant","model":"DeepSeek-Flash","stop_reason":"end_turn",
             "content":[{"type":"thinking","thinking":"x"},{"type":"text","text":"click #2\ndone"}],
             "usage":{"input_tokens":50,"output_tokens":6}}
            """));
        MakeSession().Send("go", null, null);
        await WaitForResultsAsync(1);
        AssertEx.Equal("click #2\ndone", Results[0].Text);
        AssertEx.False(Results[0].IsError);
        AssertEx.Equal(50, Results[0].InputTokens);
        AssertEx.Equal("click #2\ndone", Deltas);
    }

    [Fact]
    public async Task TestEmptyReplyIsAnError()
    {
        var (notice, _) = await FailingTurnAsync(StubResponse.Sse(
            SSE.Start() + SSE.Thinking("only thinking") + SSE.End(stopReason: "max_tokens")));
        AssertEx.Equal("DeepSeek-Flash used up its 1024 output tokens without replying. Try again.", notice);
    }

    [Fact]
    public async Task TestNoConsecutiveUserMessagesAfterAFailure()
    {
        _ = await FailingTurnAsync(StubResponse.Json(401, """{"type":"error","error":{"type":"authentication_error","message":"x"}}"""));
        _session!.Send("again", null, null);
        await WaitForResultsAsync(2);
        var messages = _server.ChatRequests[1].Messages;
        AssertEx.Equal(1, messages.Count);
        AssertEx.SequenceEqual(new[] { "go", "again" }, Texts(messages[0]));
    }

    [Fact]
    public async Task TestRejectedThinkingSettingIsRetriedWithoutIt()
    {
        _server.EnqueueChat(
            StubResponse.Json(400, """{"type":"error","error":{"type":"invalid_request_error","message":"thinking.type: 'disabled' is not supported for this model"}}"""),
            StubResponse.Sse(SSE.Reply(new[] { "a" })),
            StubResponse.Sse(SSE.Reply(new[] { "b" })));

        var session = MakeSession();
        session.Send("1", null, null);
        await WaitForResultsAsync(1);
        AssertEx.Equal("a", Results[0].Text);
        AssertEx.False(Results[0].IsError);
        AssertEx.Equal(2, _server.ChatRequests.Count);
        AssertEx.True(_server.ChatRequests[0].HasJsonProp("thinking"));
        AssertEx.False(_server.ChatRequests[1].HasJsonProp("thinking"));

        session.Send("2", null, null);
        await WaitForResultsAsync(2);
        AssertEx.False(_server.ChatRequests[2].HasJsonProp("thinking"), "remembered for later turns");
    }

    [Fact]
    public async Task TestPromptCachingMarksSystemAndLastUserBlock()
    {
        _config = TransportFixtures.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "SYS");
        _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { "look\n" })), StubResponse.Sse(SSE.Reply(new[] { "done" })));
        var session = MakeSession();
        session.Send("A", null, null);
        await WaitForResultsAsync(1);
        session.Send("B", _jpeg1, null);
        await WaitForResultsAsync(2);

        var request = _server.ChatRequests[1];
        AssertEx.Equal("https://api.anthropic.com/v1/messages", request.Url.AbsoluteUri);
        var system = AssertEx.NotNull(request.JsonArray("system"));
        AssertEx.Equal(1, system.GetArrayLength());
        AssertEx.Equal("SYS", system[0].GetProperty("text").GetString());
        AssertEx.Equal("ephemeral", system[0].GetProperty("cache_control").GetProperty("type").GetString());
        AssertEx.Equal("disabled", request.JsonObject("thinking")!.Value.GetProperty("type").GetString());

        var messages = request.Messages;
        var firstUser = messages[0].GetProperty("content");
        for (int i = 0; i < firstUser.GetArrayLength(); i++)
            AssertEx.False(firstUser[i].TryGetProperty("cache_control", out _));

        var lastUser = messages[2].GetProperty("content");
        AssertEx.False(lastUser[0].TryGetProperty("cache_control", out _));
        AssertEx.Equal("ephemeral", lastUser[lastUser.GetArrayLength() - 1].GetProperty("cache_control").GetProperty("type").GetString());
        int count = request.BodyText.Split("cache_control", StringSplitOptions.None).Length - 1;
        AssertEx.Equal(2, count);
    }

    [Fact]
    public async Task TestHistoryIsCapped()
    {
        var session = MakeSession();
        session.HistoryTurnLimit = 3;
        session.HistoryTrimTarget = 2;
        for (int i = 1; i <= 4; i++)
        {
            _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { $"r{i}" })));
            session.Send($"u{i}", null, null);
            await WaitForResultsAsync(i);
        }
        AssertEx.Equal(5, _server.ChatRequests[2].Messages.Count);
        var lastMsgs = _server.ChatRequests[3].Messages;
        AssertEx.SequenceEqual(new[] { "u3" }, Texts(lastMsgs[0]));
        AssertEx.SequenceEqual(new[] { "r3" }, Texts(lastMsgs[1]));
        AssertEx.SequenceEqual(new[] { "u4" }, Texts(lastMsgs[2]));
    }

    [Fact]
    public async Task TestLongConversationsStayWithinTheHistoryBudget()
    {
        _config!.HistoryTokenBudget = 4_000;
        var canvas = new Canvas(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));
        var elements = Enumerable.Range(1, 110)
            .Select(i => new UIElementInfo(i, "AXButton", Label: $"Button number {i}", Frame: new RectD(10, 7 * i, 40, 6)))
            .ToList();
        string screen = ObservationFormatter.Format(new ScreenObservation("Mail", canvas: canvas, elements: elements));

        var session = MakeSession();
        session.Send(TurnMessage.Task("email Sam", screen), null, null);
        for (int turn = 1; turn <= 3; turn++)
        {
            _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { $"click #{turn}\nlook\n" })));
            await WaitForResultsAsync(turn);
            session.Send(TurnMessage.Continuation(screen), null, null);
        }
        _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { "done" })));
        await WaitForResultsAsync(4);

        var first = AssertEx.NotNull(_server.ChatRequests.FirstOrDefault());
        AssertEx.Contains("#50 button", Texts(first.Messages[0]).First());
        var last = AssertEx.NotNull(_server.ChatRequests.LastOrDefault());
        AssertEx.Equal(7, last.Messages.Count);
        AssertEx.True(Texts(last.Messages[0]).First().EndsWith("<user>email Sam</user>", StringComparison.Ordinal));
        AssertEx.DoesNotContain("#50 button", Texts(last.Messages[0]).First());
        AssertEx.Contains("#50 button", Texts(last.Messages[6]).First());
    }

    // MARK: Lifecycle

    [Fact]
    public async Task TestRestartDropsTurnsSilentlyAndClearsHistory()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Reply(new[] { "one" })),
            StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("two"), gate, SSE.BlockStop() + SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "three" })));

        var session = MakeSession();
        session.Send("A", null, null);
        await WaitForResultsAsync(1);
        session.Send("B", null, null);
        session.Send("B2", null, null);
        await TestAsyncWait.WaitUntilAsync(() => Deltas.EndsWith("two", StringComparison.Ordinal), "two delta");

        session.Restart(null);
        AssertEx.True(session.IsRunning);
        AssertEx.Equal(0, session.HistorySnapshot.Count);
        AssertEx.Equal(0, session.QueuedTurnCount);
        await TestAsyncWait.SettleAsync(60);
        gate.Open();
        await TestAsyncWait.SettleAsync(60);
        AssertEx.Equal(1, Results.Count);
        AssertEx.True(_events.LastOrDefault() is ClaudeEvent.Initialized, "a restart reports a fresh session");

        session.Send("C", null, null);
        await WaitForResultsAsync(2);
        AssertEx.Equal("three", Results.Last().Text);
        var lastMsgs = _server.ChatRequests.Last().Messages;
        AssertEx.Equal(1, lastMsgs.Count);
        AssertEx.SequenceEqual(new[] { "C" }, Texts(lastMsgs[0]));
    }

    [Fact]
    public async Task TestShutdownDropsEverythingAndSendRestarts()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("x"), gate, SSE.BlockStop() + SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "fresh" })));

        var session = MakeSession();
        session.Send("A", null, null);
        await TestAsyncWait.WaitUntilAsync(() => Deltas == "x", "x delta");
        session.Shutdown();
        AssertEx.False(session.IsRunning);
        gate.Open();
        await TestAsyncWait.SettleAsync(60);
        AssertEx.Equal(0, Results.Count);

        session.Send("B", null, null);
        AssertEx.True(session.IsRunning);
        await WaitForResultsAsync(1);
        AssertEx.Equal("fresh", Results[0].Text);
        var lastMsgs = _server.ChatRequests.Last().Messages;
        AssertEx.Equal(1, lastMsgs.Count);
        AssertEx.SequenceEqual(new[] { "B" }, Texts(lastMsgs[0]));
    }

    [Fact]
    public async Task TestStartValidatesTheConfiguration()
    {
        var session = MakeSession();
        _config = TransportFixtures.Minimax.MakeConfig(apiKey: "", systemPrompt: "S");
        var missingKeyEx = AssertEx.Throws<HTTPModelSessionError>(() => session.Start());
        AssertEx.Equal("Add your MiniMax API key in Freefall Settings.", missingKeyEx.ErrorDescription);
        AssertEx.False(session.IsRunning);
        AssertEx.Throws<HTTPModelSessionError>(() => session.Send("x", null, null));

        _config = null;
        var notConfiguredEx = AssertEx.Throws<HTTPModelSessionError>(() => session.Start());
        AssertEx.Equal(HTTPModelSessionError.NotConfigured, notConfiguredEx);
        AssertEx.Throws<HTTPModelSessionError>(() => session.Restart(null));
        await TestAsyncWait.SettleAsync();
        AssertEx.Equal(0, _server.Requests.Count);
        AssertEx.Equal(0, _events.Count);

        // Ollama not running is not a start() error (the turn reports it).
        _config = TransportFixtures.Ollama.MakeConfig(systemPrompt: "S");
        _server.AnswerEverything(StubResponse.Failure(TransportErrorKind.CannotConnectToHost));
        session.Start();
        AssertEx.True(session.IsRunning);
    }

    [Fact]
    public async Task TestKeyRemovedMidConversationFailsTheTurn()
    {
        var session = MakeSession();
        session.Start();
        _config!.ApiKey = "";
        session.Send("x", null, null);
        await WaitForResultsAsync(1);
        AssertEx.Equal("Add your MiniMax API key in Freefall Settings.", Results[0].Text);
        AssertEx.True(Results[0].IsError);
        AssertEx.Equal(0, _server.ChatRequests.Count);
    }

    [Fact]
    public async Task TestStartReportsInitAndWarmsUpOnce()
    {
        var session = MakeSession();
        session.Start();
        AssertEx.Equal(0, _events.Count);
        await TestAsyncWait.WaitUntilAsync(() => _events.Count == 1, "init event");
        var init = AssertEx.NotNull(_events[0] as ClaudeEvent.Initialized);
        AssertEx.False(string.IsNullOrEmpty(init.SessionId));
        AssertEx.Equal("DeepSeek-Flash", init.Model);

        await TestAsyncWait.WaitUntilAsync(() => _server.Requests.Any(r => r.Method == "HEAD"), "warm-up");
        var warm = AssertEx.NotNull(_server.Requests.FirstOrDefault(r => r.Method == "HEAD"));
        AssertEx.Equal("https://api.minimax.io/anthropic/v1/messages", warm.Url.AbsoluteUri);
        AssertEx.Null(warm.Header("x-api-key"));

        session.WarmUp();
        session.WarmUp();
        session.Start();
        await TestAsyncWait.SettleAsync(80);
        AssertEx.Equal(1, _server.Requests.Count(r => r.Method == "HEAD"));
        AssertEx.Equal(1, _events.Count);

        session.WarmUpInterval = TimeSpan.Zero;
        session.WarmUp();
        await TestAsyncWait.WaitUntilAsync(() => _server.Requests.Count(r => r.Method == "HEAD") == 2, "second warm-up");
        AssertEx.Equal(0, _server.ChatRequests.Count);
    }

    // MARK: Ollama

    [Fact]
    public async Task TestOllamaStreamingAndRequestBody()
    {
        _config = TransportFixtures.Ollama.MakeConfig(systemPrompt: "SYS");
        _server.EnqueueChat(StubResponse.Ndjson(
            NDJSON.Chunk("", thinking: "hmm") + NDJSON.Chunk("click ") + NDJSON.Chunk("#3\n") + NDJSON.Chunk("done") +
            NDJSON.Done(prompt: 200, eval: 12),
            chunkSize: 7));

        MakeSession().Send("look", _jpeg1, null);
        await WaitForResultsAsync(1);
        var result = Results[0];
        AssertEx.False(result.IsError);
        AssertEx.Equal("click #3\ndone", result.Text);
        AssertEx.Equal(200, result.InputTokens);
        AssertEx.Equal(12, result.OutputTokens);
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.MessageStart(), TurnEvents.First());
        AssertEx.Equal("click #3\ndone", Deltas);
        AssertEx.SequenceEqual(
            new ClaudeEvent[] { new ClaudeEvent.MessageStop(), new ClaudeEvent.Assistant("click #3\ndone", IsSynthetic: false) },
            TurnEvents.Skip(TurnEvents.Count - 3).Take(2));

        var request = AssertEx.NotNull(_server.ChatRequests.FirstOrDefault());
        AssertEx.Equal("http://localhost:11434/api/chat", request.Url.AbsoluteUri);
        AssertEx.Null(request.Header("x-api-key"));
        AssertEx.Equal("qwen3.6:27b-q4_K_M", request.JsonString("model"));
        AssertEx.Equal(true, request.JsonBool("stream"));
        AssertEx.Equal(false, request.JsonBool("think"));
        AssertEx.Equal("30m", request.JsonString("keep_alive"));
        var options = AssertEx.NotNull(request.JsonObject("options"));
        AssertEx.Equal(16384, options.GetProperty("num_ctx").GetInt32());
        AssertEx.Equal(1024, options.GetProperty("num_predict").GetInt32());

        var messages = request.Messages;
        AssertEx.Equal(2, messages.Count);
        AssertEx.Equal("system", messages[0].GetProperty("role").GetString());
        AssertEx.Equal("SYS", messages[0].GetProperty("content").GetString());
        AssertEx.Equal("user", messages[1].GetProperty("role").GetString());
        AssertEx.Equal("look", messages[1].GetProperty("content").GetString());
        var imgs = messages[1].GetProperty("images");
        AssertEx.Equal(1, imgs.GetArrayLength());
        AssertEx.Equal(Convert.ToBase64String(_jpeg1), imgs[0].GetString());
    }

    [Fact]
    public async Task TestOllamaWarmUpPreloadsTheModel()
    {
        _config = TransportFixtures.Ollama.MakeConfig(systemPrompt: "SYS");
        MakeSession().Start();
        await TestAsyncWait.WaitUntilAsync(() => _server.Requests.Any(r => r.Path == "/api/generate"), "preload");
        var preload = AssertEx.NotNull(_server.Requests.FirstOrDefault(r => r.Path == "/api/generate"));
        AssertEx.Equal("POST", preload.Method);
        AssertEx.Equal("qwen3.6:27b-q4_K_M", preload.JsonString("model"));
        AssertEx.Equal("30m", preload.JsonString("keep_alive"));
        AssertEx.False(preload.HasJsonProp("prompt"));
    }

    [Fact]
    public async Task TestOllamaErrors()
    {
        _config = TransportFixtures.Ollama.MakeConfig(systemPrompt: "SYS");
        var (missing, _) = await FailingTurnAsync(StubResponse.Json(404, """{"error":"model 'qwen3.6:27b-q4_K_M' not found"}"""));
        AssertEx.Equal("Ollama doesn't have qwen3.6:27b-q4_K_M. Run: ollama pull qwen3.6:27b-q4_K_M", missing);
        _events.Clear();

        var (down, _) = await FailingTurnAsync(StubResponse.Failure(TransportErrorKind.CannotConnectToHost));
        AssertEx.Equal("Ollama isn't running. Open the Ollama app or run: ollama serve", down);
        _events.Clear();

        var (crashed, _) = await FailingTurnAsync(StubResponse.Ndjson(
            NDJSON.Chunk("click #1\n") + """{"error":"model runner has unexpectedly stopped"}""" + "\n"));
        AssertEx.Equal("Ollama couldn't run qwen3.6:27b-q4_K_M. Details: model runner has unexpectedly stopped", crashed);
    }

    [Fact]
    public async Task TestOllamaCompactsOlderScreens()
    {
        _config = TransportFixtures.Ollama.MakeConfig(systemPrompt: "SYS");
        var canvas = new Canvas(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));
        var elements = Enumerable.Range(1, 40)
            .Select(i => new UIElementInfo(i, "AXButton", Label: $"Button {i}", Frame: new RectD(10, 18 * i, 40, 16)))
            .ToList();
        string screen = ObservationFormatter.Format(new ScreenObservation("Safari", canvas: canvas, elements: elements));

        _server.EnqueueChat(
            StubResponse.Ndjson(NDJSON.Reply(new[] { "click #3\nlook\n" })),
            StubResponse.Ndjson(NDJSON.Reply(new[] { "done" })));
        var session = MakeSession();
        session.Send(TurnMessage.Task("open apple.com", screen), null, null);
        await WaitForResultsAsync(1);
        session.Send(TurnMessage.Continuation(screen), null, null);
        await WaitForResultsAsync(2);

        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "system", "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        string older = AssertEx.NotNull(messages[1].GetProperty("content").GetString());
        AssertEx.DoesNotContain("#12 button", older);
        AssertEx.Contains(HTTPModelHistory.OmittedElementsNote, older);
        AssertEx.True(older.EndsWith("<user>open apple.com</user>", StringComparison.Ordinal));
        string latest = AssertEx.NotNull(messages[3].GetProperty("content").GetString());
        AssertEx.Contains("#12 button", latest);
    }

    // MARK: Settings helpers

    [Fact]
    public async Task TestTestConnection()
    {
        var cfg = AssertEx.NotNull(_config);
        _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { "ready" })));
        var ok = await HTTPModelSession.TestConnectionAsync(cfg, _server);
        AssertEx.True(ok.Ok, ok.Message);
        AssertEx.NotNull(ok.FirstTokenMs);
        AssertEx.NotNull(ok.TotalMs);
        AssertEx.True(ok.Message.StartsWith("Connected to MiniMax (DeepSeek-Flash). First token in ", StringComparison.Ordinal), ok.Message);
        var request = AssertEx.NotNull(_server.ChatRequests.FirstOrDefault());
        AssertEx.Equal("disabled", request.JsonObject("thinking")!.Value.GetProperty("type").GetString());
        AssertEx.Equal(64, request.JsonInt("max_tokens"));
        AssertEx.Equal(1, request.Messages.Count);

        _server.EnqueueChat(StubResponse.Json(401, """{"type":"error","error":{"type":"authentication_error","message":"invalid"}}"""));
        var denied = await HTTPModelSession.TestConnectionAsync(cfg, _server);
        AssertEx.False(denied.Ok);
        AssertEx.Equal("MiniMax rejected the API key (invalid api key). Check it in Freefall Settings.", denied.Message);

        var noKey = cfg with { ApiKey = "" };
        var missing = await HTTPModelSession.TestConnectionAsync(noKey, _server);
        AssertEx.False(missing.Ok);
        AssertEx.Equal("Add your MiniMax API key in Freefall Settings.", missing.Message);
        AssertEx.Equal(2, _server.ChatRequests.Count);

        var ollama = TransportFixtures.Ollama.MakeConfig(systemPrompt: "S");
        _server.EnqueueChat(StubResponse.Failure(TransportErrorKind.CannotConnectToHost));
        var down = await HTTPModelSession.TestConnectionAsync(ollama, _server);
        AssertEx.False(down.Ok);
        AssertEx.Equal("Ollama isn't running. Open the Ollama app or run: ollama serve", down.Message);
    }

    [Fact]
    public async Task TestOllamaModels()
    {
        _server.SetTags("""{"models":[{"name":"qwen3.6:27b-q4_K_M","model":"qwen3.6:27b-q4_K_M","size":1},{"model":"llama4:8b"}]}""");
        var models = await HTTPModelSession.OllamaModelsAsync(new Uri("http://localhost:11434/v1/"), _server);
        AssertEx.SequenceEqual(new[] { "qwen3.6:27b-q4_K_M", "llama4:8b" }, models);
        AssertEx.Equal("http://localhost:11434/api/tags", _server.Requests.Last().Url.AbsoluteUri);

        _server.AnswerEverything(StubResponse.Failure(TransportErrorKind.CannotConnectToHost));
        var none = await HTTPModelSession.OllamaModelsAsync(new Uri("http://localhost:11434"), _server);
        AssertEx.SequenceEqual(Array.Empty<string>(), none);
    }

    // MARK: Driving the real AgentController

    private static AgentAction Click(int id) => new AgentAction.Click(new Target.Element(id));

    private (AgentController Controller, TestExecutor Executor, TestUI UI) MakeController(HTTPModelSession session)
    {
        var executor = new TestExecutor();
        var ui = new TestUI();
        var settings = new AgentSettings
        {
            ScreenshotPolicy = ScreenshotPolicy.Auto,
            SettleDelayMs = 0,
            SparseElementThreshold = 5
        };
        var controller = new AgentController(session, new TestPerception(), executor, ui, () => settings);
        return (controller, executor, ui);
    }

    [Fact]
    public async Task TestAgentControllerRunsCommandsAsTheyStream()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("click #3\nlo"), gate,
                SSE.Text("ok\n") + SSE.BlockStop() + SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "done" })));

        var session = MakeSession(recordEvents: false);
        var (controller, executor, ui) = MakeController(session);
        controller.Submit("open safari", InputSource.Typed);

        await TestAsyncWait.WaitUntilAsync(() => executor.Enqueued.Count == 1, "streamed click");
        AssertEx.SequenceEqual(new[] { Click(3) }, executor.Enqueued);
        AssertEx.True(controller.Phase is AgentPhase.Acting);
        AssertEx.Equal(1, _server.ChatRequests.Count);

        gate.Open();
        await TestAsyncWait.WaitUntilAsync(() => controller.Phase is AgentPhase.Idle, "idle");
        AssertEx.SequenceEqual(new[] { Click(3) }, executor.Performed);
        AssertEx.Equal(2, _server.ChatRequests.Count);

        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        string task = Texts(messages[0]).First();
        AssertEx.True(task.StartsWith("<screen", StringComparison.Ordinal));
        AssertEx.True(task.EndsWith("<user>open safari</user>", StringComparison.Ordinal));
        AssertEx.SequenceEqual(new[] { "click #3\nlook\n" }, Texts(messages[1]));
        AssertEx.True(Texts(messages[2]).First().EndsWith("Continue the task. Reply with commands only.", StringComparison.Ordinal));
        AssertEx.Equal(0, ui.Errors.Count);
        AssertEx.NotNull(ui.Metrics.FirstOrDefault()?.FirstActionMs);
    }

    [Fact]
    public async Task TestAgentControllerShowsTheBackendsErrorMessage()
    {
        _config = TransportFixtures.Ollama.MakeConfig(systemPrompt: "SYS");
        _server.EnqueueChat(StubResponse.Failure(TransportErrorKind.CannotConnectToHost));
        var (controller, _, ui) = MakeController(MakeSession(recordEvents: false));
        controller.Submit("open safari", InputSource.Typed);
        await TestAsyncWait.WaitUntilAsync(() => controller.Phase is AgentPhase.Error, "error");
        AssertEx.SequenceEqual(new[] { "Ollama isn't running. Open the Ollama app or run: ollama serve" }, ui.Errors);
    }

    [Fact]
    public async Task TestAgentControllerSteerIsSentAsSoonAsTheInterruptedResultArrives()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(SSE.Start() + SSE.TextBlockStart() + SSE.Text("click #1\n"), gate,
                SSE.Text("click #2\n") + SSE.BlockStop() + SSE.End()),
            StubResponse.Sse(SSE.Reply(new[] { "done" })));

        var session = MakeSession(recordEvents: false);
        var (controller, executor, _) = MakeController(session);
        controller.SteerResultTimeout = TimeSpan.FromSeconds(10);
        controller.Submit("open safari", InputSource.Typed);

        await TestAsyncWait.WaitUntilAsync(() => executor.Enqueued.Count == 1, "first click");
        var steeredAt = DateTimeOffset.UtcNow;
        controller.Submit("actually open mail", InputSource.Typed);

        await TestAsyncWait.WaitUntilAsync(() => _server.ChatRequests.Count == 2, "steer request");
        AssertEx.True((DateTimeOffset.UtcNow - steeredAt).TotalSeconds < 2.0, "sent on the interrupted turn's result, not the timeout");

        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.SequenceEqual(new[] { "click #1\n" }, Texts(messages[1]));
        AssertEx.True(Texts(messages[2]).First().EndsWith("<user>actually open mail</user>", StringComparison.Ordinal));

        await TestAsyncWait.WaitUntilAsync(() => controller.Phase is AgentPhase.Idle, "idle");
        gate.Open();
        await TestAsyncWait.SettleAsync(60);
        AssertEx.SequenceEqual(new[] { Click(1) }, executor.Enqueued);
    }

    private sealed class TestPerception : IPerceiving
    {
        private int _calls;

        public Task<ScreenObservation> ObserveAsync(bool includeScreenshot, CancellationToken ct = default)
        {
            _calls++;
            var rest = Enumerable.Range(0, 20)
                .Select(i => new UIElementInfo(i + 1, "AXButton", Label: $"Button {i + 1}", Frame: new RectD(20, 30 * i, 40, 20)))
                .ToList();
            return Task.FromResult(new ScreenObservation(
                appName: "TestApp",
                windowTitle: $"Window {_calls}",
                canvas: Canvas.Unknown,
                elements: rest,
                screenshotJpeg: includeScreenshot ? new byte[] { 0xFF, 0xD8, 0xFF } : null,
                accessibilityAvailable: true,
                screenRecordingAvailable: true));
        }
    }

    private sealed class TestExecutor : IActionExecuting
    {
        public IActionExecutorDelegate? Delegate { get; set; }
        public bool IsPaused { get; set; }
        public List<AgentAction> Enqueued { get; } = new();
        public List<AgentAction> Performed { get; } = new();
        private readonly List<AgentAction> _queue = new();

        public void Enqueue(AgentAction action)
        {
            Enqueued.Add(action);
            _queue.Add(action);
        }

        public async Task DrainAsync(CancellationToken ct = default)
        {
            while (_queue.Count > 0)
            {
                var action = _queue[0];
                _queue.RemoveAt(0);
                Delegate?.ExecutorWillPerform(action, action.ShortDescription);
                switch (action)
                {
                    case AgentAction.Confirm c:
                        bool approved = Delegate is not null && await Delegate.ExecutorNeedsConfirmationAsync(c.Question);
                        if (!approved)
                        {
                            _queue.Clear();
                            return;
                        }
                        break;
                    case AgentAction.Say s:
                        Delegate?.ExecutorDidSay(s.Text);
                        break;
                }
                Performed.Add(action);
            }
        }

        public void CancelAll() => _queue.Clear();
        public IReadOnlyList<string> TakeFeedback() => Array.Empty<string>();
    }

    private sealed class TestUI : IAgentUI
    {
        public List<string> Errors { get; } = new();
        public List<TurnMetrics> Metrics { get; } = new();

        public void AgentPhaseChanged(AgentPhase phase) { }
        public void AgentActivity(string? text) { }
        public void AgentSaid(string text) { }
        public void AgentError(string text) => Errors.Add(text);
        public Task<bool> AgentConfirmAsync(string question) => Task.FromResult(true);
        public void AgentMetrics(TurnMetrics metrics) => Metrics.Add(metrics);
        public void AgentTaskStarted(string instruction) { }
    }
}
