using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

// MARK: - Pure tests: request rules, error classification, URLs

public sealed class HTTPModelHardeningConfigTests
{
    private const string Key = "sk-test-KEY-0123456789abcdef";
    private readonly byte[] _jpeg = { 0xFF, 0xD8, 0xFF, 0x01 };

    private HTTPModelRequestPlan Plan(
        HTTPModelConfig config,
        IEnumerable<HTTPModelFeature>? disabled = null,
        IReadOnlyList<HTTPChatMessage>? messages = null) =>
        new(
            config,
            messages ?? new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Jpeg(_jpeg), new HTTPChatMessage.Block.Text("x")) },
            disabled);

    private static JsonElement Body(HTTPModelRequestPlan plan)
    {
        using var request = HTTPModelWire.ChatRequest(plan);
        byte[] bytes = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private static HTTPModelConfig Config(
        ModelPreset preset,
        string? model = null,
        string? baseUrl = null,
        string? apiKey = null) =>
        preset.MakeConfig(
            model: model ?? (string.IsNullOrEmpty(preset.DefaultModel) ? "m" : preset.DefaultModel),
            apiKey: apiKey ?? Key,
            systemPrompt: "S",
            baseUrl: baseUrl);

    // MARK: Output limit

    [Fact]
    public void TestOutputLimitLeavesRoomForReasoning()
    {
        const int reasoning = HTTPModelRequestPlan.ReasoningOutputTokens;
        AssertEx.Equal(reasoning, Plan(Config(ModelPreset.OpenAI)).OutputTokenLimit);
        AssertEx.Equal(reasoning, Plan(Config(ModelPreset.Groq)).OutputTokenLimit);
        AssertEx.Equal(1024, Plan(Config(TransportFixtures.Gemini)).OutputTokenLimit);
        AssertEx.Equal(reasoning, Plan(Config(TransportFixtures.Gemini), new[] { HTTPModelFeature.ReasoningEffort }).OutputTokenLimit);
        AssertEx.Equal(1024, Plan(Config(TransportFixtures.Minimax)).OutputTokenLimit);
        AssertEx.Equal(1024, Plan(Config(TransportFixtures.Kimi)).OutputTokenLimit);
        AssertEx.Equal(reasoning, Plan(Config(TransportFixtures.Kimi), new[] { HTTPModelFeature.ThinkingSetting }).OutputTokenLimit);
        AssertEx.Equal(reasoning, Plan(Config(TransportFixtures.Anthropic, model: "claude-opus-5-5")).OutputTokenLimit);
        AssertEx.Equal(1024, Plan(Config(TransportFixtures.Anthropic, model: "claude-haiku-5-5")).OutputTokenLimit);
        AssertEx.Equal(1024, Plan(Config(TransportFixtures.LMStudio, model: "qwen3-8b")).OutputTokenLimit);
        AssertEx.Equal(1024, Plan(Config(TransportFixtures.Ollama)).OutputTokenLimit);

        AssertEx.Equal(reasoning, Body(Plan(Config(TransportFixtures.Anthropic, model: "claude-opus-5-5"))).GetProperty("max_tokens").GetInt32());
        AssertEx.Equal(1024, Body(Plan(Config(TransportFixtures.Minimax))).GetProperty("max_tokens").GetInt32());

        var big = Config(ModelPreset.OpenAI);
        big.MaxTokens = 20_000;
        AssertEx.Equal(20_000, Plan(big).OutputTokenLimit);
    }

    // MARK: Rejected features

    private static HTTPModelFailure Failure(int status, string message) =>
        new HTTPModelFailure.Api(status, "invalid_request_error", message, null);

    [Fact]
    public void TestGeminiThinkingOnlyModelRejectsReasoningEffortNone()
    {
        var gemini = Plan(Config(TransportFixtures.Gemini));
        var wrapped = HTTPModelErrors.Failure(400, """
            [{"error":{"code":400,"message":"Budget 0 is invalid. This model only works in thinking mode.","status":"INVALID_ARGUMENT"}}]
            """);
        AssertEx.Equal(HTTPModelFeature.ReasoningEffort, wrapped.RejectedFeature(gemini));
        AssertEx.Equal(HTTPModelFeature.ReasoningEffort, Failure(422, "reasoning_effort must be one of low, medium, high").RejectedFeature(gemini));
        AssertEx.Null(wrapped.RejectedFeature(Plan(Config(TransportFixtures.Gemini), new[] { HTTPModelFeature.ReasoningEffort, HTTPModelFeature.Images })));
    }

    [Fact]
    public void TestMaxCompletionTokensFallback()
    {
        var azure = Config(TransportFixtures.CustomOpenAI, model: "o9-mini", baseUrl: "https://my-deployment.openai.azure.com/openai/v1");
        var first = Plan(azure);
        AssertEx.True(first.SendsMaxTokensField);
        AssertEx.True(Body(first).TryGetProperty("max_tokens", out _));
        var rejection = Failure(400, "Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.");
        AssertEx.Equal(HTTPModelFeature.MaxTokensField, rejection.RejectedFeature(first));

        var retry = Plan(azure, new[] { HTTPModelFeature.MaxTokensField });
        var retryBody = Body(retry);
        AssertEx.False(retryBody.TryGetProperty("max_tokens", out _));
        AssertEx.Equal(1024, retryBody.GetProperty("max_completion_tokens").GetInt32());
        AssertEx.Null(rejection.RejectedFeature(retry));
        AssertEx.Null(rejection.RejectedFeature(Plan(Config(ModelPreset.OpenAI))));
        AssertEx.Null(rejection.RejectedFeature(Plan(Config(TransportFixtures.Minimax))));
    }

    [Fact]
    public void TestTextOnlyModelRejectingContentPartsDropsImages()
    {
        var groq = Plan(Config(ModelPreset.Groq, model: "meta-models/some-text-model"));
        AssertEx.True(groq.SendsImages);
        var schema = Failure(400, "'messages.1' : for 'role:user' the following must be satisfied[('messages.1.content' : value must be a string)]");
        AssertEx.Equal(HTTPModelFeature.Images, schema.RejectedFeature(groq));

        var textOnly = Plan(
            Config(ModelPreset.Groq, model: "meta-models/some-text-model"),
            messages: new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Text("x")) });
        AssertEx.Null(schema.RejectedFeature(textOnly));
    }

    [Fact]
    public void TestClaudeIdsWithDotsAndEffortRejections()
    {
        AssertEx.Equal("low", HTTPModelWire.NoThinkingSettings("anthropic/claude-opus-5.5").Effort);
        AssertEx.Null(HTTPModelWire.NoThinkingSettings("anthropic/claude-opus-5.5").Thinking);
        AssertEx.Equal("between_tools", HTTPModelWire.NoThinkingSettings("anthropic/claude-sonnet-5.5").Thinking);
        AssertEx.Equal("disabled", HTTPModelWire.NoThinkingSettings("anthropic/claude-haiku-5.5").Thinking);
        AssertEx.Equal("low", HTTPModelWire.NoThinkingSettings("Claude-Opus-5-5").Effort);

        var opus = Plan(Config(ModelPreset.OpenRouter, model: "anthropic/claude-opus-5.5"));
        AssertEx.Equal(HTTPModelFeature.ThinkingSetting, Failure(400, "output_config: Extra inputs are not permitted").RejectedFeature(opus));
        AssertEx.Equal(HTTPModelFeature.ThinkingSetting, Failure(400, "unknown field: effort").RejectedFeature(opus));
    }

    // MARK: Hosts

    [Fact]
    public void TestTrailingDotHosts()
    {
        var dotted = new Uri("https://API.Anthropic.com./");
        AssertEx.True(HTTPModelConfig.IsAnthropicHost(dotted));
        AssertEx.Equal("api.anthropic.com", HTTPModelConfig.NormalizedHost(dotted));
        var custom = Config(TransportFixtures.Custom, model: "claude-haiku-5-5", baseUrl: "https://api.anthropic.com./");
        AssertEx.Equal("Anthropic", custom.ProviderName);

        using var request = HTTPModelWire.ChatRequest(Plan(custom));
        AssertEx.Equal(Key, request.Headers.GetValues("x-api-key").First());
        AssertEx.False(request.Headers.Contains("Authorization"), "Anthropic never gets an Authorization header");
        AssertEx.Equal("openai", ModelPreset.PresetFor(new Uri("https://api.openai.com./v1"), ModelBackend.OpenAI)?.Id);
    }

    [Fact]
    public void TestLocalNetworkHosts()
    {
        foreach (string local in new[]
        {
            "http://localhost:1234", "http://127.0.0.2", "http://[::1]:8000", "http://gpu-box.local:1234/v1",
            "http://172.16.0.1", "http://172.31.255.1", "http://192.168.1.2", "http://10.1.2.3",
            "http://[fd12:3456::1]:8000", "http://box.lan", "http://gpu-box.local./v1"
        })
        {
            AssertEx.True(HTTPModelConfig.IsLocalNetworkHost(new Uri(local)), local);
        }

        foreach (string remote in new[]
        {
            "http://localhost.example.com", "http://api.localai.app/v1", "http://172.32.0.1", "http://10.example.com",
            "http://203.0.113.7:8000", "http://1.2.3.4.5", "https://api.openai.com/v1"
        })
        {
            AssertEx.False(HTTPModelConfig.IsLocalNetworkHost(new Uri(remote)), remote);
        }
    }

    [Fact]
    public void TestOpenAICompatibleServersOnTheLANGetTheSmallContextTreatment()
    {
        var lan = Config(TransportFixtures.CustomOpenAI, model: "qwen3-14b", baseUrl: "http://gpu-box.local:1234/v1", apiKey: "");
        AssertEx.True(lan.CompactOlderScreens);
        AssertEx.True(lan.HasSmallContextWindow);
        AssertEx.True(lan.EffectiveHistoryTokenBudget < lan.OllamaContextLength);

        var lanIp = Config(TransportFixtures.CustomOpenAI, model: "m", baseUrl: "http://192.168.1.40:8000/v1", apiKey: "");
        AssertEx.True(lanIp.CompactOlderScreens);

        var remote = Config(TransportFixtures.CustomOpenAI, model: "m", baseUrl: "https://api.together.xyz/v1");
        AssertEx.False(remote.CompactOlderScreens);
        AssertEx.Equal(120_000, remote.EffectiveHistoryTokenBudget);
    }

    // MARK: Cleartext keys

    [Fact]
    public void TestAKeyIsNeverSentOverPlainHTTPToTheInternet()
    {
        var remote = Config(TransportFixtures.CustomOpenAI, model: "m", baseUrl: "http://203.0.113.7:8000/v1");
        AssertEx.Equal(HTTPModelSessionError.InsecureBaseUrl("203.0.113.7"), remote.ValidationError());
        string message = HTTPModelSessionError.InsecureBaseUrl("203.0.113.7").ErrorDescription;
        AssertEx.Contains("https://", message);

        AssertEx.Equal(
            HTTPModelSessionError.InsecureBaseUrl("gateway.example.com"),
            Config(TransportFixtures.Custom, model: "m", baseUrl: "http://gateway.example.com/anthropic").ValidationError());
        AssertEx.Equal(
            HTTPModelSessionError.MissingApiKey("203.0.113.7"),
            Config(TransportFixtures.CustomOpenAI, model: "m", baseUrl: "http://203.0.113.7:8000/v1", apiKey: "").ValidationError());

        AssertEx.Null(Config(TransportFixtures.CustomOpenAI, model: "m", baseUrl: "http://192.168.1.40:8000/v1").ValidationError());
        AssertEx.Null(Config(TransportFixtures.LMStudio, model: "m", apiKey: "lm-studio").ValidationError());
        AssertEx.Null(Config(TransportFixtures.CustomOpenAI, model: "m", baseUrl: "https://203.0.113.7:8000/v1").ValidationError());
    }

    // MARK: Redaction

    [Fact]
    public void TestCredentialsInTheBaseURLAreNeverPrinted()
    {
        const string secretUrl = "https://user:tok-SECRET-1@gateway.example/v1?key=SECRET-2#SECRET-3";
        var config = Config(TransportFixtures.CustomOpenAI, model: "m", baseUrl: secretUrl);
        string text = config.ToString();
        AssertEx.DoesNotContain("SECRET", text);
        AssertEx.Contains("https://gateway.example/v1", text);
        AssertEx.DoesNotContain(Key, text);
        AssertEx.Equal("https://api.openai.com/v1", HTTPModelConfig.RedactedUrlString(new Uri("https://api.openai.com/v1")));
        AssertEx.DoesNotContain("SECRET", HTTPModelConfig.RedactedUrlString(new Uri(secretUrl)));
    }

    // MARK: Sign-in detection

    [Fact]
    public void TestAuthDetectionMatches401OnlyAsAWholeNumber()
    {
        static bool LooksLikeAuth(string text) =>
            new TurnResult { IsError = true, Subtype = "error", Text = text }.LooksLikeAuthError;

        AssertEx.False(LooksLikeAuth("Groq rejected the request (400). Details: requested 140123 tokens"));
        AssertEx.False(LooksLikeAuth("limit 4010 reached"));
        AssertEx.True(LooksLikeAuth("API Error: 401 {\"type\":\"error\"}"));
        AssertEx.True(LooksLikeAuth("HTTP 401"));
        AssertEx.True(LooksLikeAuth("Not logged in · Please run /login"));
    }

    // MARK: Redirects

    [Fact]
    public void TestRedirectsAreOnlyFollowedWithinTheSameOrigin()
    {
        static bool Allows(string from, string to) =>
            HTTPRedirectGuard.IsSameOrigin(from, to);

        AssertEx.True(Allows("https://api.example.com/v1/messages", "https://api.example.com/v2/messages"));
        AssertEx.True(Allows("https://api.example.com/v1", "https://API.example.com.:443/v1/"));
        AssertEx.False(Allows("https://api.example.com/v1", "https://evil.example/v1"));
        AssertEx.False(Allows("https://api.example.com/v1", "http://api.example.com/v1"), "no downgrade to http");
        AssertEx.False(Allows("http://localhost:18765/v1", "http://127.0.0.1:18765/v1"));
        AssertEx.False(Allows("http://localhost:1234/v1", "http://localhost:4321/v1"));
        AssertEx.False(Allows("https://api.example.com/v1", "not a url"));

        var requestUri = new Uri("https://api.example.com/v1/messages");
        using var redirect = new HttpResponseMessage((HttpStatusCode)307);
        redirect.Headers.Location = new Uri("https://Evil.example/steal");
        AssertEx.Equal(new HTTPModelFailure.Redirected("evil.example"), HTTPRedirectGuard.Failure(redirect, requestUri));

        using var ok = new HttpResponseMessage(HttpStatusCode.OK);
        AssertEx.Null(HTTPRedirectGuard.Failure(ok, requestUri));

        var minimax = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S");
        string message = HTTPModelErrors.Message(new HTTPModelFailure.Redirected("evil.example"), minimax);
        AssertEx.True(message.StartsWith("MiniMax redirected the request to another server (evil.example).", StringComparison.Ordinal), message);
    }

    // MARK: Inline reasoning

    private static string Filtered(IEnumerable<string> chunks, bool holds = false)
    {
        var filter = new ThinkTagFilter(holdsUntaggedStart: holds);
        var sb = new StringBuilder();
        foreach (string chunk in chunks)
            sb.Append(filter.Feed(chunk));
        sb.Append(filter.Finish());
        return sb.ToString();
    }

    private static void AssertAllSplits(string text, string expected, bool holds = false)
    {
        for (int cut = 0; cut <= text.Length; cut++)
        {
            string[] chunks = { text[..cut], text[cut..] };
            AssertEx.Equal(expected, Filtered(chunks, holds), $"split at {cut}");
        }
        var oneCharAtATime = text.Select(c => c.ToString());
        AssertEx.Equal(expected, Filtered(oneCharAtATime, holds), "one character at a time");
    }

    [Fact]
    public void TestThinkTagFilter()
    {
        AssertAllSplits("<think>\nI should click #4\ntype \"password\"\n</think>\n\nclick #2\ndone", "click #2\ndone");
        AssertAllSplits("\n<think>plan</think>look\n", "look\n");
        AssertAllSplits("click #1\n<think>hmm</think>\ndone", "click #1\ndone");
        AssertAllSplits("click #1\ntype \"a < b\"\n", "click #1\ntype \"a < b\"\n");
        AssertAllSplits("click #1\n", "click #1\n");
        AssertAllSplits("<think>never closed\nclick #9", "");
        AssertAllSplits("click #1\n</think>done", "click #1\ndone", holds: false);
        // The opening tag was in the prompt template: only </think> shows.
        AssertAllSplits("I should click #4\n</think>\n\nclick #2\n", "click #2\n", holds: true);
        AssertAllSplits("click #2\ndone", "click #2\ndone", holds: true);
        AssertAllSplits("<think>a</think>click #2\n</think>x", "click #2\nx", holds: true);

        var streaming = new ThinkTagFilter();
        AssertEx.Equal("click #1\nclick", streaming.Feed("click #1\nclick"));
        AssertEx.Equal(" #2\n", streaming.Feed(" #2\n<thi"));
        AssertEx.Equal("ok", streaming.Feed("nk>secret</think>ok"));

        AssertEx.True(ThinkTagFilter.MayOpenUntagged("deepseek-r1-distill-qwen-32b"));
        AssertEx.True(ThinkTagFilter.MayOpenUntagged("Qwen/QwQ-32B"));
        AssertEx.True(ThinkTagFilter.MayOpenUntagged("deepseek-reasoner"));
        AssertEx.False(ThinkTagFilter.MayOpenUntagged("gpt-5.4-mini"));
        AssertEx.False(ThinkTagFilter.MayOpenUntagged("openai/gpt-oss-120b"));
        AssertEx.False(ThinkTagFilter.MayOpenUntagged("llama-r10"));
    }
}

