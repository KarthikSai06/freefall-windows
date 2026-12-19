using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

// MARK: - Pure configuration, wire and decoding tests

public sealed class HTTPModelOpenAIConfigTests
{
    private const string Key = "sk-test-KEY-0123456789abcdef";

    private static HttpRequestMessage MakeRequest(HTTPModelConfig config, IReadOnlyList<HTTPChatMessage>? messages = null) =>
        HTTPModelWire.ChatRequest(new HTTPModelRequestPlan(
            config,
            messages ?? new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Text("hi")) }));

    private static JsonElement Body(HttpRequestMessage request)
    {
        if (request.Content is null) return default;
        byte[] bytes = request.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private static string BodyText(HttpRequestMessage request)
    {
        if (request.Content is null) return "";
        byte[] bytes = request.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? HeaderValue(HttpRequestMessage request, string name)
    {
        if (request.Headers.TryGetValues(name, out var values))
            return string.Join(", ", values);
        if (request.Content is not null && request.Content.Headers.TryGetValues(name, out var contentValues))
            return string.Join(", ", contentValues);
        return null;
    }

    [Fact]
    public void TestEveryPresetBuildsAValidConfigWithTheExpectedEndpointAndAuth()
    {
        var expected = new Dictionary<string, (string Url, bool SendsXKey, bool SendsBearer)>(StringComparer.Ordinal)
        {
            ["openrouter"] = ("https://openrouter.ai/api/v1/messages", false, true),
            ["openai"] = ("https://api.openai.com/v1/chat/completions", false, true),
            ["gemini"] = ("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", false, true),
            ["groq"] = ("https://api.groq.com/openai/v1/chat/completions", false, true),
        };

        var presetIds = ModelPreset.All.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        AssertEx.True(presetIds.SetEquals(expected.Keys));
        AssertEx.Equal(ModelPreset.All.Count, presetIds.Count);

        foreach (var preset in ModelPreset.All)
        {
            string model = string.IsNullOrEmpty(preset.DefaultModel) ? "test-model" : preset.DefaultModel;
            var config = preset.MakeConfig(model: model, apiKey: Key, systemPrompt: "S");
            AssertEx.Null(config.ValidationError(), preset.Id);
            AssertEx.Equal(preset.Backend, config.Backend, preset.Id);
            AssertEx.Equal(preset, ModelPreset.Preset(preset.Id));
            AssertEx.False(string.IsNullOrEmpty(preset.SetupNote), preset.Id);
            if (preset.Models.Count > 0)
                AssertEx.True(preset.Models.Contains(preset.DefaultModel), preset.Id);
            if (preset.NeedsApiKey && !preset.AllowsCustomBaseUrl)
                AssertEx.NotNull(preset.KeyPageUrl, preset.Id);

            using var request = MakeRequest(config);
            var (url, sendsXKey, sendsBearer) = expected[preset.Id];
            AssertEx.Equal(url, request.RequestUri?.AbsoluteUri, preset.Id);
            AssertEx.Equal(HttpMethod.Post, request.Method);
            AssertEx.Equal(sendsXKey ? Key : null, HeaderValue(request, "x-api-key"), preset.Id);
            AssertEx.Equal(sendsBearer ? $"Bearer {Key}" : null, HeaderValue(request, "Authorization"), preset.Id);

            var body = Body(request);
            AssertEx.Equal(model, body.GetProperty("model").GetString(), preset.Id);
            AssertEx.True(body.GetProperty("stream").GetBoolean(), preset.Id);
            AssertEx.NotNull(HTTPModelWire.WarmUpRequest(config), preset.Id);
        }
    }

    [Fact]
    public void TestAnthropicNeverReceivesAnAuthorizationHeader()
    {
        foreach (var style in Enum.GetValues<ApiKeyHeader>())
        {
            var config = TransportFixtures.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "S");
            config.ApiKeyHeader = style;
            config.ExtraHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer smuggled",
                ["X-Title"] = "Freefall"
            };
            using var request = MakeRequest(config);
            AssertEx.Null(HeaderValue(request, "Authorization"), style.ToString());
            AssertEx.Equal(Key, HeaderValue(request, "x-api-key"));
            AssertEx.Equal("Freefall", HeaderValue(request, "X-Title"));
        }

        // Even through the OpenAI-compatible backend and the model list.
        var openAIStyle = new HTTPModelConfig(
            ModelBackend.OpenAI,
            new Uri("https://api.anthropic.com/v1/"),
            model: "claude-haiku-5-5",
            apiKey: Key,
            systemPrompt: "S");
        using (var req = MakeRequest(openAIStyle))
            AssertEx.Null(HeaderValue(req, "Authorization"));

        using var list = HTTPModelWire.ModelsRequest(TransportFixtures.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "S"), (Uri?)null);
        AssertEx.Null(HeaderValue(list, "Authorization"));
        AssertEx.Equal(Key, HeaderValue(list, "x-api-key"));
        AssertEx.Equal(ApiKeyHeader.XApiKey, ApiKeyHeaderExtensions.DefaultHeader(new Uri("https://api.anthropic.com")));
        AssertEx.Equal(ApiKeyHeader.Both, ApiKeyHeaderExtensions.DefaultHeader(new Uri("https://gw.example.org")));
    }

    [Fact]
    public void TestAPIKeyHeaderStylesAndEmptyKeys()
    {
        var @base = new Uri("https://gw.example.org/anthropic");
        var cases = new (ApiKeyHeader Style, string? XKey, string? Bearer)[]
        {
            (ApiKeyHeader.XApiKey, Key, null),
            (ApiKeyHeader.Bearer, null, $"Bearer {Key}"),
            (ApiKeyHeader.Both, Key, $"Bearer {Key}")
        };
        foreach (var (style, xKey, bearer) in cases)
        {
            var config = new HTTPModelConfig(
                ModelBackend.AnthropicApi,
                @base,
                model: "m",
                apiKey: $"  {Key}\n",
                systemPrompt: "S",
                apiKeyHeader: style);
            using var request = MakeRequest(config);
            AssertEx.Equal(xKey, HeaderValue(request, "x-api-key"), style.ToString());
            AssertEx.Equal(bearer, HeaderValue(request, "Authorization"), style.ToString());
            AssertEx.Equal("2023-06-01", HeaderValue(request, "anthropic-version"));
        }

        AssertEx.Equal(
            ApiKeyHeader.Both,
            new HTTPModelConfig(ModelBackend.AnthropicApi, @base, model: "m", systemPrompt: "S").ApiKeyHeader);

        var keyless = TransportFixtures.LMStudio.MakeConfig(model: "qwen", systemPrompt: "S");
        using var keylessReq = MakeRequest(keyless);
        AssertEx.Null(HeaderValue(keylessReq, "Authorization"), "no empty bearer token");
        AssertEx.Null(HeaderValue(keylessReq, "x-api-key"));
    }

    [Fact]
    public void TestExtraHeadersCantReplaceAuthOrContentHeaders()
    {
        var config = ModelPreset.OpenRouter.MakeConfig(apiKey: Key, systemPrompt: "S");
        AssertEx.Equal("https://github.com/KarthikSai06/freefall-windows", config.ExtraHeaders["HTTP-Referer"]);
        AssertEx.Equal("Freefall", config.ExtraHeaders["X-Title"]);
        AssertEx.Equal(2, config.ExtraHeaders.Count);

        config.ExtraHeaders = new Dictionary<string, string>(config.ExtraHeaders)
        {
            ["Authorization"] = "Bearer other",
            ["content-type"] = "text/plain",
            ["X-Custom"] = "1"
        };

        using var request = MakeRequest(config);
        AssertEx.Equal($"Bearer {Key}", HeaderValue(request, "Authorization"));
        AssertEx.Equal("application/json", HeaderValue(request, "content-type"));
        AssertEx.Equal("https://github.com/KarthikSai06/freefall-windows", HeaderValue(request, "HTTP-Referer"));
        AssertEx.Equal("Freefall", HeaderValue(request, "X-Title"));
        AssertEx.Equal("1", HeaderValue(request, "X-Custom"));
        AssertEx.Null(HeaderValue(request, "x-api-key"));
    }

    [Fact]
    public void TestConfigNeverPrintsTheKeyOrHeaderValues()
    {
        var config = ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "S");
        config.ExtraHeaders = new Dictionary<string, string> { ["X-Secret"] = "header-secret-value" };
        string text = config.ToString();
        AssertEx.DoesNotContain(Key, text);
        AssertEx.DoesNotContain("0123456789", text);
        AssertEx.DoesNotContain("header-secret-value", text);
    }

    [Fact]
    public void TestOpenAIEndpointNormalization()
    {
        static string Chat(string s) => HTTPModelWire.OpenAIChatUrl(new Uri(s)).AbsoluteUri;
        AssertEx.Equal("https://api.openai.com/v1/chat/completions", Chat("https://api.openai.com/v1"));
        AssertEx.Equal("https://api.openai.com/v1/chat/completions", Chat("https://api.openai.com/v1/"));
        AssertEx.Equal("https://api.openai.com/v1/chat/completions", Chat("https://api.openai.com/v1/chat/completions"));
        AssertEx.Equal("https://api.openai.com/v1/chat/completions", Chat("https://api.openai.com/v1/chat/completions/"));
        AssertEx.Equal("http://localhost:1234/v1/chat/completions", Chat("http://localhost:1234"));
        AssertEx.Equal(
            "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
            Chat("https://generativelanguage.googleapis.com/v1beta/openai/"));

        static string Models(string s) => HTTPModelWire.OpenAIModelsUrl(new Uri(s)).AbsoluteUri;
        AssertEx.Equal("https://api.groq.com/openai/v1/models", Models("https://api.groq.com/openai/v1"));
        AssertEx.Equal("https://api.openai.com/v1/models", Models("https://api.openai.com/v1/chat/completions"));
        AssertEx.Equal("http://127.0.0.1:1234/v1/models", Models("http://127.0.0.1:1234/"));

        static string AnthropicModels(string s) => HTTPModelWire.AnthropicModelsUrl(new Uri(s)).AbsoluteUri;
        AssertEx.Equal("https://api.anthropic.com/v1/models", AnthropicModels("https://api.anthropic.com"));
        AssertEx.Equal("https://api.minimax.io/anthropic/v1/models", AnthropicModels("https://api.minimax.io/anthropic/"));
        AssertEx.Equal("https://gw.example.org/v1/models", AnthropicModels("https://gw.example.org/v1/messages"));
    }

    [Fact]
    public void TestOpenAIBodyPerProvider()
    {
        var messages = new[]
        {
            HTTPChatMessage.User(new HTTPChatMessage.Block.Text("A")),
            HTTPChatMessage.Assistant("look\n"),
            HTTPChatMessage.User(new HTTPChatMessage.Block.Text("B"))
        };

        using var openaiReq = MakeRequest(ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "SYS"), messages);
        var openai = Body(openaiReq);
        AssertEx.Equal(HTTPModelRequestPlan.ReasoningOutputTokens, openai.GetProperty("max_completion_tokens").GetInt32());
        AssertEx.False(openai.TryGetProperty("max_tokens", out _));
        AssertEx.True(openai.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        AssertEx.Equal("low", openai.GetProperty("reasoning_effort").GetString());
        AssertEx.False(openai.TryGetProperty("temperature", out _));
        AssertEx.False(openai.TryGetProperty("thinking", out _));

        var sent = openai.GetProperty("messages").EnumerateArray().ToList();
        AssertEx.SequenceEqual(new[] { "system", "user", "assistant", "user" }, sent.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.SequenceEqual(new[] { "SYS", "A", "look\n", "B" }, sent.Select(m => m.GetProperty("content").GetString()!));

        using var groqReq = MakeRequest(ModelPreset.Groq.MakeConfig(apiKey: Key, systemPrompt: "SYS"), messages);
        var groq = Body(groqReq);
        AssertEx.Equal(HTTPModelRequestPlan.ReasoningOutputTokens, groq.GetProperty("max_tokens").GetInt32());
        AssertEx.False(groq.TryGetProperty("max_completion_tokens", out _));
        AssertEx.False(groq.TryGetProperty("stream_options", out _));
        AssertEx.Equal("low", groq.GetProperty("reasoning_effort").GetString());

        using var geminiReq = MakeRequest(TransportFixtures.Gemini.MakeConfig(apiKey: Key, systemPrompt: "SYS"), messages);
        var gemini = Body(geminiReq);
        AssertEx.Equal("none", gemini.GetProperty("reasoning_effort").GetString());
        AssertEx.False(gemini.TryGetProperty("stream_options", out _));

        var local = TransportFixtures.LMStudio.MakeConfig(model: "qwen3-8b", systemPrompt: "SYS");
        local.Temperature = 0.3;
        using (var localReq = MakeRequest(local, messages))
        {
            var lmstudio = Body(localReq);
            AssertEx.False(lmstudio.TryGetProperty("reasoning_effort", out _));
            AssertEx.ApproxEqual(0.3, lmstudio.GetProperty("temperature").GetDouble());
        }
        local.Temperature = double.PositiveInfinity;
        using (var infReq = MakeRequest(local, messages))
            AssertEx.False(Body(infReq).TryGetProperty("temperature", out _));

        var openRouterOpenAI = new HTTPModelConfig(
            ModelBackend.OpenAI,
            new Uri("https://openrouter.ai/api/v1"),
            model: "x/y",
            apiKey: Key,
            systemPrompt: "S");
        using var orReq = MakeRequest(openRouterOpenAI);
        AssertEx.True(Body(orReq).GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public void TestOpenAIImagePartsAndTextOnlyModels()
    {
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0x09 };
        var messages = new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Jpeg(jpeg), new HTTPChatMessage.Block.Text("open safari")) };
        var config = ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "SYS");
        AssertEx.True(config.SendsImages);

        using var req = MakeRequest(config, messages);
        var sent = Body(req).GetProperty("messages").EnumerateArray().ToList();
        var parts = sent[1].GetProperty("content").EnumerateArray().ToList();
        AssertEx.Equal(2, parts.Count);
        AssertEx.Equal("image_url", parts[0].GetProperty("type").GetString());
        AssertEx.Equal("data:image/jpeg;base64," + Convert.ToBase64String(jpeg), parts[0].GetProperty("image_url").GetProperty("url").GetString());
        AssertEx.Equal("text", parts[1].GetProperty("type").GetString());
        AssertEx.Equal("open safari", parts[1].GetProperty("text").GetString());

        var textOnly = ModelPreset.Groq.MakeConfig(apiKey: Key, systemPrompt: "SYS");
        AssertEx.False(textOnly.SendsImages, "gpt-oss can't read images");
        AssertEx.True(ModelPreset.Groq.MakeConfig(model: "meta-models/muse-spark-open", apiKey: Key, systemPrompt: "S").SendsImages);
        AssertEx.False(TransportFixtures.DeepSeek.MakeConfig(apiKey: Key, systemPrompt: "S").SendsImages);
        AssertEx.False(ModelPreset.Groq.MakeConfig(model: "OpenAI/GPT-OSS-20B", apiKey: Key, systemPrompt: "S").SendsImages);

        using var textOnlyReq = MakeRequest(textOnly, messages);
        var replaced = Body(textOnlyReq).GetProperty("messages").EnumerateArray().ToList();
        AssertEx.Equal(HTTPModelHistory.ImageUnsupportedNote + "\n\nopen safari", replaced[1].GetProperty("content").GetString());
        AssertEx.Equal("(A screenshot was taken but this model can't see images; use the element list.)", HTTPModelHistory.ImageUnsupportedNote);

        // The same replacement on the Anthropic and Ollama wires.
        using var deepseekReq = MakeRequest(TransportFixtures.DeepSeek.MakeConfig(apiKey: Key, systemPrompt: "S"), messages);
        string dsBody = BodyText(deepseekReq);
        AssertEx.DoesNotContain("\"image\"", dsBody);
        AssertEx.Contains("can't see images", dsBody);

        var ollama = TransportFixtures.Ollama.MakeConfig(systemPrompt: "S");
        ollama.SendsImages = false;
        using var ollamaReq = MakeRequest(ollama, messages);
        var ollamaMsgs = Body(ollamaReq).GetProperty("messages").EnumerateArray().ToList();
        AssertEx.False(ollamaMsgs[1].TryGetProperty("images", out _));
    }

    [Fact]
    public void TestPresetLookupByURL()
    {
        foreach (var preset in ModelPreset.All)
            AssertEx.Equal(preset, ModelPreset.PresetFor(new Uri(preset.BaseUrl + "/"), preset.Backend));
        AssertEx.Null(ModelPreset.PresetFor(new Uri("https://api.example.com/v1"), ModelBackend.OpenAI));
        AssertEx.Null(ModelPreset.PresetFor(new Uri("http://localhost:11434"), ModelBackend.Ollama));
    }

    private sealed class GooglePages : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            AssertEx.Equal(Key, HeaderValue(request, "x-goog-api-key"));
            AssertEx.Null(request.Headers.Authorization);
            string cursor = Calls++ == 0 ? "" : "&pageToken=a%2Fb%2Bc";
            AssertEx.Equal(GeminiModels.Catalog + cursor, request.RequestUri?.AbsoluteUri);
            var json = Calls == 1
                ? """{"models":[{"name":"models/gemini-future"},{"name":"models/gemini-embedding-001"}],"nextPageToken":"a/b+c"}"""
                : """{"models":[{"name":"models/gemini-future"},{"name":"models/gemma-latest"}]}""";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { RequestMessage = request, Content = new StringContent(json) });
        }
    }

    [Fact]
    public async Task GeminiListsEveryPageWithoutLosingSpecializedModels()
    {
        var preset = ModelPreset.Gemini;
        using var pages = new GooglePages();
        var config = preset.MakeConfig(model: "models/gemini-future", apiKey: Key);
        var models = await HTTPModelSession.ListModelsAsync(config, preset.ModelsUrl, pages);
        AssertEx.Equal(2, pages.Calls);
        AssertEx.SequenceEqual(new[] { "gemini-embedding-001", "gemini-future", "gemma-latest" }, models);
        AssertEx.True(config.SendsImages);
        AssertEx.Equal("gemini-future", config.Model);
        AssertEx.True(preset.SupportsChat(config.Model));
        AssertEx.False(preset.SupportsChat(models[0]));
        AssertEx.Null(preset.MakeConfig("gemma-latest").ReasoningEffort);
        AssertEx.False(CodexCLI.LoginEnvironment(new Dictionary<string,string> { ["GEMINI_API_KEY"] = Key }).ContainsKey("GEMINI_API_KEY"));
    }

    [Fact]
    public void TestPresetFlags()
    {
        AssertEx.True(ModelPreset.All.All(p => !p.AllowsCustomBaseUrl && !p.IsLocal && p.NeedsApiKey));
        AssertEx.Equal("low", ModelPreset.OpenAI.ReasoningEffort);
        AssertEx.Equal("low", ModelPreset.Groq.ReasoningEffort);
        AssertEx.Equal("none", TransportFixtures.Gemini.ReasoningEffort);
        AssertEx.SequenceEqual(new[] { "openai", "gemini", "groq" }, ModelPreset.All.Where(p => p.ReasoningEffort is not null).Select(p => p.Id));
        AssertEx.Equal(ApiKeyHeader.Bearer, TransportFixtures.Kimi.ApiKeyHeader);
        AssertEx.Equal(ApiKeyHeader.Bearer, ModelPreset.OpenRouter.ApiKeyHeader);
        AssertEx.Equal(ApiKeyHeader.XApiKey, TransportFixtures.DeepSeek.ApiKeyHeader);
        AssertEx.Equal(ApiKeyHeader.Both, TransportFixtures.Custom.ApiKeyHeader);
        AssertEx.Equal("https://openrouter.ai/api/v1/models", ModelPreset.OpenRouter.ModelsUrl);
        AssertEx.Equal("https://api.deepseek.com/models", TransportFixtures.DeepSeek.ModelsUrl);
        AssertEx.Equal("https://api.moonshot.ai/v1/models", TransportFixtures.Kimi.ModelsUrl);
        AssertEx.Equal("lm-token", TransportFixtures.LMStudio.MakeConfig(model: "m", apiKey: "lm-token", systemPrompt: "S").ApiKey);
        AssertEx.Equal("", TransportFixtures.Ollama.MakeConfig(apiKey: "ignored", systemPrompt: "S").ApiKey);
        AssertEx.True(TransportFixtures.LMStudio.MakeConfig(model: "m", systemPrompt: "S").CompactOlderScreens);
        AssertEx.False(ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "S").CompactOlderScreens);
        AssertEx.Equal(120_000, ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "S").EffectiveHistoryTokenBudget);
        AssertEx.True(TransportFixtures.LMStudio.MakeConfig(model: "m", systemPrompt: "S").EffectiveHistoryTokenBudget < 16_384);
    }

    [Fact]
    public void TestProviderNames()
    {
        var names = new (string Url, ModelBackend Backend, string Name)[]
        {
            ("https://api.deepseek.com/anthropic", ModelBackend.AnthropicApi, "DeepSeek"),
            ("https://api.moonshot.ai/anthropic", ModelBackend.AnthropicApi, "Kimi"),
            ("https://api.moonshot.cn/anthropic", ModelBackend.AnthropicApi, "Kimi"),
            ("https://openrouter.ai/api", ModelBackend.AnthropicApi, "OpenRouter"),
            ("https://api.openai.com/v1", ModelBackend.OpenAI, "OpenAI"),
            ("https://generativelanguage.googleapis.com/v1beta/openai", ModelBackend.OpenAI, "Google Gemini"),
            ("https://api.groq.com/openai/v1", ModelBackend.OpenAI, "Groq"),
            ("http://localhost:1234/v1", ModelBackend.OpenAI, "LM Studio"),
            ("http://127.0.0.1:11434/v1", ModelBackend.OpenAI, "Ollama"),
            ("http://localhost:11434", ModelBackend.Ollama, "Ollama"),
            ("https://api.minimax.io/anthropic", ModelBackend.AnthropicApi, "MiniMax"),
            ("https://api.anthropic.com", ModelBackend.AnthropicApi, "Anthropic"),
            ("https://api.together.xyz/v1", ModelBackend.OpenAI, "api.together.xyz")
        };

        foreach (var (url, backend, name) in names)
        {
            AssertEx.Equal(name, new HTTPModelConfig(backend, new Uri(url), model: "m", systemPrompt: "S").ProviderName, url);
        }
    }

    [Fact]
    public void TestValidationForOpenAICompatibleBackends()
    {
        AssertEx.Equal(HTTPModelSessionError.MissingApiKey("OpenAI"), ModelPreset.OpenAI.MakeConfig(systemPrompt: "S").ValidationError());
        AssertEx.Equal(HTTPModelSessionError.MissingApiKey("Google Gemini"), TransportFixtures.Gemini.MakeConfig(apiKey: " ", systemPrompt: "S").ValidationError());
        AssertEx.Equal(HTTPModelSessionError.MissingApiKey("Kimi"), TransportFixtures.Kimi.MakeConfig(systemPrompt: "S").ValidationError());
        AssertEx.Null(TransportFixtures.LMStudio.MakeConfig(model: "qwen3-8b", systemPrompt: "S").ValidationError());
        AssertEx.Equal(HTTPModelSessionError.MissingModel("LM Studio"), TransportFixtures.LMStudio.MakeConfig(systemPrompt: "S").ValidationError());

        foreach (string host in new[] { "http://192.168.1.20:8000/v1", "http://10.0.0.5:8000", "http://gpu-box.local:8000/v1", "http://172.20.1.1/v1" })
        {
            AssertEx.Null(TransportFixtures.CustomOpenAI.MakeConfig(model: "m", systemPrompt: "S", baseUrl: host).ValidationError(), host);
        }

        AssertEx.Equal(
            HTTPModelSessionError.MissingApiKey("api.together.xyz"),
            TransportFixtures.CustomOpenAI.MakeConfig(model: "m", systemPrompt: "S", baseUrl: "https://api.together.xyz/v1").ValidationError());
        AssertEx.Equal(
            HTTPModelSessionError.MissingApiKey("172.40.1.1"),
            TransportFixtures.CustomOpenAI.MakeConfig(model: "m", systemPrompt: "S", baseUrl: "http://172.40.1.1/v1").ValidationError());
    }

    // MARK: Decoding

    private static List<HTTPStreamEvent> Decode(string body)
    {
        var splitter = new HTTPLineSplitter();
        var parser = new SSEParser();
        var events = new List<HTTPStreamEvent>();
        foreach (string line in splitter.Push(Encoding.UTF8.GetBytes(body)))
        {
            if (parser.Feed(line) is { } message)
                events.AddRange(OpenAIStreamDecoder.Decode(message));
        }
        if (parser.Finish() is { } tail)
            events.AddRange(OpenAIStreamDecoder.Decode(tail));
        return events;
    }

    [Fact]
    public void TestOpenAIDecoder()
    {
        var events = Decode(OAI.Role + OAI.Reasoning("secret plan") + OAI.Text("click #3\n") + OAI.Text("done")
            + OAI.Finish("stop") + OAI.Usage(prompt: 321, completion: 17, cached: 300) + OAI.Done);
        var texts = events.OfType<HTTPStreamEvent.Text>().Select(t => t.Value).ToList();
        AssertEx.SequenceEqual(new[] { "click #3\n", "done" }, texts);
        AssertEx.Equal((HTTPStreamEvent)HTTPStreamEvent.StartedInstance, events.First());
        AssertEx.Equal((HTTPStreamEvent)HTTPStreamEvent.FinishedInstance, events.Last());
        AssertEx.True(events.Contains(new HTTPStreamEvent.StopReason("end_turn")));
        AssertEx.True(events.Contains(new HTTPStreamEvent.Usage(new HTTPUsage(input: 321, output: 17, cacheRead: 300))));

        static List<HTTPStreamEvent> One(string json) => OpenAIStreamDecoder.Decode(new SSEParser.Message(null, json));

        AssertEx.SequenceEqual(new HTTPStreamEvent[] { HTTPStreamEvent.FinishedInstance }, One("[DONE]"));
        AssertEx.SequenceEqual(new HTTPStreamEvent[] { HTTPStreamEvent.FinishedInstance }, One(" [DONE] "));
        AssertEx.SequenceEqual(Array.Empty<HTTPStreamEvent>(), One(": not json"));
        AssertEx.SequenceEqual(
            new HTTPStreamEvent[] { HTTPStreamEvent.StartedInstance, new HTTPStreamEvent.StopReason("max_tokens") },
            One("""{"choices":[{"index":0,"delta":{"content":null},"finish_reason":"length"}]}"""));
        AssertEx.SequenceEqual(
            new HTTPStreamEvent[] { HTTPStreamEvent.StartedInstance, new HTTPStreamEvent.StopReason("refusal") },
            One("""{"choices":[{"index":0,"delta":{},"finish_reason":"content_filter"}]}"""));
        AssertEx.SequenceEqual(
            new HTTPStreamEvent[] { HTTPStreamEvent.StartedInstance, new HTTPStreamEvent.Text("hi") },
            One("""{"choices":[{"index":0,"delta":{"content":"hi"}}],"error":null}"""));
        AssertEx.SequenceEqual(
            new HTTPStreamEvent[] { HTTPStreamEvent.StartedInstance, new HTTPStreamEvent.Text("ab") },
            One("""{"choices":[{"index":0,"delta":{"content":[{"type":"text","text":"a"},{"type":"text","text":"b"}]}}]}"""));
        AssertEx.SequenceEqual(
            new HTTPStreamEvent[] { HTTPStreamEvent.StartedInstance, new HTTPStreamEvent.Usage(new HTTPUsage(input: 5, output: 2, cacheRead: 4)) },
            One("""{"choices":[],"usage":{"prompt_tokens":5,"completion_tokens":2,"prompt_cache_hit_tokens":4}}"""));

        var err = AssertEx.Throws<HTTPModelFailure.Api>(() =>
            One("""{"error":{"message":"Upstream overloaded","code":502}}"""));
        AssertEx.Equal(new HTTPModelFailure.Api(null, null, "Upstream overloaded", 502), err);
    }

    // MARK: Errors

    [Fact]
    public void TestOpenAIAndGeminiErrorMessages()
    {
        var openai = ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "S");
        var gemini = TransportFixtures.Gemini.MakeConfig(apiKey: Key, systemPrompt: "S");
        var openrouter = ModelPreset.OpenRouter.MakeConfig(apiKey: Key, systemPrompt: "S");

        static string Msg(int status, string body, HTTPModelConfig cfg) =>
            HTTPModelErrors.Message(HTTPModelErrors.Failure(status, body), cfg);

        string auth = Msg(401, """{"error":{"message":"Incorrect API key provided: sk-test-KEY-0123456789abcdef.","type":"invalid_request_error","param":null,"code":"invalid_api_key"}}""", openai);
        AssertEx.Equal("OpenAI rejected the API key (invalid api key). Check it in Freefall Settings.", auth);
        AssertEx.True(new TurnResult { IsError = true, Subtype = "error", Text = auth }.LooksLikeAuthError);

        string badGeminiKey = Msg(400, """[{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}]""", gemini);
        AssertEx.Equal("Google Gemini rejected the API key (invalid api key). Check it in Freefall Settings.", badGeminiKey);
        AssertEx.Contains("API key", badGeminiKey);

        var cases = new (int Status, string Body, HTTPModelConfig Config, string Expected)[]
        {
            (404, """{"error":{"message":"The model `gpt-9` does not exist or you do not have access to it.","type":"invalid_request_error","code":"model_not_found"}}""",
                openai, "OpenAI couldn't find the model \"gpt-6.1-terra\" (404)"),
            (429, """{"error":{"message":"Rate limit reached for gpt-6.1-terra","type":"requests","code":"rate_limit_exceeded"}}""",
                openai, "OpenAI is rate limiting requests (429)"),
            (429, """{"error":{"message":"You exceeded your current quota","type":"insufficient_quota","code":"insufficient_quota"}}""",
                openai, "can't pay for gpt-6.1-terra"),
            (500, """{"error":{"message":"The server had an error","type":"server_error"}}""",
                openai, "OpenAI had a server error (HTTP 500)"),
            (503, """[{"error":{"code":503,"message":"The model is overloaded.","status":"UNAVAILABLE"}}]""",
                gemini, "Google Gemini is temporarily unavailable (503)"),
            (429, """[{"error":{"code":429,"message":"Resource has been exhausted","status":"RESOURCE_EXHAUSTED"}}]""",
                gemini, "Google Gemini is rate limiting requests (429)"),
            (402, """{"error":{"code":402,"message":"Insufficient credits"}}""",
                openrouter, "OpenRouter says the account can't pay")
        };

        foreach (var (status, body, cfg, expected) in cases)
        {
            string text = Msg(status, body, cfg);
            AssertEx.Contains(expected, text);
            AssertEx.DoesNotContain(Key, text);
            AssertEx.False(new TurnResult { IsError = true, Subtype = "error", Text = text }.LooksLikeAuthError, text);
        }

        string forbidden = Msg(403, """{"error":{"code":403,"message":"PERMISSION_DENIED","status":"PERMISSION_DENIED"}}""", gemini);
        AssertEx.True(forbidden.StartsWith("Google Gemini rejected the API key", StringComparison.Ordinal), forbidden);

        string inStream = HTTPModelErrors.Message(new HTTPModelFailure.Api(null, null, "Upstream", 502), openrouter);
        AssertEx.Contains("OpenRouter had a server error (HTTP 502)", inStream);

        var lmstudio = TransportFixtures.LMStudio.MakeConfig(model: "m", systemPrompt: "S");
        AssertEx.Equal(
            "Couldn't connect to LM Studio at localhost:1234. Start its local server (in LM Studio: Developer tab, Start Server) and check the base URL in Freefall Settings.",
            HTTPModelErrors.TransportMessage(TransportErrorKind.CannotConnectToHost, lmstudio));
    }

    [Fact]
    public void TestRejectedFeatureDetection()
    {
        byte[] jpeg = { 0xFF, 0xD8 };
        var withImage = new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Jpeg(jpeg), new HTTPChatMessage.Block.Text("x")) };
        var openai = new HTTPModelRequestPlan(ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "S"), withImage);

        static HTTPModelFailure Failure(int status, string message) =>
            new HTTPModelFailure.Api(status, "invalid_request_error", message, null);

        AssertEx.Equal(HTTPModelFeature.ReasoningEffort, Failure(400, "Unrecognized request argument supplied: reasoning_effort").RejectedFeature(openai));
        AssertEx.Equal(HTTPModelFeature.Images, Failure(400, "Invalid content type. image_url is only supported by certain models.").RejectedFeature(openai));
        AssertEx.Equal(HTTPModelFeature.Images, Failure(422, "This model does not support vision").RejectedFeature(openai));
        AssertEx.Equal(HTTPModelFeature.Images, Failure(404, "No endpoints found that support image input").RejectedFeature(openai));
        AssertEx.Null(Failure(401, "image not allowed").RejectedFeature(openai));
        AssertEx.Equal(HTTPModelFeature.ReasoningEffort, Failure(400, "thinking is not supported").RejectedFeature(openai));
        AssertEx.Null(Failure(500, "reasoning failed").RejectedFeature(openai));

        var noImages = new HTTPModelRequestPlan(openai.Config, new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Text("x")) });
        AssertEx.Null(Failure(400, "image_url unsupported").RejectedFeature(noImages));

        var dropped = new HTTPModelRequestPlan(openai.Config, withImage, new[] { HTTPModelFeature.ReasoningEffort, HTTPModelFeature.Images });
        AssertEx.Null(Failure(400, "reasoning_effort image").RejectedFeature(dropped));

        var kimi = new HTTPModelRequestPlan(TransportFixtures.Kimi.MakeConfig(apiKey: Key, systemPrompt: "S"), withImage);
        AssertEx.Equal(HTTPModelFeature.ThinkingSetting, Failure(400, "thinking.type disabled is not supported for this model").RejectedFeature(kimi));
        AssertEx.Equal(HTTPModelFeature.ThinkingSetting, Failure(400, "reasoning_effort is invalid").RejectedFeature(kimi));
        AssertEx.Null(Failure(400, "temperature is invalid").RejectedFeature(kimi));
    }

    [Fact]
    public void TestModelNamesInListBodies()
    {
        static List<string>? Names(string json) => HTTPModelWire.ModelNamesInListBody(Encoding.UTF8.GetBytes(json));

        AssertEx.SequenceEqual(new[] { "gpt-6.1-terra", "gpt-5.4-nano" }, Names("""{"object":"list","data":[{"id":"gpt-6.1-terra"},{"id":" gpt-5.4-nano "}]}""")!);
        AssertEx.SequenceEqual(new[] { "gemini-3.8-flash" }, Names("""{"data":[{"id":"models/gemini-3.8-flash"}]}""")!);
        AssertEx.SequenceEqual(new[] { "qwen3.6:27b", "llama4:8b" }, Names("""{"models":[{"name":"qwen3.6:27b"},{"model":"llama4:8b"}]}""")!);
        AssertEx.SequenceEqual(new[] { "a", "b" }, Names("""["a",{"id":"b"},{"id":""},3]""")!);
        AssertEx.Null(Names("""{"error":{"message":"nope"}}"""));
        AssertEx.Null(Names("<html>"));
    }
}