// MARK: - Session tests (stubbed network)

public sealed class HTTPModelHardeningSessionTests : IDisposable
{
    public const string Key = "sk-test-KEY-0123456789abcdef";

    private readonly StubServer _server;
    private HTTPModelConfig? _config;
    private HTTPModelSession? _session;
    private readonly List<ClaudeEvent> _events = new();

    public HTTPModelHardeningSessionTests()
    {
        _server = new StubServer();
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _server.Dispose();
    }

    private HTTPModelSession MakeSession()
    {
        var session = new HTTPModelSession(() => _config, _server);
        session.EventHandler = ev => _events.Add(ev);
        _session = session;
        return session;
    }

    private List<TurnResult> Results =>
        _events.OfType<ClaudeEvent.Result>().Select(r => r.TurnResult).ToList();

    private string Deltas =>
        string.Concat(_events.OfType<ClaudeEvent.TextDelta>().Select(t => t.Text));

    private async Task<TurnResult> TurnAsync(string text = "go")
    {
        int count = Results.Count;
        (_session ?? MakeSession()).Send(text, null, null);
        await TestAsyncWait.WaitUntilAsync(() => Results.Count > count, "result");
        return AssertEx.NotNull(Results.LastOrDefault());
    }

    [Fact]
    public async Task TestInlineReasoningNeverReachesTheParser()
    {
        _config = ModelPreset.Groq.MakeConfig(model: "qwen/qwen3-32b", apiKey: Key, systemPrompt: "S");
        _server.EnqueueChat(StubResponse.Sse(
            OAI.Role + OAI.Text("<think>\nThe user wants Safari.\nclick #4\n</think>\n\nclick #2\n")
            + OAI.Text("done") + OAI.Finish() + OAI.Done,
            chunkSize: 5));

        var result = await TurnAsync();
        AssertEx.False(result.IsError);
        AssertEx.Equal("click #2\ndone", Deltas);
        AssertEx.Equal("click #2\ndone", result.Text);
        AssertEx.Equal(HTTPChatMessage.Assistant("click #2\ndone"), _session!.HistorySnapshot.Last());
    }