// MARK: - Session tests (stubbed network)

public sealed class HTTPModelOpenAISessionTests : IDisposable
{
    public const string Key = "sk-test-KEY-0123456789abcdef";
    private readonly byte[] _jpeg1 = { 0xFF, 0xD8, 0xFF, 0x01 };
    private readonly byte[] _jpeg2 = { 0xFF, 0xD8, 0xFF, 0x02 };

    private readonly StubServer _server;
    private HTTPModelConfig? _config;
    private HTTPModelSession? _session;
    private readonly List<ClaudeEvent> _events = new();

    public HTTPModelOpenAISessionTests()
    {
        _server = new StubServer();
        _config = ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "SYSTEM PROMPT");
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

    private List<ClaudeEvent> TurnEvents =>
        _events.Where(e => e is not ClaudeEvent.Initialized).ToList();

    private Task WaitForResultsAsync(int count) =>
        TestAsyncWait.WaitUntilAsync(() => Results.Count >= count, $"{count} result(s)");

    private static string Text(JsonElement message)
    {
        var content = message.GetProperty("content");
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString()!;
        if (content.ValueKind == JsonValueKind.Array)
        {
            var texts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var t) && t.GetString() == "text" &&
                    part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    texts.Add(txt.GetString()!);
                }
            }
            return string.Join("\n\n", texts);
        }
        return "";
    }

    private static List<string> ImageUrls(JsonElement message)
    {
        var urls = new List<string>();
        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var t) && t.GetString() == "image_url" &&
                    part.TryGetProperty("image_url", out var iu) && iu.ValueKind == JsonValueKind.Object &&
                    iu.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
                {
                    urls.Add(url.GetString()!);
                }
            }
        }
        return urls;
    }

    private static string DataUrl(byte[] data) => "data:image/jpeg;base64," + Convert.ToBase64String(data);

    private async Task<string> FailingTurnAsync(StubResponse response)
    {
        _server.EnqueueChat(response);
        var session = _session ?? MakeSession();
        int targetCount = Results.Count + 1;
        session.Send("go", null, null);
        await WaitForResultsAsync(targetCount);
        var result = AssertEx.NotNull(Results.LastOrDefault());
        AssertEx.True(result.IsError);
        AssertEx.Equal(TurnResult.ModelAPIErrorReason, result.TerminalReason);
        string notice = AssertEx.NotNull(result.Text);
        AssertEx.DoesNotContain(Key, notice);
        AssertEx.DoesNotContain("0123456789", notice);
        return notice;
    }

    // MARK: Streaming

    [Fact]
    public async Task TestStreamingTurnDeliversTheSameEventsAsTheAnthropicPath()
    {
        _server.EnqueueChat(StubResponse.Sse(
            OAI.Role + OAI.Reasoning("secret reasoning") + OAI.Text("click #3\n") + OAI.Text("key cmd+t\n")
            + OAI.Text("done") + OAI.Finish() + OAI.Usage(prompt: 321, completion: 17, cached: 300) + OAI.Done,
            chunkSize: 7));

        var session = MakeSession();
        session.Send("hello", _jpeg1, null);
        AssertEx.Equal(0, _events.Count);
        await WaitForResultsAsync(1);
        await TestAsyncWait.SettleAsync();

        var init = AssertEx.NotNull(_events.FirstOrDefault() as ClaudeEvent.Initialized);
        AssertEx.Equal("gpt-6.1-terra", init.Model);

        const string reply = "click #3\nkey cmd+t\ndone";
        var turn = TurnEvents;
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.MessageStart(), turn.First());
        AssertEx.Equal(1, turn.Count(e => e is ClaudeEvent.MessageStart));
        AssertEx.Equal(reply, Deltas);
        AssertEx.SequenceEqual(
            new ClaudeEvent[] { new ClaudeEvent.MessageStop(), new ClaudeEvent.Assistant(reply, IsSynthetic: false) },
            turn.Skip(turn.Count - 3).Take(2));
        AssertEx.Equal(1, Results.Count);

        var result = Results[0];
        AssertEx.False(result.IsError);
        AssertEx.Equal("success", result.Subtype);
        AssertEx.Equal(reply, result.Text);
        AssertEx.Equal(321, result.InputTokens);
        AssertEx.Equal(17, result.OutputTokens);
        AssertEx.Equal(300, result.CacheReadTokens);
        AssertEx.Equal("completed", result.TerminalReason);
        AssertEx.False(_events.Any(e => e.ToString().Contains("secret", StringComparison.Ordinal)));

        var request = AssertEx.NotNull(_server.ChatRequests.FirstOrDefault());
        AssertEx.Equal("https://api.openai.com/v1/chat/completions", request.Url.AbsoluteUri);
        AssertEx.Equal($"Bearer {Key}", request.Header("authorization"));
        AssertEx.Null(request.Header("x-api-key"));
        AssertEx.Null(request.Header("anthropic-version"));
        AssertEx.Equal("application/json", request.Header("content-type"));
        AssertEx.Equal("text/event-stream", request.Header("accept"));
        AssertEx.Equal("gpt-6.1-terra", request.JsonString("model"));
        AssertEx.Equal(HTTPModelRequestPlan.ReasoningOutputTokens, request.JsonInt("max_completion_tokens"));
        AssertEx.Equal("low", request.JsonString("reasoning_effort"));
        AssertEx.Equal(true, request.JsonBool("stream"));

        var messages = request.Messages;
        AssertEx.SequenceEqual(new[] { "system", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.Equal("SYSTEM PROMPT", messages[0].GetProperty("content").GetString());
        AssertEx.SequenceEqual(new[] { DataUrl(_jpeg1) }, ImageUrls(messages[1]));
        AssertEx.Equal("hello", Text(messages[1]));
    }

    [Fact]
    public async Task TestStreamWithoutDoneIsCompleteAfterAFinishReasonButTruncatedWithout()
    {
        _server.EnqueueChat(StubResponse.Sse(OAI.Role + OAI.Text("done") + OAI.Finish()));
        var session = MakeSession();
        session.Send("A", null, null);
        await WaitForResultsAsync(1);
        AssertEx.False(Results[0].IsError);
        AssertEx.Equal("done", Results[0].Text);

        string notice = await FailingTurnAsync(StubResponse.Sse(OAI.Role + OAI.Text("click #1\n")));
        AssertEx.Equal("OpenAI closed the connection before the reply finished. Try again.", notice);
        AssertEx.Equal(HTTPChatMessage.Assistant("click #1\n"), session.HistorySnapshot.Last());
    }

    [Fact]
    public async Task TestFinishReasonLength()
    {
        _server.EnqueueChat(StubResponse.Sse(OAI.Role + OAI.Text("click #1\nclick #") + OAI.Finish("length") + OAI.Done));
        var session = MakeSession();
        session.Send("A", null, null);
        await WaitForResultsAsync(1);
        AssertEx.False(Results[0].IsError);
        AssertEx.Equal("click #1\nclick #", Results[0].Text);
        AssertEx.Equal(TurnResult.OutputLimitReason, Results[0].TerminalReason);
        AssertEx.False(_events.Any(e => e is ClaudeEvent.MessageStop));

        // Cut off right after a complete line: nothing is missing, so it completes normally.
        _events.Clear();
        _server.EnqueueChat(StubResponse.Sse(OAI.Role + OAI.Text("click #1\n") + OAI.Finish("length") + OAI.Done));
        session.Send("B", null, null);
        await WaitForResultsAsync(1);
        AssertEx.Equal("completed", Results[0].TerminalReason);
        AssertEx.True(_events.Any(e => e is ClaudeEvent.MessageStop));

        string notice = await FailingTurnAsync(StubResponse.Sse(OAI.Role + OAI.Reasoning("long thoughts") + OAI.Finish("length") + OAI.Done));
        AssertEx.Equal(
            $"gpt-6.1-terra used up its {HTTPModelRequestPlan.ReasoningOutputTokens} output tokens without replying. Try again.",
            notice);
    }

    [Fact]
    public async Task TestInStreamErrorKeepsThePartialText()
    {
        var session = MakeSession();
        string notice = await FailingTurnAsync(StubResponse.Sse(
            OAI.Role + OAI.Text("click #1\n")
            + OAI.Error(new Dictionary<string, object?> { ["message"] = "Upstream provider error", ["code"] = 502 })
            + OAI.Done));
        AssertEx.Equal("OpenAI had a server error (HTTP 502). Try again in a moment. Details: Upstream provider error", notice);
        AssertEx.Equal("click #1\n", Deltas);
        AssertEx.Equal(1, Results.Count);
        AssertEx.SequenceEqual(
            new[]
            {
                HTTPChatMessage.User(new HTTPChatMessage.Block.Text("go")),
                HTTPChatMessage.Assistant("click #1\n")
            },
            session.HistorySnapshot);
    }

    [Fact]
    public async Task TestHTTPErrors()
    {
        string unauthorized = await FailingTurnAsync(StubResponse.Json(401,
            """{"error":{"message":"Incorrect API key provided: sk-test-KEY-0123456789abcdef","type":"invalid_request_error","code":"invalid_api_key"}}"""));
        AssertEx.Equal("OpenAI rejected the API key (invalid api key). Check it in Freefall Settings.", unauthorized);
        AssertEx.Contains("API key", unauthorized);
        AssertEx.Contains("OpenAI", unauthorized);

        string missing = await FailingTurnAsync(StubResponse.Json(404,
            """{"error":{"message":"The model `gpt-6.1-terra` does not exist","type":"invalid_request_error","code":"model_not_found"}}"""));
        AssertEx.True(missing.StartsWith("OpenAI couldn't find the model \"gpt-6.1-terra\" (404).", StringComparison.Ordinal), missing);

        string limited = await FailingTurnAsync(StubResponse.Json(429,
            """{"error":{"message":"Rate limit reached","type":"requests","code":"rate_limit_exceeded"}}"""));
        AssertEx.True(limited.StartsWith("OpenAI is rate limiting requests (429).", StringComparison.Ordinal), limited);

        string server500 = await FailingTurnAsync(StubResponse.Json(500,
            """{"error":{"message":"The server had an error","type":"server_error"}}"""));
        AssertEx.True(server500.StartsWith("OpenAI had a server error (HTTP 500).", StringComparison.Ordinal), server500);

        string html = await FailingTurnAsync(new StubResponse(
            status: 502,
            headers: new Dictionary<string, string> { ["Content-Type"] = "text/html" },
            steps: new StubStep[] { new StubStep.Data(Encoding.UTF8.GetBytes("<html><body>Bad gateway</body></html>")) }));
        AssertEx.Equal("OpenAI had a server error (HTTP 502). Try again in a moment.", html);

        string jsonWith200 = await FailingTurnAsync(StubResponse.Json(200,
            """{"error":{"message":"Invalid model","type":"invalid_request_error"}}"""));
        AssertEx.Equal("OpenAI rejected the request (400). Details: Invalid model", jsonWith200);
        AssertEx.Equal(6, Results.Count);
    }

    [Fact]
    public async Task TestGeminiBadKeyNamesTheProvider()
    {
        _config = TransportFixtures.Gemini.MakeConfig(apiKey: Key, systemPrompt: "S");
        string notice = await FailingTurnAsync(StubResponse.Json(400,
            """[{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}]"""));
        AssertEx.Equal("Google Gemini rejected the API key (invalid api key). Check it in Freefall Settings.", notice);
        AssertEx.Equal(1, _server.ChatRequests.Count);
        AssertEx.Equal(
            "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
            _server.ChatRequests[0].Url.AbsoluteUri);
    }

    [Fact]
    public async Task TestNonStreamingJSONReplyIsAccepted()
    {
        _server.EnqueueChat(StubResponse.Json(200,
            """{"id":"c","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"done","reasoning_content":"hmm"},"finish_reason":"stop"}],"usage":{"prompt_tokens":9,"completion_tokens":1}}"""));
        MakeSession().Send("A", null, null);
        await WaitForResultsAsync(1);
        AssertEx.False(Results[0].IsError);
        AssertEx.Equal("done", Results[0].Text);
        AssertEx.Equal(9, Results[0].InputTokens);
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.MessageStart(), TurnEvents.First());
        AssertEx.Equal("done", Deltas);
    }

    // MARK: Interrupts and history

    [Fact]
    public async Task TestInterruptMidStreamGivesExactlyOneResult()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(OAI.Role + OAI.Text("click #1\n") + OAI.Text("cli"), gate, OAI.Text("ck #2\n") + OAI.Finish() + OAI.Done),
            StubResponse.Sse(OAI.Reply(new[] { "done" })));

        var session = MakeSession();
        session.Send("A", null, null);
        await TestAsyncWait.WaitUntilAsync(() => Deltas == "click #1\ncli", "partial text");
        int before = _events.Count;
        session.Interrupt();
        AssertEx.Equal(before, _events.Count);
        await WaitForResultsAsync(1);

        AssertEx.Equal(before + 2, _events.Count);
        AssertEx.Equal((ClaudeEvent)new ClaudeEvent.MessageStop(), _events[before]);
        AssertEx.Equal("interrupted", Results[0].Subtype);
        AssertEx.Equal("click #1\ncli", Results[0].Text);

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
        AssertEx.Equal(2, Results.Count);
        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "system", "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.SequenceEqual(new[] { "SYSTEM PROMPT", "A", "click #1\ncli", "B" }, messages.Select(Text));
    }

    [Fact]
    public async Task TestMultiTurnHistoryKeepsOnlyTheNewestImage()
    {
        _config!.ExampleUser = "EXAMPLE";
        _config.ExampleReply = "look";
        _server.EnqueueChat(StubResponse.Sse(OAI.Reply(new[] { "look\n" })), StubResponse.Sse(OAI.Reply(new[] { "done" })));
        var session = MakeSession();
        session.Send("A", _jpeg1, null);
        await WaitForResultsAsync(1);
        session.Send("B", _jpeg2, null);
        await WaitForResultsAsync(2);

        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(
            new[] { "system", "user", "assistant", "user", "assistant", "user" },
            messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.Equal("EXAMPLE", Text(messages[1]));
        AssertEx.Equal("look", Text(messages[2]));
        AssertEx.Equal(HTTPModelHistory.OmittedScreenshotNote + "\n\nA", messages[3].GetProperty("content").GetString());
        AssertEx.Equal("look\n", Text(messages[4]));
        AssertEx.SequenceEqual(new[] { DataUrl(_jpeg2) }, ImageUrls(messages[5]));
        AssertEx.Equal("B", Text(messages[5]));
        AssertEx.Equal(4, session.HistorySnapshot.Count);
    }

    [Fact]
    public async Task TestFailedTurnMergesTheNextUserMessage()
    {
        _server.EnqueueChat(
            StubResponse.Json(500, """{"error":{"message":"boom","type":"server_error"}}"""),
            StubResponse.Sse(OAI.Reply(new[] { "done" })));
        var session = MakeSession();
        session.Send("1", null, null);
        session.Send("2", null, null);
        await WaitForResultsAsync(2);

        AssertEx.SequenceEqual(new[] { true, false }, Results.Select(r => r.IsError));
        var messages = _server.ChatRequests[1].Messages;
        AssertEx.SequenceEqual(new[] { "system", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.Equal("1\n\n2", Text(messages[1]));
    }

    // MARK: Images and optional features

    [Fact]
    public async Task TestTextOnlyModelGetsANoteInsteadOfTheScreenshot()
    {
        _config = ModelPreset.Groq.MakeConfig(apiKey: Key, systemPrompt: "S");
        _server.EnqueueChat(StubResponse.Sse(OAI.Reply(new[] { "look\n" })), StubResponse.Sse(OAI.Reply(new[] { "done" })));
        var session = MakeSession();
        session.Send("A", _jpeg1, null);
        await WaitForResultsAsync(1);
        session.Send("B", _jpeg2, null);
        await WaitForResultsAsync(2);

        foreach (var request in _server.ChatRequests)
        {
            AssertEx.DoesNotContain("image_url", request.BodyText);
            AssertEx.DoesNotContain(Convert.ToBase64String(_jpeg1), request.BodyText);
            AssertEx.Equal("https://api.groq.com/openai/v1/chat/completions", request.Url.AbsoluteUri);
            AssertEx.Equal(HTTPModelRequestPlan.ReasoningOutputTokens, request.JsonInt("max_tokens"));
        }
        var last = _server.ChatRequests[1].Messages;
        AssertEx.Equal(HTTPModelHistory.ImageUnsupportedNote + "\n\nB", last[3].GetProperty("content").GetString());
        AssertEx.Equal(
            HTTPChatMessage.User(
                new HTTPChatMessage.Block.Text(HTTPModelHistory.ImageUnsupportedNote),
                new HTTPChatMessage.Block.Text("A")),
            session.HistorySnapshot[0]);
    }

    [Fact]
    public async Task TestImageRejectionIsRetriedWithoutImagesAndRemembered()
    {
        _server.EnqueueChat(
            StubResponse.Json(400, """{"error":{"message":"Invalid content type. image_url is only supported by certain models.","type":"invalid_request_error","param":"messages.[1].content.[0].type","code":null}}"""),
            StubResponse.Sse(OAI.Reply(new[] { "look\n" })),
            StubResponse.Sse(OAI.Reply(new[] { "done" })));

        var session = MakeSession();
        session.Send("A", _jpeg1, null);
        await WaitForResultsAsync(1);
        AssertEx.False(Results[0].IsError);
        AssertEx.Equal("look\n", Results[0].Text);
        AssertEx.Equal(2, _server.ChatRequests.Count);
        AssertEx.Contains("image_url", _server.ChatRequests[0].BodyText);
        AssertEx.DoesNotContain("image_url", _server.ChatRequests[1].BodyText);
        AssertEx.Contains("can't see images", _server.ChatRequests[1].BodyText);
        AssertEx.Equal(
            HTTPChatMessage.User(
                new HTTPChatMessage.Block.Text(HTTPModelHistory.ImageUnsupportedNote),
                new HTTPChatMessage.Block.Text("A")),
            session.HistorySnapshot[0]);

        session.Send("B", _jpeg2, null);
        await WaitForResultsAsync(2);
        AssertEx.Equal(3, _server.ChatRequests.Count);
        AssertEx.DoesNotContain("image_url", _server.ChatRequests[2].BodyText);
        AssertEx.Equal(2, Results.Count);
    }

    [Fact]
    public async Task TestImageRejectionOnTheAnthropicPath()
    {
        _config = ModelPreset.OpenRouter.MakeConfig(model: "moonshotai/kimi-k3", apiKey: Key, systemPrompt: "S");
        _server.EnqueueChat(
            StubResponse.Json(404, """{"error":{"code":404,"message":"No endpoints found that support image input"}}"""),
            StubResponse.Sse(SSE.Reply(new[] { "done" })));
        MakeSession().Send("A", _jpeg1, null);
        await WaitForResultsAsync(1);

        AssertEx.False(Results[0].IsError);
        AssertEx.Equal(2, _server.ChatRequests.Count);
        AssertEx.Contains("\"image\"", _server.ChatRequests[0].BodyText);
        AssertEx.DoesNotContain("\"image\"", _server.ChatRequests[1].BodyText);

        var request = _server.ChatRequests[1];
        AssertEx.Equal("https://openrouter.ai/api/v1/messages", request.Url.AbsoluteUri);
        AssertEx.Equal($"Bearer {Key}", request.Header("authorization"));
        AssertEx.Null(request.Header("x-api-key"));
        AssertEx.Equal("Freefall", request.Header("X-Title"));
        AssertEx.Equal("https://github.com/KarthikSai06/freefall-windows", request.Header("HTTP-Referer"));
    }

    [Fact]
    public async Task TestReasoningEffortRejectionIsRetriedWithoutItAndRemembered()
    {
        _config = ModelPreset.Groq.MakeConfig(model: "meta-models/muse-spark-open", apiKey: Key, systemPrompt: "S");
        _server.EnqueueChat(
            StubResponse.Json(400, """{"error":{"message":"`reasoning_effort` is not supported with this model","type":"invalid_request_error"}}"""),
            StubResponse.Sse(OAI.Reply(new[] { "a" })),
            StubResponse.Sse(OAI.Reply(new[] { "b" })));

        var session = MakeSession();
        session.Send("1", _jpeg1, null);
        await WaitForResultsAsync(1);
        AssertEx.Equal("a", Results[0].Text);
        AssertEx.Equal(2, _server.ChatRequests.Count);
        AssertEx.Equal("low", _server.ChatRequests[0].JsonString("reasoning_effort"));
        AssertEx.False(_server.ChatRequests[1].HasJsonProp("reasoning_effort"));
        AssertEx.Contains("image_url", _server.ChatRequests[1].BodyText);

        session.Send("2", null, null);
        await WaitForResultsAsync(2);
        AssertEx.False(_server.ChatRequests[2].HasJsonProp("reasoning_effort"));
    }

    [Fact]
    public async Task TestKimiThinkingRejectionUsesTheExistingFallback()
    {
        _config = TransportFixtures.Kimi.MakeConfig(apiKey: Key, systemPrompt: "S");
        _server.EnqueueChat(
            StubResponse.Json(400, """{"error":{"type":"invalid_request_error","message":"thinking type disabled is not supported by kimi-k2.7-code-highspeed"}}"""),
            StubResponse.Sse(SSE.Reply(new[] { "done" })));

        MakeSession().Send("1", null, null);
        await WaitForResultsAsync(1);
        AssertEx.False(Results[0].IsError);
        AssertEx.Equal(2, _server.ChatRequests.Count);
        AssertEx.True(_server.ChatRequests[0].HasJsonProp("thinking"));
        AssertEx.False(_server.ChatRequests[1].HasJsonProp("thinking"));
        AssertEx.Equal("https://api.moonshot.ai/anthropic/v1/messages", _server.ChatRequests[0].Url.AbsoluteUri);
        AssertEx.Equal($"Bearer {Key}", _server.ChatRequests[0].Header("authorization"));
        AssertEx.Null(_server.ChatRequests[0].Header("x-api-key"));
    }

    [Fact]
    public async Task TestDeepSeekAnthropicRequest()
    {
        _config = TransportFixtures.DeepSeek.MakeConfig(apiKey: Key, systemPrompt: "S");
        MakeSession().Send("A", _jpeg1, null);
        await WaitForResultsAsync(1);

        var request = AssertEx.NotNull(_server.ChatRequests.FirstOrDefault());
        AssertEx.Equal("https://api.deepseek.com/anthropic/v1/messages", request.Url.AbsoluteUri);
        AssertEx.Equal(Key, request.Header("x-api-key"));
        AssertEx.Null(request.Header("authorization"));
        AssertEx.Equal("disabled", request.JsonObject("thinking")!.Value.GetProperty("type").GetString());
        AssertEx.DoesNotContain("\"image\"", request.BodyText);
        AssertEx.False(Results.First().IsError);
    }

    // MARK: Warm-up, test connection, model lists

    [Fact]
    public async Task TestWarmUpHeadsTheChatEndpointWithoutTheKey()
    {
        MakeSession().Start();
        await TestAsyncWait.WaitUntilAsync(() => _server.Requests.Any(r => r.Method == "HEAD"), "warm-up");
        var warm = AssertEx.NotNull(_server.Requests.FirstOrDefault(r => r.Method == "HEAD"));
        AssertEx.Equal("https://api.openai.com/v1/chat/completions", warm.Url.AbsoluteUri);
        AssertEx.Null(warm.Header("authorization"));
        AssertEx.Equal(0, _server.ChatRequests.Count);
    }

    [Fact]
    public async Task TestTestConnectionForEveryBackend()
    {
        var openai = AssertEx.NotNull(_config);
        _server.EnqueueChat(StubResponse.Sse(OAI.Reply(new[] { "ready" })));
        var ok = await HTTPModelSession.TestConnectionAsync(openai, _server);
        AssertEx.True(ok.Ok, ok.Message);
        AssertEx.True(ok.Message.StartsWith("Connected to OpenAI (gpt-6.1-terra). First token in ", StringComparison.Ordinal), ok.Message);
        AssertEx.Equal(HTTPModelRequestPlan.ReasoningOutputTokens, _server.ChatRequests.Last().JsonInt("max_completion_tokens"));

        _server.EnqueueChat(StubResponse.Json(401, """{"error":{"message":"Incorrect API key provided","type":"invalid_request_error","code":"invalid_api_key"}}"""));
        var denied = await HTTPModelSession.TestConnectionAsync(openai, _server);
        AssertEx.False(denied.Ok);
        AssertEx.Equal("OpenAI rejected the API key (invalid api key). Check it in Freefall Settings.", denied.Message);

        var kimi = TransportFixtures.Kimi.MakeConfig(apiKey: Key, systemPrompt: "S");
        _server.EnqueueChat(StubResponse.Sse(SSE.Reply(new[] { "ready" })));
        var kimiResult = await HTTPModelSession.TestConnectionAsync(kimi, _server);
        AssertEx.True(kimiResult.Ok, kimiResult.Message);
        AssertEx.True(kimiResult.Message.StartsWith("Connected to Kimi (kimi-k2.7-code-highspeed)", StringComparison.Ordinal), kimiResult.Message);
        AssertEx.Equal($"Bearer {Key}", _server.ChatRequests.Last().Header("authorization"));

        var lmstudio = TransportFixtures.LMStudio.MakeConfig(model: "qwen3-8b", systemPrompt: "S");
        _server.EnqueueChat(StubResponse.Sse(OAI.Role + OAI.Text("ready") + OAI.Finish() + OAI.Done));
        var local = await HTTPModelSession.TestConnectionAsync(lmstudio, _server);
        AssertEx.True(local.Ok, local.Message);
        AssertEx.Equal("http://localhost:1234/v1/chat/completions", _server.ChatRequests.Last().Url.AbsoluteUri);
        AssertEx.Null(_server.ChatRequests.Last().Header("authorization"));

        var ollama = TransportFixtures.Ollama.MakeConfig(systemPrompt: "S");
        _server.EnqueueChat(StubResponse.Ndjson(NDJSON.Reply(new[] { "ready" })));
        var ollamaResult = await HTTPModelSession.TestConnectionAsync(ollama, _server);
        AssertEx.True(ollamaResult.Ok, ollamaResult.Message);

        _server.EnqueueChat(
            StubResponse.Json(400, """{"error":{"message":"Unrecognized request argument supplied: reasoning_effort","type":"invalid_request_error"}}"""),
            StubResponse.Sse(OAI.Reply(new[] { "ready" })));
        var retried = await HTTPModelSession.TestConnectionAsync(TransportFixtures.Gemini.MakeConfig(apiKey: Key, systemPrompt: "S"), _server);
        AssertEx.True(retried.Ok, retried.Message);

        var missing = await HTTPModelSession.TestConnectionAsync(ModelPreset.Groq.MakeConfig(systemPrompt: "S"), _server);
        AssertEx.Equal("Add your Groq API key in Freefall Settings.", missing.Message);
        AssertEx.Equal(7, _server.ChatRequests.Count);
    }

    [Fact]
    public async Task TestListModelsInAllFormats()
    {
        // OpenAI format, sorted and deduplicated.
        _server.SetGet("/v1/models", StubResponse.Json(200,
            """{"object":"list","data":[{"id":"gpt-5.4-nano","object":"model"},{"id":"gpt-6.1-terra"},{"id":"gpt-6.1-terra"}]}"""));
        var openai = await HTTPModelSession.ListModelsAsync(AssertEx.NotNull(_config), (Uri?)null, _server);
        AssertEx.SequenceEqual(new[] { "gpt-5.4-nano", "gpt-6.1-terra" }, openai);
        var request = AssertEx.NotNull(_server.Requests.LastOrDefault());
        AssertEx.Equal("GET", request.Method);
        AssertEx.Equal("https://api.openai.com/v1/models", request.Url.AbsoluteUri);
        AssertEx.Equal($"Bearer {Key}", request.Header("authorization"));

        // Anthropic format with the config's key headers.
        _server.SetGet("/v1/models", StubResponse.Json(200,
            """{"data":[{"type":"model","id":"claude-sonnet-5-5"},{"type":"model","id":"claude-haiku-5-5"}],"has_more":false}"""));
        var anthropic = await HTTPModelSession.ListModelsAsync(TransportFixtures.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "S"), (Uri?)null, _server);
        AssertEx.SequenceEqual(new[] { "claude-haiku-5-5", "claude-sonnet-5-5" }, anthropic);
        request = AssertEx.NotNull(_server.Requests.LastOrDefault());
        AssertEx.Equal("https://api.anthropic.com/v1/models", request.Url.AbsoluteUri);
        AssertEx.Equal(Key, request.Header("x-api-key"));
        AssertEx.Equal("2023-06-01", request.Header("anthropic-version"));
        AssertEx.Null(request.Header("authorization"));

        // Ollama tags.
        _server.SetTags("""{"models":[{"name":"qwen3.6:27b-q4_K_M"},{"name":"gemma4:12b"}]}""");
        var ollama = await HTTPModelSession.ListModelsAsync(TransportFixtures.Ollama.MakeConfig(systemPrompt: "S"), (Uri?)null, _server);
        AssertEx.SequenceEqual(new[] { "gemma4:12b", "qwen3.6:27b-q4_K_M" }, ollama);
        AssertEx.Equal("http://localhost:11434/api/tags", _server.Requests.Last().Url.AbsoluteUri);

        // An explicit, public models URL (OpenRouter) works before a key is entered.
        _server.SetGet("/api/v1/models", StubResponse.Json(200, """{"data":[{"id":"moonshotai/kimi-k3"},{"id":"deepseek/deepseek-v4.1-flash"}]}"""));
        var openrouter = await HTTPModelSession.ListModelsAsync(
            ModelPreset.OpenRouter.MakeConfig(systemPrompt: "S"),
            ModelPreset.OpenRouter.ModelsUrl,
            _server);
        AssertEx.SequenceEqual(new[] { "deepseek/deepseek-v4.1-flash", "moonshotai/kimi-k3" }, openrouter);
        request = AssertEx.NotNull(_server.Requests.LastOrDefault());
        AssertEx.Equal("https://openrouter.ai/api/v1/models", request.Url.AbsoluteUri);
        AssertEx.Null(request.Header("authorization"));
        AssertEx.Equal("Freefall", request.Header("X-Title"));

        // Explicit URL with a key (DeepSeek): bearer.
        _server.SetGet("/models", StubResponse.Json(200, """{"object":"list","data":[{"id":"deepseek-v4-pro"},{"id":"deepseek-flash"}]}"""));
        var deepseek = await HTTPModelSession.ListModelsAsync(
            TransportFixtures.DeepSeek.MakeConfig(apiKey: Key, systemPrompt: "S"),
            TransportFixtures.DeepSeek.ModelsUrl,
            _server);
        AssertEx.SequenceEqual(new[] { "deepseek-flash", "deepseek-v4-pro" }, deepseek);
        AssertEx.Equal($"Bearer {Key}", _server.Requests.Last().Header("authorization"));

        // Gemini ids lose their models/ prefix.
        _server.SetGet("/v1beta/openai/models", StubResponse.Json(200, """{"data":[{"id":"models/gemini-3.8-flash"}]}"""));
        var gemini = await HTTPModelSession.ListModelsAsync(TransportFixtures.Gemini.MakeConfig(apiKey: Key, systemPrompt: "S"), (Uri?)null, _server);
        AssertEx.SequenceEqual(new[] { "gemini-3.8-flash" }, gemini);
    }

    [Fact]
    public async Task TestListModelsErrors()
    {
        async Task<string?> ListingErrorAsync(HTTPModelConfig cfg, string? modelsUrl = null)
        {
            try
            {
                _ = await HTTPModelSession.ListModelsAsync(cfg, modelsUrl, _server);
                return null;
            }
            catch (ModelListingError ex)
            {
                return ex.ErrorDescription;
            }
        }

        var openai = AssertEx.NotNull(_config);
        _server.SetGet("/v1/models", StubResponse.Json(401, """{"error":{"message":"Incorrect API key provided","type":"invalid_request_error","code":"invalid_api_key"}}"""));
        string? denied = await ListingErrorAsync(openai);
        AssertEx.Equal("OpenAI rejected the API key (invalid api key). Check it in Freefall Settings.", denied);

        _server.SetGet("/v1/models", StubResponse.Json(404, """{"error":"not found"}"""));
        string? notFound = await ListingErrorAsync(TransportFixtures.Minimax.MakeConfig(apiKey: Key, systemPrompt: "S"));
        AssertEx.Equal("MiniMax doesn't offer a model list at /anthropic/v1/models (404). Type the model name instead.", notFound);

        _server.SetGet("/models", StubResponse.Json(401, """{"error":{"message":"Authentication Fails"}}"""));
        string? noKey = await ListingErrorAsync(TransportFixtures.DeepSeek.MakeConfig(systemPrompt: "S"), TransportFixtures.DeepSeek.ModelsUrl);
        AssertEx.Equal("Add your DeepSeek API key in Freefall Settings.", noKey);

        int requestsBefore = _server.Requests.Count;
        string? missingKey = await ListingErrorAsync(ModelPreset.Groq.MakeConfig(systemPrompt: "S"));
        AssertEx.Equal("Add your Groq API key in Freefall Settings.", missingKey);
        AssertEx.Equal(requestsBefore, _server.Requests.Count);

        _server.SetGet("/v1/models", StubResponse.Json(200, "<html>hello</html>"));
        string? unreadable = await ListingErrorAsync(openai);
        AssertEx.Equal("OpenAI sent a model list Freefall couldn't read. Type the model name instead.", unreadable);

        _server.AnswerEverything(StubResponse.Failure(TransportErrorKind.CannotConnectToHost));
        string? down = await ListingErrorAsync(TransportFixtures.LMStudio.MakeConfig(systemPrompt: "S"));
        AssertEx.True(down?.StartsWith("Couldn't connect to LM Studio at localhost:1234.", StringComparison.Ordinal) == true, down);
        string? ollamaDown = await ListingErrorAsync(TransportFixtures.Ollama.MakeConfig(systemPrompt: "S"));
        AssertEx.Equal("Ollama isn't running. Open the Ollama app or run: ollama serve", ollamaDown);
    }

    // MARK: Driving the real AgentController

    private static AgentAction Click(int id) => new AgentAction.Click(new Target.Element(id));

    [Fact]
    public async Task TestAgentControllerRunsCommandsAsTheyStream()
    {
        var gate = new StubGate();
        _server.EnqueueChat(
            StubResponse.Sse(OAI.Role + OAI.Reasoning("click #9\n") + OAI.Text("click #3\nlo"), gate,
                OAI.Text("ok\n") + OAI.Finish() + OAI.Usage() + OAI.Done),
            StubResponse.Sse(OAI.Reply(new[] { "done" })));

        var session = MakeSession(recordEvents: false);
        var executor = new TestExecutor();
        var ui = new TestUI();
        var settings = new AgentSettings
        {
            ScreenshotPolicy = ScreenshotPolicy.Auto,
            SettleDelayMs = 0,
            SparseElementThreshold = 5
        };
        var controller = new AgentController(session, new TestPerception(), executor, ui, () => settings);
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
        AssertEx.SequenceEqual(new[] { "system", "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()!));
        AssertEx.True(Text(messages[1]).StartsWith("<screen", StringComparison.Ordinal));
        AssertEx.True(Text(messages[1]).EndsWith("<user>open safari</user>", StringComparison.Ordinal));
        AssertEx.Equal("click #3\nlook\n", Text(messages[2]));
        AssertEx.True(Text(messages[3]).EndsWith("Continue the task. Reply with commands only.", StringComparison.Ordinal), Text(messages[3]));
        AssertEx.Equal(0, ui.Errors.Count);
    }

    [Fact]
    public async Task TestAgentControllerShowsTheProvidersKeyError()
    {
        _server.EnqueueChat(StubResponse.Json(401,
            """{"error":{"message":"Incorrect API key provided","type":"invalid_request_error","code":"invalid_api_key"}}"""));
        var executor = new TestExecutor();
        var ui = new TestUI();
        var controller = new AgentController(
            MakeSession(recordEvents: false),
            new TestPerception(),
            executor,
            ui,
            () => new AgentSettings { SettleDelayMs = 0 });
        controller.Submit("open safari", InputSource.Typed);
        await TestAsyncWait.WaitUntilAsync(() => controller.Phase is AgentPhase.Error, "error");
        AssertEx.SequenceEqual(new[] { "OpenAI rejected the API key (invalid api key). Check it in Freefall Settings." }, ui.Errors);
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

        public void AgentPhaseChanged(AgentPhase phase) { }
        public void AgentActivity(string? text) { }
        public void AgentSaid(string text) { }
        public void AgentError(string text) => Errors.Add(text);
        public Task<bool> AgentConfirmAsync(string question) => Task.FromResult(true);
        public void AgentMetrics(TurnMetrics metrics) { }
        public void AgentTaskStarted(string instruction) { }
    }
}