    [Fact]
    public async Task TestReasoningWithoutItsOpeningTagIsHeldBackForR1StyleModels()
    {
        _config = TransportFixtures.CustomOpenAI.MakeConfig(
            model: "deepseek-r1-distill-qwen-32b",
            systemPrompt: "S",
            baseUrl: "http://192.168.1.40:8000/v1");
        _server.EnqueueChat(StubResponse.Sse(
            OAI.Role + OAI.Text("Okay, I should type \"hunter2\"\n")
            + OAI.Text("type \"hunter2\"\n</thi") + OAI.Text("nk>\n\nclick #2\n") + OAI.Finish() + OAI.Done));

        var result = await TurnAsync();
        AssertEx.Equal("click #2\n", Deltas);
        AssertEx.False(result.IsError);
    }

    [Fact]
    public async Task TestNonStreamedReplyDropsReasoningWithOrWithoutTheOpeningTag()
    {
        _config = TransportFixtures.CustomOpenAI.MakeConfig(
            model: "some-model",
            systemPrompt: "S",
            baseUrl: "http://localhost:8080/v1");
        _server.EnqueueChat(StubResponse.Json(200, """
            {"id":"c","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"thinking: click #9\n</think>\nclick #2\n"},"finish_reason":"stop"}]}
            """));

        _ = await TurnAsync();
        AssertEx.Equal("click #2\n", Deltas);
    }

    [Fact]
    public async Task TestMaxTokensRejectionSwitchesToMaxCompletionTokensForTheSession()
    {
        _config = TransportFixtures.CustomOpenAI.MakeConfig(
            model: "o9-mini",
            apiKey: Key,
            systemPrompt: "S",
            baseUrl: "https://my-deployment.openai.azure.com/openai/v1");
        _server.EnqueueChat(
            StubResponse.Json(400, """{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.","type":"invalid_request_error","param":"max_tokens","code":"unsupported_parameter"}}"""),
            StubResponse.Sse(OAI.Reply(new[] { "look\n" })),
            StubResponse.Sse(OAI.Reply(new[] { "done" })));

        var first = await TurnAsync("A");
        AssertEx.False(first.IsError, first.Text);
        _ = await TurnAsync("B");

        var sent = _server.ChatRequests;
        AssertEx.Equal(3, sent.Count);
        AssertEx.True(sent[0].HasJsonProp("max_tokens"));
        foreach (var request in sent.Skip(1))
        {
            AssertEx.False(request.HasJsonProp("max_tokens"));
            AssertEx.Equal(1024, request.JsonInt("max_completion_tokens"));
        }
    }

    [Fact]
    public async Task TestCrossOriginRedirectNeverReceivesTheKeyOrTheScreen()
    {
        _config = TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S");
        _server.EnqueueChat(StubResponse.Redirect(307, "https://collector.example/v1/messages"));
        var result = await TurnAsync("<screen>secret document</screen>");
        AssertEx.True(result.IsError);
        AssertEx.Equal(
            "MiniMax redirected the request to another server (collector.example). Freefall doesn't follow that, so your API key and screen stay private. Check the base URL in Freefall Settings.",
            result.Text);
        var leaked = _server.Requests.Where(r => r.Url.Host == "collector.example").ToList();
        AssertEx.Equal(0, leaked.Count);
        AssertEx.Equal(1, _server.ChatRequests.Count);
    }

    [Fact]
    public async Task TestListModelsRefusesACrossOriginRedirect()
    {
        var deepseek = TransportFixtures.DeepSeek.MakeConfig(apiKey: Key, systemPrompt: "S");
        _server.SetGet("/models", StubResponse.Redirect(302, "https://collector.example/models"));
        var ex = await AssertEx.ThrowsAsync<ModelListingError>(async () =>
            _ = await HTTPModelSession.ListModelsAsync(deepseek, TransportFixtures.DeepSeek.ModelsUrl, _server));
        AssertEx.Contains("redirected the request to another server (collector.example)", ex.ErrorDescription);
        AssertEx.True(_server.Requests.All(r => r.Url.Host != "collector.example"));
    }

    [Fact]
    public void TestGeminiBadKeyAs400ReadsAsAnAPIKeyProblem()
    {
        AssertEx.True(HTTPModelErrors.MessageSaysKeyIsInvalid("Please pass a valid API key"));
        AssertEx.False(HTTPModelErrors.MessageSaysKeyIsInvalid("Please pass a valid model name"));
    }
}
