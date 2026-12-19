using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore;

// MARK: - Conversation

/// <summary>One message of the conversation <see cref="HTTPModelSession"/> keeps (backend-neutral).</summary>
public sealed record HTTPChatMessage : IEquatable<HTTPChatMessage>
{
    public enum MessageRole
    {
        User,
        Assistant
    }

    public abstract record Block
    {
        private Block() { }

        public sealed record Text(string Value) : Block;

        public sealed record Jpeg(byte[] Data) : Block, IEquatable<Jpeg>
        {
            public bool Equals(Jpeg? other) =>
                other is not null && Data.AsSpan().SequenceEqual(other.Data);

            public override int GetHashCode()
            {
                var h = new HashCode();
                h.AddBytes(Data);
                return h.ToHashCode();
            }
        }
    }

    public MessageRole Role { get; init; }
    public IReadOnlyList<Block> Blocks { get; init; }

    public HTTPChatMessage(MessageRole role, IReadOnlyList<Block> blocks)
    {
        Role = role;
        Blocks = blocks.ToArray();
    }

    public static HTTPChatMessage User(params Block[] blocks) => new(MessageRole.User, blocks);
    public static HTTPChatMessage User(IReadOnlyList<Block> blocks) => new(MessageRole.User, blocks);
    public static HTTPChatMessage Assistant(string text) => new(MessageRole.Assistant, new Block[] { new Block.Text(text) });

    /// <summary>The text blocks joined (Ollama messages carry a single string).</summary>
    public string JoinedText =>
        string.Join("\n\n", Blocks.OfType<Block.Text>().Select(t => t.Value));

    public IReadOnlyList<byte[]> Images =>
        Blocks.OfType<Block.Jpeg>().Select(j => j.Data).ToArray();

    public bool Equals(HTTPChatMessage? other) =>
        other is not null && Role == other.Role && Blocks.SequenceEqual(other.Blocks);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Role);
        foreach (var b in Blocks) h.Add(b);
        return h.ToHashCode();
    }
}

/// <summary>
/// History rules: only the newest user message keeps its screenshot, roles always alternate
/// (a user message after a turn that produced no assistant text is merged into the previous one),
/// and the history is bounded.
/// </summary>
public static class HTTPModelHistory
{
    public const string OmittedScreenshotNote = "[earlier screenshot omitted]";
    public const string OmittedElementsNote = "elements: (omitted from this earlier screen)";
    /// <summary>Replaces screenshots for models that can't read images.</summary>
    public const string ImageUnsupportedNote = "(A screenshot was taken but this model can't see images; use the element list.)";

    /// <summary><paramref name="blocks"/> with every screenshot replaced by <see cref="ImageUnsupportedNote"/>.</summary>
    public static List<HTTPChatMessage.Block> WithoutImages(IReadOnlyList<HTTPChatMessage.Block> blocks) =>
        blocks.Select(b => b is HTTPChatMessage.Block.Jpeg
            ? new HTTPChatMessage.Block.Text(ImageUnsupportedNote)
            : b).ToList();

    /// <summary><paramref name="history"/> with every screenshot replaced by <see cref="ImageUnsupportedNote"/>.</summary>
    public static List<HTTPChatMessage> WithoutImages(IReadOnlyList<HTTPChatMessage> history) =>
        history.Select(m => new HTTPChatMessage(m.Role, WithoutImages(m.Blocks))).ToList();

    /// <summary>
    /// Appends a user message: older screenshots become a short note (and older screens are compacted when asked),
    /// then the blocks are appended as a new message, or merged into the last one if it is a user message too.
    /// </summary>
    public static List<HTTPChatMessage> AppendingUser(
        IReadOnlyList<HTTPChatMessage.Block> blocks,
        IReadOnlyList<HTTPChatMessage> history,
        bool compactOlderScreens)
    {
        var result = new List<HTTPChatMessage>(history.Count + 1);
        foreach (var message in history)
        {
            if (message.Role == HTTPChatMessage.MessageRole.User)
            {
                var updated = message.Blocks.Select<HTTPChatMessage.Block, HTTPChatMessage.Block>(block => block switch
                {
                    HTTPChatMessage.Block.Jpeg => new HTTPChatMessage.Block.Text(OmittedScreenshotNote),
                    HTTPChatMessage.Block.Text t => compactOlderScreens
                        ? new HTTPChatMessage.Block.Text(CompactScreens(t.Value))
                        : block,
                    _ => block
                }).ToList();
                result.Add(new HTTPChatMessage(message.Role, updated));
            }
            else
            {
                result.Add(message);
            }
        }

        if (result.Count > 0 && result[^1].Role == HTTPChatMessage.MessageRole.User)
        {
            var merged = new List<HTTPChatMessage.Block>(result[^1].Blocks.Count + blocks.Count);
            merged.AddRange(result[^1].Blocks);
            merged.AddRange(blocks);
            result[^1] = new HTTPChatMessage(HTTPChatMessage.MessageRole.User, merged);
        }
        else
        {
            result.Add(HTTPChatMessage.User(blocks));
        }

        return result;
    }

    /// <summary>
    /// Drops the oldest user/assistant pairs once there are more than <paramref name="maxTurns"/> user messages,
    /// down to <paramref name="targetTurns"/>.
    /// </summary>
    public static List<HTTPChatMessage> Trimmed(IReadOnlyList<HTTPChatMessage> history, int maxTurns, int targetTurns)
    {
        int userCount = history.Count(m => m.Role == HTTPChatMessage.MessageRole.User);
        if (userCount <= maxTurns) return history.ToList();

        int toDrop = userCount - Math.Max(1, Math.Min(targetTurns, maxTurns));
        int start = 0;
        while (toDrop > 0 && start < history.Count)
        {
            start++;
            while (start < history.Count && history[start].Role == HTTPChatMessage.MessageRole.Assistant)
                start++;
            toDrop--;
        }

        return history.Skip(start).ToList();
    }

    /// <summary>
    /// Keeps the history within <paramref name="budgetTokens"/>: under budget nothing changes; over budget,
    /// every screen but the newest is compacted, and if that is not enough the oldest turns go.
    /// </summary>
    public static List<HTTPChatMessage> Budgeted(IReadOnlyList<HTTPChatMessage> history, int budgetTokens)
    {
        if (EstimatedTokens(history) <= budgetTokens) return history.ToList();

        var compacted = history.ToList();
        int newestUser = -1;
        for (int i = compacted.Count - 1; i >= 0; i--)
        {
            if (compacted[i].Role == HTTPChatMessage.MessageRole.User)
            {
                newestUser = i;
                break;
            }
        }

        if (newestUser >= 0)
        {
            for (int i = 0; i < newestUser; i++)
            {
                if (compacted[i].Role != HTTPChatMessage.MessageRole.User) continue;
                var updated = compacted[i].Blocks.Select<HTTPChatMessage.Block, HTTPChatMessage.Block>(block =>
                    block is HTTPChatMessage.Block.Text t
                        ? new HTTPChatMessage.Block.Text(CompactScreens(t.Value))
                        : block).ToList();
                compacted[i] = new HTTPChatMessage(compacted[i].Role, updated);
            }
        }

        return Fitted(compacted, budgetTokens);
    }

    /// <summary>
    /// Drops the oldest pairs while the estimated prompt exceeds <paramref name="budgetTokens"/>,
    /// down to ~75% of it, always keeping the newest user message.
    /// </summary>
    public static List<HTTPChatMessage> Fitted(IReadOnlyList<HTTPChatMessage> history, int budgetTokens)
    {
        if (budgetTokens <= 0 || EstimatedTokens(history) <= budgetTokens) return history.ToList();

        int target = budgetTokens * 3 / 4;
        int start = 0;
        while (start < history.Count - 1 && EstimatedTokens(history, start) > target)
        {
            start++;
            while (start < history.Count - 1 && history[start].Role == HTTPChatMessage.MessageRole.Assistant)
                start++;
        }

        return history.Skip(start).ToList();
    }

    private static int EstimatedTokens(IReadOnlyList<HTTPChatMessage> messages, int startIndex)
    {
        int total = 0;
        for (int i = startIndex; i < messages.Count; i++)
            total += EstimatedMessageTokens(messages[i]);
        return total;
    }

    /// <summary>A deliberately pessimistic token estimate (screens are dense: ids, numbers, punctuation).</summary>
    public static int EstimatedTokens(IEnumerable<HTTPChatMessage> messages)
    {
        int total = 0;
        foreach (var message in messages)
            total += EstimatedMessageTokens(message);
        return total;
    }

    private static int EstimatedMessageTokens(HTTPChatMessage message)
    {
        int sum = 4;
        foreach (var block in message.Blocks)
        {
            sum += block switch
            {
                HTTPChatMessage.Block.Text t => EstimatedTokens(t.Value),
                HTTPChatMessage.Block.Jpeg => 1_500,
                _ => 0
            };
        }
        return sum;
    }

    public static int EstimatedTokens(string text) => Encoding.UTF8.GetByteCount(text) / 3 + 1;

    /// <summary>
    /// Removes the element list, menu line, and running-app list from every <c>&lt;screen&gt;</c> block,
    /// keeping the header (app, window), the results of the last commands, and everything outside the block.
    /// </summary>
    public static string CompactScreens(string text)
    {
        if (!text.Contains("<screen", StringComparison.Ordinal)) return text;

        var output = new List<string>();
        bool inScreen = false;
        bool inFeedback = false;
        bool omitted = false;

        foreach (string line in text.Split('\n'))
        {
            if (!inScreen)
            {
                if (line.StartsWith("<screen", StringComparison.Ordinal))
                {
                    inScreen = true;
                    inFeedback = false;
                    omitted = false;
                }
                output.Add(line);
                continue;
            }

            if (line.StartsWith("</screen>", StringComparison.Ordinal))
            {
                inScreen = false;
                output.Add(line);
                continue;
            }

            if (inFeedback)
            {
                output.Add(line);
                continue;
            }

            if (line.StartsWith("results of your last commands:", StringComparison.Ordinal))
            {
                inFeedback = true;
                output.Add(line);
                continue;
            }

            bool isElementLine =
                line.StartsWith('#') ||
                line == "elements:" ||
                line.StartsWith("menu: ", StringComparison.Ordinal) ||
                line.StartsWith("running apps: ", StringComparison.Ordinal) ||
                line.StartsWith("… (list truncated", StringComparison.Ordinal);

            if (isElementLine)
            {
                if (!omitted && !line.StartsWith("running apps: ", StringComparison.Ordinal))
                {
                    output.Add(OmittedElementsNote);
                    omitted = true;
                }
                continue;
            }

            output.Add(line);
        }

        return string.Join("\n", output);
    }
}

// MARK: - Requests

/// <summary>One request to make: a snapshot of the configuration and the conversation.</summary>
public sealed class HTTPModelRequestPlan
{
    public const int ReasoningOutputTokens = HTTPModelConfig.ReasoningOutputTokens;

    public HTTPModelConfig Config { get; set; }
    public List<HTTPChatMessage> Messages { get; set; }
    public HashSet<HTTPModelFeature> DisabledFeatures { get; set; }

    public HTTPModelRequestPlan(
        HTTPModelConfig config,
        IEnumerable<HTTPChatMessage> messages,
        IEnumerable<HTTPModelFeature>? disabledFeatures = null)
    {
        Config = config;
        Messages = messages.ToList();
        DisabledFeatures = disabledFeatures is null
            ? new HashSet<HTTPModelFeature>()
            : new HashSet<HTTPModelFeature>(disabledFeatures);
        if (!config.SendsImages) DisabledFeatures.Add(HTTPModelFeature.Images);
    }

    public bool SendsThinkingField =>
        Config.DisableThinking &&
        Config.Backend != ModelBackend.OpenAI &&
        !DisabledFeatures.Contains(HTTPModelFeature.ThinkingSetting);

    public bool SendsReasoningField =>
        Config.Backend == ModelBackend.OpenAI &&
        !string.IsNullOrEmpty(Config.ReasoningEffort) &&
        !DisabledFeatures.Contains(HTTPModelFeature.ReasoningEffort);

    public bool SendsImages => !DisabledFeatures.Contains(HTTPModelFeature.Images);

    public bool SendsMaxTokensField =>
        Config.Backend == ModelBackend.OpenAI &&
        !HTTPModelWire.IsOpenAIHost(Config.BaseUrl) &&
        !DisabledFeatures.Contains(HTTPModelFeature.MaxTokensField);

    public bool MayReason => Config.MayReasonWith(DisabledFeatures);

    public int OutputTokenLimit => Config.OutputTokenLimitWith(DisabledFeatures);
}

public static class HTTPModelWire
{
    public const string AnthropicVersion = "2023-06-01";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "x-api-key", "anthropic-version", "content-type", "accept", "content-length", "host"
    };

    // MARK: URL Normalization

    /// <summary><c>{base}/v1/messages</c>, tolerating a base that already ends in <c>/v1</c> or <c>/v1/messages</c>.</summary>
    public static Uri AnthropicMessagesUrl(Uri baseUrl)
    {
        string s = baseUrl.AbsoluteUri.TrimEnd('/');
        if (s.EndsWith("/v1/messages", StringComparison.Ordinal))
            return Uri.TryCreate(s, UriKind.Absolute, out var exact) ? exact : baseUrl;
        if (s.EndsWith("/v1", StringComparison.Ordinal))
            return Uri.TryCreate(s + "/messages", UriKind.Absolute, out var v1) ? v1 : baseUrl;
        return Uri.TryCreate(s + "/v1/messages", UriKind.Absolute, out var full) ? full : baseUrl;
    }

    public static Uri AnthropicMessagesUrl(string baseUrl) =>
        AnthropicMessagesUrl(new Uri(baseUrl, UriKind.Absolute));

    /// <summary>
    /// <c>{base}{path}</c> for Ollama's native API, tolerating a base that ends in <c>/api</c> or <c>/v1</c>.
    /// </summary>
    public static Uri OllamaUrl(Uri baseUrl, string path)
    {
        string s = baseUrl.AbsoluteUri.TrimEnd('/');
        foreach (string suffix in new[] { "/api", "/v1" })
        {
            if (s.EndsWith(suffix, StringComparison.Ordinal))
                s = s[..^suffix.Length];
        }
        return Uri.TryCreate(s + path, UriKind.Absolute, out var full) ? full : baseUrl;
    }

    public static Uri OllamaUrl(string baseUrl, string path) =>
        OllamaUrl(new Uri(baseUrl, UriKind.Absolute), path);

    /// <summary>
    /// <c>{base}/chat/completions</c>, tolerating a base that already ends in <c>/chat/completions</c>;
    /// a bare host (<c>http://localhost:1234</c>) gets <c>/v1</c>.
    /// </summary>
    public static Uri OpenAIChatUrl(Uri baseUrl) =>
        Uri.TryCreate(OpenAIRoot(baseUrl) + "/chat/completions", UriKind.Absolute, out var u) ? u : baseUrl;

    public static Uri OpenAIChatUrl(string baseUrl) =>
        OpenAIChatUrl(new Uri(baseUrl, UriKind.Absolute));

    /// <summary><c>{base}/models</c> (OpenAI-format model list), with the same normalization as <see cref="OpenAIChatUrl(Uri)"/>.</summary>
    public static Uri OpenAIModelsUrl(Uri baseUrl) =>
        Uri.TryCreate(OpenAIRoot(baseUrl) + "/models", UriKind.Absolute, out var u) ? u : baseUrl;

    public static Uri OpenAIModelsUrl(string baseUrl) =>
        OpenAIModelsUrl(new Uri(baseUrl, UriKind.Absolute));

    /// <summary><c>{base}/v1/models</c> (Anthropic-format model list).</summary>
    public static Uri AnthropicModelsUrl(Uri baseUrl)
    {
        string messages = AnthropicMessagesUrl(baseUrl).AbsoluteUri;
        string prefix = messages.EndsWith("/messages", StringComparison.Ordinal)
            ? messages[..^"/messages".Length]
            : messages;
        return Uri.TryCreate(prefix + "/models", UriKind.Absolute, out var u) ? u : baseUrl;
    }

    public static Uri AnthropicModelsUrl(string baseUrl) =>
        AnthropicModelsUrl(new Uri(baseUrl, UriKind.Absolute));

    private static string OpenAIRoot(Uri baseUrl)
    {
        string s = baseUrl.AbsoluteUri.TrimEnd('/');
        foreach (string suffix in new[] { "/chat/completions", "/models" })
        {
            if (s.EndsWith(suffix, StringComparison.Ordinal))
                s = s[..^suffix.Length];
        }
        s = s.TrimEnd('/');
        if (Uri.TryCreate(s, UriKind.Absolute, out var url) &&
            (string.IsNullOrEmpty(url.AbsolutePath) || url.AbsolutePath == "/"))
        {
            s += "/v1";
        }
        return s;
    }

    // MARK: Request builders

    public static HttpRequestMessage ChatRequest(HTTPModelRequestPlan plan)
    {
        var effectivePlan = PreparePlan(plan);
        Uri url = effectivePlan.Config.Backend switch
        {
            ModelBackend.Ollama => OllamaUrl(RequireBaseUri(effectivePlan.Config), "/api/chat"),
            ModelBackend.OpenAI => OpenAIChatUrl(RequireBaseUri(effectivePlan.Config)),
            _ => AnthropicMessagesUrl(RequireBaseUri(effectivePlan.Config))
        };
        return BuildChatRequest(effectivePlan, url, HttpMethod.Post, includeBody: true);
    }

    internal static (Uri InitialUri, Func<Uri, HttpMethod, bool, HttpRequestMessage> Factory) ChatRequestFactory(HTTPModelRequestPlan plan)
    {
        var effectivePlan = PreparePlan(plan);
        Uri baseUri = RequireBaseUri(effectivePlan.Config);
        Uri initialUri = effectivePlan.Config.Backend switch
        {
            ModelBackend.Ollama => OllamaUrl(baseUri, "/api/chat"),
            ModelBackend.OpenAI => OpenAIChatUrl(baseUri),
            _ => AnthropicMessagesUrl(baseUri)
        };
        return (initialUri, (uri, method, includeBody) => BuildChatRequest(effectivePlan, uri, method, includeBody));
    }

    private static HTTPModelRequestPlan PreparePlan(HTTPModelRequestPlan plan)
    {
        var config = plan.Config;
        var messages = plan.Messages;
        if (!string.IsNullOrEmpty(config.ExampleUser) && !string.IsNullOrEmpty(config.ExampleReply))
        {
            var withExample = new List<HTTPChatMessage>(messages.Count + 2)
            {
                HTTPChatMessage.User(new HTTPChatMessage.Block.Text(config.ExampleUser)),
                HTTPChatMessage.Assistant(config.ExampleReply)
            };
            withExample.AddRange(messages);
            messages = withExample;
        }
        if (!plan.SendsImages)
        {
            messages = HTTPModelHistory.WithoutImages(messages);
        }
        return new HTTPModelRequestPlan(config, messages, plan.DisabledFeatures);
    }

    private static HttpRequestMessage BuildChatRequest(HTTPModelRequestPlan plan, Uri url, HttpMethod method, bool includeBody)
    {
        return plan.Config.Backend switch
        {
            ModelBackend.Ollama => BuildOllamaChatRequest(plan, url, method, includeBody),
            ModelBackend.OpenAI => BuildOpenAIChatRequest(plan, url, method, includeBody),
            _ => BuildAnthropicMessagesRequest(plan, url, method, includeBody)
        };
    }

    private static Uri RequireBaseUri(HTTPModelConfig config) =>
        config.ParsedBaseUri ?? throw HTTPModelFailure.InvalidRequestInstance;

    public static void ApplyExtraHeaders(HTTPModelConfig config, HttpRequestMessage request)
    {
        foreach (var kv in config.ExtraHeaders.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(kv.Key) || ReservedHeaders.Contains(kv.Key)) continue;
            request.Headers.Remove(kv.Key);
            request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
    }

    public static void ApplyApiKey(HTTPModelConfig config, ApiKeyHeader style, Uri url, HttpRequestMessage request)
    {
        string key = config.TrimmedApiKey;
        if (string.IsNullOrEmpty(key)) return;
        ApiKeyHeader effective = HTTPModelConfig.IsAnthropicHost(url) ? ApiKeyHeader.XApiKey : style;
        if (effective is ApiKeyHeader.XApiKey or ApiKeyHeader.Both)
        {
            request.Headers.Remove("x-api-key");
            request.Headers.TryAddWithoutValidation("x-api-key", key);
        }
        if (effective is ApiKeyHeader.Bearer or ApiKeyHeader.Both)
        {
            request.Headers.Remove("Authorization");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        }
    }

    public static HttpRequestMessage AnthropicMessagesRequest(HTTPModelRequestPlan plan)
    {
        var effectivePlan = PreparePlan(plan);
        Uri url = AnthropicMessagesUrl(RequireBaseUri(effectivePlan.Config));
        return BuildAnthropicMessagesRequest(effectivePlan, url, HttpMethod.Post, includeBody: true);
    }

    private static HttpRequestMessage BuildAnthropicMessagesRequest(HTTPModelRequestPlan plan, Uri url, HttpMethod method, bool includeBody)
    {
        var config = plan.Config;
        var request = new HttpRequestMessage(method, url);
        ApplyExtraHeaders(config, request);
        ApplyApiKey(config, config.ApiKeyHeader, url, request);
        request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
        if (includeBody && method != HttpMethod.Get && method != HttpMethod.Head)
        {
            request.Content = CreateJsonContent(Encode(AnthropicBody(plan)));
        }
        return request;
    }

    public static HttpRequestMessage OllamaChatRequest(HTTPModelRequestPlan plan)
    {
        var effectivePlan = PreparePlan(plan);
        Uri url = OllamaUrl(RequireBaseUri(effectivePlan.Config), "/api/chat");
        return BuildOllamaChatRequest(effectivePlan, url, HttpMethod.Post, includeBody: true);
    }

    private static HttpRequestMessage BuildOllamaChatRequest(HTTPModelRequestPlan plan, Uri url, HttpMethod method, bool includeBody)
    {
        var config = plan.Config;
        var request = new HttpRequestMessage(method, url);
        ApplyExtraHeaders(config, request);
        request.Headers.TryAddWithoutValidation("accept", "application/x-ndjson");
        if (includeBody && method != HttpMethod.Get && method != HttpMethod.Head)
        {
            request.Content = CreateJsonContent(Encode(OllamaBody(plan)));
        }
        return request;
    }

    public static HttpRequestMessage OpenAIChatRequest(HTTPModelRequestPlan plan)
    {
        var effectivePlan = PreparePlan(plan);
        Uri url = OpenAIChatUrl(RequireBaseUri(effectivePlan.Config));
        return BuildOpenAIChatRequest(effectivePlan, url, HttpMethod.Post, includeBody: true);
    }

    private static HttpRequestMessage BuildOpenAIChatRequest(HTTPModelRequestPlan plan, Uri url, HttpMethod method, bool includeBody)
    {
        var config = plan.Config;
        var request = new HttpRequestMessage(method, url);
        ApplyExtraHeaders(config, request);
        ApplyApiKey(config, ApiKeyHeader.Bearer, url, request);
        request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
        if (includeBody && method != HttpMethod.Get && method != HttpMethod.Head)
        {
            request.Content = CreateJsonContent(Encode(OpenAIBody(plan)));
        }
        return request;
    }

    private static ByteArrayContent CreateJsonContent(byte[] utf8Json)
    {
        var content = new ByteArrayContent(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public static bool IsOpenAIHost(Uri url) =>
        HTTPModelConfig.NormalizedHost(url) == "api.openai.com";

    public static bool IsOpenAIHost(string url) =>
        HTTPModelConfig.NormalizedHost(url) == "api.openai.com";

    public static SortedDictionary<string, object?> OpenAIBody(HTTPModelRequestPlan plan)
    {
        var config = plan.Config;
        string host = HTTPModelConfig.NormalizedHost(config.BaseUrl);
        bool isOpenAI = IsOpenAIHost(config.BaseUrl);

        var messages = new List<SortedDictionary<string, object?>>();
        if (!string.IsNullOrEmpty(config.SystemPrompt))
        {
            messages.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["role"] = "system",
                ["content"] = config.SystemPrompt
            });
        }

        foreach (var message in plan.Messages)
        {
            if (message.Role == HTTPChatMessage.MessageRole.Assistant)
            {
                string text = message.JoinedText;
                messages.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrEmpty(text) ? "…" : text
                });
            }
            else
            {
                messages.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["role"] = "user",
                    ["content"] = OpenAIUserContent(message.Blocks)
                });
            }
        }

        var body = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = config.Model,
            ["stream"] = true,
            ["messages"] = messages,
            [plan.SendsMaxTokensField ? "max_tokens" : "max_completion_tokens"] = plan.OutputTokenLimit
        };

        if (isOpenAI || host == "openrouter.ai" || host.EndsWith(".openrouter.ai", StringComparison.Ordinal))
        {
            body["stream_options"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["include_usage"] = true
            };
        }

        if (plan.SendsReasoningField && config.ReasoningEffort is { } effort)
            body["reasoning_effort"] = effort;

        if (config.Temperature is double temperature && double.IsFinite(temperature))
            body["temperature"] = temperature;

        return body;
    }

    private static object OpenAIUserContent(IReadOnlyList<HTTPChatMessage.Block> blocks)
    {
        bool hasImage = blocks.Any(b => b is HTTPChatMessage.Block.Jpeg);
        if (!hasImage)
        {
            string text = new HTTPChatMessage(HTTPChatMessage.MessageRole.User, blocks).JoinedText;
            return string.IsNullOrEmpty(text) ? "…" : text;
        }

        var parts = new List<SortedDictionary<string, object?>>();
        foreach (var block in blocks)
        {
            if (block is HTTPChatMessage.Block.Jpeg j)
            {
                parts.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "image_url",
                    ["image_url"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(j.Data)
                    }
                });
            }
        }

        int imageCount = parts.Count;
        foreach (var block in blocks)
        {
            if (block is HTTPChatMessage.Block.Text t && !string.IsNullOrEmpty(t.Value))
            {
                parts.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "text",
                    ["text"] = t.Value
                });
            }
        }

        if (parts.Count == imageCount)
        {
            parts.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "text",
                ["text"] = "…"
            });
        }

        return parts;
    }

    public static SortedDictionary<string, object?> AnthropicBody(HTTPModelRequestPlan plan)
    {
        var config = plan.Config;
        var body = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = config.Model,
            ["max_tokens"] = plan.OutputTokenLimit,
            ["stream"] = true
        };

        if (!string.IsNullOrEmpty(config.SystemPrompt))
        {
            if (config.PromptCaching)
            {
                body["system"] = new List<SortedDictionary<string, object?>>
                {
                    new(StringComparer.Ordinal)
                    {
                        ["type"] = "text",
                        ["text"] = config.SystemPrompt,
                        ["cache_control"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["type"] = "ephemeral"
                        }
                    }
                };
            }
            else
            {
                body["system"] = config.SystemPrompt;
            }
        }

        int lastUser = -1;
        for (int i = plan.Messages.Count - 1; i >= 0; i--)
        {
            if (plan.Messages[i].Role == HTTPChatMessage.MessageRole.User)
            {
                lastUser = i;
                break;
            }
        }

        var encodedMessages = new List<SortedDictionary<string, object?>>(plan.Messages.Count);
        for (int index = 0; index < plan.Messages.Count; index++)
        {
            var message = plan.Messages[index];
            var content = new List<SortedDictionary<string, object?>>();
            foreach (var block in message.Blocks)
            {
                switch (block)
                {
                    case HTTPChatMessage.Block.Text t when !string.IsNullOrEmpty(t.Value):
                        content.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["type"] = "text",
                            ["text"] = t.Value
                        });
                        break;
                    case HTTPChatMessage.Block.Jpeg j:
                        content.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["type"] = "image",
                            ["source"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["type"] = "base64",
                                ["media_type"] = "image/jpeg",
                                ["data"] = Convert.ToBase64String(j.Data)
                            }
                        });
                        break;
                }
            }

            if (content.Count == 0)
            {
                content.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "text",
                    ["text"] = "…"
                });
            }

            if (config.PromptCaching && index == lastUser)
            {
                content[^1]["cache_control"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "ephemeral"
                };
            }

            encodedMessages.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["role"] = message.Role == HTTPChatMessage.MessageRole.User ? "user" : "assistant",
                ["content"] = content
            });
        }

        body["messages"] = encodedMessages;

        if (plan.SendsThinkingField)
        {
            var (thinking, effort) = NoThinkingSettings(config.Model);
            if (thinking is not null)
            {
                body["thinking"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = thinking
                };
            }
            if (effort is not null)
            {
                body["output_config"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["effort"] = effort
                };
            }
        }

        if (config.Temperature is double temperature && double.IsFinite(temperature))
            body["temperature"] = temperature;

        return body;
    }

    public static (string? Thinking, string? Effort) NoThinkingSettings(string model)
    {
        string id = model.ToLowerInvariant().Replace('.', '-');
        if (id.Contains("opus-5-5", StringComparison.Ordinal) ||
            id.Contains("fable", StringComparison.Ordinal) ||
            id.Contains("mythos", StringComparison.Ordinal))
        {
            return (null, "low");
        }
        if (id.Contains("sonnet-5-5", StringComparison.Ordinal))
        {
            return ("between_tools", null);
        }
        return ("disabled", null);
    }

    public static SortedDictionary<string, object?> OllamaBody(HTTPModelRequestPlan plan)
    {
        var config = plan.Config;
        var messages = new List<SortedDictionary<string, object?>>();
        if (!string.IsNullOrEmpty(config.SystemPrompt))
        {
            messages.Add(new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["role"] = "system",
                ["content"] = config.SystemPrompt
            });
        }

        foreach (var message in plan.Messages)
        {
            var entry = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["role"] = message.Role == HTTPChatMessage.MessageRole.User ? "user" : "assistant",
                ["content"] = message.JoinedText
            };
            var images = message.Images;
            if (images.Count > 0)
            {
                entry["images"] = images.Select(Convert.ToBase64String).ToList();
            }
            messages.Add(entry);
        }

        var options = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["num_ctx"] = config.OllamaContextLength,
            ["num_predict"] = plan.OutputTokenLimit
        };
        if (config.Temperature is double temperature && double.IsFinite(temperature))
            options["temperature"] = temperature;

        var body = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = config.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["keep_alive"] = config.OllamaKeepAlive,
            ["options"] = options
        };
        if (plan.SendsThinkingField) body["think"] = false;
        return body;
    }

    public static HttpRequestMessage? WarmUpRequest(HTTPModelConfig config)
    {
        if (config.ParsedBaseUri is not { } baseUri) return null;
        return config.Backend switch
        {
            ModelBackend.OpenAI => new HttpRequestMessage(HttpMethod.Head, OpenAIChatUrl(baseUri)),
            ModelBackend.AnthropicApi => new HttpRequestMessage(HttpMethod.Head, AnthropicMessagesUrl(baseUri)),
            ModelBackend.Ollama => BuildOllamaWarmUpRequest(config, OllamaUrl(baseUri, "/api/generate"), HttpMethod.Post, includeBody: true),
            _ => null
        };
    }

    internal static (Uri InitialUri, HttpMethod Method, TimeSpan Timeout, Func<Uri, HttpMethod, bool, HttpRequestMessage> Factory)? WarmUpRequestFactory(HTTPModelConfig config)
    {
        if (config.ParsedBaseUri is not { } baseUri) return null;
        switch (config.Backend)
        {
            case ModelBackend.OpenAI:
            {
                Uri url = OpenAIChatUrl(baseUri);
                return (url, HttpMethod.Head, TimeSpan.FromSeconds(10),
                    (u, m, _) => new HttpRequestMessage(m, u));
            }
            case ModelBackend.AnthropicApi:
            {
                Uri url = AnthropicMessagesUrl(baseUri);
                return (url, HttpMethod.Head, TimeSpan.FromSeconds(10),
                    (u, m, _) => new HttpRequestMessage(m, u));
            }
            case ModelBackend.Ollama:
            {
                Uri url = OllamaUrl(baseUri, "/api/generate");
                return (url, HttpMethod.Post, TimeSpan.FromSeconds(300),
                    (u, m, includeBody) => BuildOllamaWarmUpRequest(config, u, m, includeBody));
            }
            default:
                return null;
        }
    }

    private static HttpRequestMessage BuildOllamaWarmUpRequest(HTTPModelConfig config, Uri url, HttpMethod method, bool includeBody)
    {
        var req = new HttpRequestMessage(method, url);
        if (includeBody && method != HttpMethod.Get && method != HttpMethod.Head)
        {
            var payload = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["model"] = config.Model,
                ["keep_alive"] = config.OllamaKeepAlive
            };
            req.Content = CreateJsonContent(Encode(payload));
        }
        return req;
    }

    // MARK: Model lists

    public static HttpRequestMessage ModelsRequest(HTTPModelConfig config, Uri? modelsUrl = null)
    {
        var (uri, factory) = ModelsRequestFactory(config, modelsUrl);
        return factory(uri, HttpMethod.Get, false);
    }

    public static HttpRequestMessage ModelsRequest(HTTPModelConfig config, string? modelsUrl) =>
        ModelsRequest(config, modelsUrl is null ? null : new Uri(modelsUrl, UriKind.Absolute));

    internal static (Uri InitialUri, Func<Uri, HttpMethod, bool, HttpRequestMessage> Factory) ModelsRequestFactory(HTTPModelConfig config, Uri? modelsUrl)
    {
        Uri baseUri = RequireBaseUri(config);
        Uri initialUri;
        ApiKeyHeader style;
        if (modelsUrl is not null)
        {
            initialUri = modelsUrl;
            style = ApiKeyHeader.Bearer;
        }
        else if (config.Backend is ModelBackend.AnthropicApi or ModelBackend.ClaudeCode)
        {
            initialUri = AnthropicModelsUrl(baseUri);
            style = config.ApiKeyHeader;
        }
        else if (config.Backend == ModelBackend.OpenAI)
        {
            initialUri = OpenAIModelsUrl(baseUri);
            style = ApiKeyHeader.Bearer;
        }
        else
        {
            initialUri = OllamaUrl(baseUri, "/api/tags");
            style = ApiKeyHeader.Bearer;
        }

        return (initialUri, (uri, method, _) =>
        {
            var request = new HttpRequestMessage(method, uri);
            ApplyExtraHeaders(config, request);
            if (modelsUrl?.AbsoluteUri == GeminiModels.Catalog)
            {
                if (!string.IsNullOrEmpty(config.TrimmedApiKey))
                    request.Headers.TryAddWithoutValidation("x-goog-api-key", config.TrimmedApiKey);
            }
            else if (config.Backend != ModelBackend.Ollama || modelsUrl is not null)
                ApplyApiKey(config, style, uri, request);
            if (modelsUrl is null && config.Backend == ModelBackend.AnthropicApi)
                request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
            request.Headers.TryAddWithoutValidation("accept", "application/json");
            return request;
        });
    }

    public static List<string>? ModelNamesInListBody(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return null;
        try
        {
            using var doc = JsonDocument.Parse(data.ToArray());
            var root = doc.RootElement;
            JsonElement entries;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array)
                    entries = dataProp;
                else if (root.TryGetProperty("models", out var modelsProp) && modelsProp.ValueKind == JsonValueKind.Array)
                    entries = modelsProp;
                else
                    return null;
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                entries = root;
            }
            else
            {
                return null;
            }

            var names = new List<string>();
            foreach (var entry in entries.EnumerateArray())
            {
                string? raw = entry.ValueKind switch
                {
                    JsonValueKind.String => entry.GetString(),
                    JsonValueKind.Object => JsonHelper.GetString(entry, "id")
                                            ?? JsonHelper.GetString(entry, "name")
                                            ?? JsonHelper.GetString(entry, "model"),
                    _ => null
                };
                string? name = raw?.Trim();
                if (string.IsNullOrEmpty(name)) continue;
                if (name.StartsWith("models/", StringComparison.Ordinal))
                    name = name["models/".Length..];
                if (!string.IsNullOrEmpty(name))
                    names.Add(name);
            }
            return names;
        }
        catch
        {
            return null;
        }
    }

    public static List<string>? ModelNamesInListBody(byte[] data) => ModelNamesInListBody(data.AsSpan());
    public static List<string>? ModelNamesInListBody(string json) => ModelNamesInListBody(Encoding.UTF8.GetBytes(json));

    public static byte[] Encode(SortedDictionary<string, object?> obj)
    {
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(obj, JsonOptions);
        }
        catch
        {
            throw HTTPModelFailure.InvalidRequestInstance;
        }
    }
}

// MARK: - Streaming

public abstract record HTTPStreamEvent
{
    private HTTPStreamEvent() { }

    public sealed record Started() : HTTPStreamEvent;
    public sealed record Text(string Value) : HTTPStreamEvent;
    public sealed record Usage(HTTPUsage Value) : HTTPStreamEvent;
    public sealed record StopReason(string Reason) : HTTPStreamEvent;
    public sealed record Finished() : HTTPStreamEvent;
    public sealed record FeatureRejected(HTTPModelFeature Feature) : HTTPStreamEvent;

    public static readonly Started StartedInstance = new();
    public static readonly Finished FinishedInstance = new();
}

public struct HTTPUsage : IEquatable<HTTPUsage>
{
    public int? Input { get; set; }
    public int? Output { get; set; }
    public int? CacheRead { get; set; }

    public HTTPUsage(int? input = null, int? output = null, int? cacheRead = null)
    {
        Input = input;
        Output = output;
        CacheRead = cacheRead;
    }

    public void Merge(HTTPUsage other)
    {
        if (other.Input.HasValue) Input = other.Input;
        if (other.Output.HasValue) Output = other.Output;
        if (other.CacheRead.HasValue) CacheRead = other.CacheRead;
    }

    public static HTTPUsage FromAnthropic(JsonElement usage) => new(
        input: usage.TryGetProperty("input_tokens", out var i) ? JsonHelper.GetInt(i) : null,
        output: usage.TryGetProperty("output_tokens", out var o) ? JsonHelper.GetInt(o) : null,
        cacheRead: usage.TryGetProperty("cache_read_input_tokens", out var c) ? JsonHelper.GetInt(c) : null);

    public static HTTPUsage FromOpenAI(JsonElement usage)
    {
        int? cached = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var details) &&
            details.ValueKind == JsonValueKind.Object &&
            details.TryGetProperty("cached_tokens", out var ct))
        {
            cached = JsonHelper.GetInt(ct);
        }
        if (!cached.HasValue && usage.TryGetProperty("prompt_cache_hit_tokens", out var pcht))
        {
            cached = JsonHelper.GetInt(pcht);
        }
        return new HTTPUsage(
            input: usage.TryGetProperty("prompt_tokens", out var p) ? JsonHelper.GetInt(p) : null,
            output: usage.TryGetProperty("completion_tokens", out var comp) ? JsonHelper.GetInt(comp) : null,
            cacheRead: cached);
    }

    public bool Equals(HTTPUsage other) =>
        Input == other.Input && Output == other.Output && CacheRead == other.CacheRead;

    public override bool Equals(object? obj) => obj is HTTPUsage other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Input, Output, CacheRead);
}

/// <summary>
/// Splits a byte stream into lines (LF or CRLF), keeping empty lines (they end SSE events).
/// Lines are only decoded as UTF-8 once complete, so multi-byte characters split across reads are safe.
/// </summary>
public sealed class HTTPLineSplitter
{
    private readonly List<byte> _buffer = new();

    public string? Push(byte b)
    {
        if (b != 0x0A)
        {
            _buffer.Add(b);
            return null;
        }
        string line = Decode(_buffer);
        _buffer.Clear();
        return line;
    }

    public List<string> Push(ReadOnlySpan<byte> bytes)
    {
        var lines = new List<string>();
        foreach (byte b in bytes)
        {
            if (Push(b) is { } line) lines.Add(line);
        }
        return lines;
    }

    public List<string> Push(IEnumerable<byte> bytes)
    {
        var lines = new List<string>();
        foreach (byte b in bytes)
        {
            if (Push(b) is { } line) lines.Add(line);
        }
        return lines;
    }

    public string? Finish()
    {
        if (_buffer.Count == 0) return null;
        string line = Decode(_buffer);
        _buffer.Clear();
        return line;
    }

    private static string Decode(List<byte> bytes)
    {
        int end = bytes.Count;
        if (end > 0 && bytes[end - 1] == 0x0D) end--;
        if (end == 0) return "";
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes)[..end];
        return Encoding.UTF8.GetString(span);
    }
}

/// <summary>A server-sent events parser (fields <c>event</c> and <c>data</c>; comments, <c>id</c>, and <c>retry</c> are ignored).</summary>
public sealed class SSEParser
{
    public readonly record struct Message(string? Event, string Data);

    private string? _event;
    private readonly List<string> _data = new();
    private bool _hasData;

    public Message? Feed(string line)
    {
        if (line.Length == 0) return Dispatch();
        if (line.StartsWith(':')) return null;

        string field;
        string value;
        int colon = line.IndexOf(':');
        if (colon >= 0)
        {
            field = line[..colon];
            value = line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
        }
        else
        {
            field = line;
            value = "";
        }

        switch (field)
        {
            case "event":
            {
                Message? pending = _hasData ? Dispatch() : null;
                _event = value;
                return pending;
            }
            case "data":
                _data.Add(value);
                _hasData = true;
                return null;
            default:
                return null;
        }
    }

    public Message? Finish() => Dispatch();

    private Message? Dispatch()
    {
        if (!_hasData)
        {
            _event = null;
            _data.Clear();
            return null;
        }
        var msg = new Message(_event, string.Join("\n", _data));
        _event = null;
        _data.Clear();
        _hasData = false;
        return msg;
    }
}

/// <summary>Decodes Anthropic Messages streaming events.</summary>
public static class AnthropicStreamDecoder
{
    public static List<HTTPStreamEvent> Decode(SSEParser.Message message)
    {
        if (JsonHelper.TryParseObject(message.Data) is not { } obj) return new List<HTTPStreamEvent>();
        string type = JsonHelper.GetString(obj, "type") ?? message.Event ?? "";

        switch (type)
        {
            case "message_start":
            {
                var events = new List<HTTPStreamEvent> { HTTPStreamEvent.StartedInstance };
                if (obj.TryGetProperty("message", out var msgObj) &&
                    msgObj.ValueKind == JsonValueKind.Object &&
                    msgObj.TryGetProperty("usage", out var usageObj) &&
                    usageObj.ValueKind == JsonValueKind.Object)
                {
                    events.Add(new HTTPStreamEvent.Usage(HTTPUsage.FromAnthropic(usageObj)));
                }
                return events;
            }
            case "content_block_start":
            {
                if (obj.TryGetProperty("content_block", out var blockObj) &&
                    blockObj.ValueKind == JsonValueKind.Object &&
                    JsonHelper.GetString(blockObj, "type") == "text" &&
                    JsonHelper.GetString(blockObj, "text") is { Length: > 0 } text)
                {
                    return new List<HTTPStreamEvent> { new HTTPStreamEvent.Text(text) };
                }
                return new List<HTTPStreamEvent>();
            }
            case "content_block_delta":
            {
                if (obj.TryGetProperty("delta", out var deltaObj) &&
                    deltaObj.ValueKind == JsonValueKind.Object &&
                    JsonHelper.GetString(deltaObj, "type") == "text_delta" &&
                    JsonHelper.GetString(deltaObj, "text") is { Length: > 0 } text)
                {
                    return new List<HTTPStreamEvent> { new HTTPStreamEvent.Text(text) };
                }
                return new List<HTTPStreamEvent>();
            }
            case "message_delta":
            {
                var events = new List<HTTPStreamEvent>();
                if (obj.TryGetProperty("delta", out var deltaObj) &&
                    deltaObj.ValueKind == JsonValueKind.Object &&
                    JsonHelper.GetString(deltaObj, "stop_reason") is { } reason)
                {
                    events.Add(new HTTPStreamEvent.StopReason(reason));
                }
                if (obj.TryGetProperty("usage", out var usageObj) &&
                    usageObj.ValueKind == JsonValueKind.Object)
                {
                    events.Add(new HTTPStreamEvent.Usage(HTTPUsage.FromAnthropic(usageObj)));
                }
                return events;
            }
            case "message_stop":
                return new List<HTTPStreamEvent> { HTTPStreamEvent.FinishedInstance };
            case "error":
                throw HTTPModelErrors.Failure(obj, null)
                      ?? new HTTPModelFailure.Api(null, null, null, null);
            default:
                return new List<HTTPStreamEvent>();
        }
    }
}

/// <summary>Decodes Ollama's NDJSON <c>/api/chat</c> stream.</summary>
public static class OllamaStreamDecoder
{
    public static List<HTTPStreamEvent> Decode(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length == 0 || JsonHelper.TryParseObject(trimmed) is not { } obj)
            return new List<HTTPStreamEvent>();

        if (obj.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
        {
            throw HTTPModelErrors.Failure(obj, null)
                  ?? new HTTPModelFailure.Api(null, null, null, null);
        }

        var events = new List<HTTPStreamEvent>();
        if (obj.TryGetProperty("message", out var msgObj) &&
            msgObj.ValueKind == JsonValueKind.Object &&
            JsonHelper.GetString(msgObj, "content") is { Length: > 0 } content)
        {
            events.Add(new HTTPStreamEvent.Text(content));
        }

        if (obj.TryGetProperty("done", out var doneProp) && doneProp.ValueKind == JsonValueKind.True)
        {
            int? input = obj.TryGetProperty("prompt_eval_count", out var p) ? JsonHelper.GetInt(p) : null;
            int? output = obj.TryGetProperty("eval_count", out var e) ? JsonHelper.GetInt(e) : null;
            events.Add(new HTTPStreamEvent.Usage(new HTTPUsage(input: input, output: output)));
            if (JsonHelper.GetString(obj, "done_reason") is { } reason)
                events.Add(new HTTPStreamEvent.StopReason(reason));
            events.Add(HTTPStreamEvent.FinishedInstance);
        }

        return events;
    }
}

/// <summary>Decodes OpenAI Chat Completions streaming chunks.</summary>
public static class OpenAIStreamDecoder
{
    public static List<HTTPStreamEvent> Decode(SSEParser.Message message)
    {
        string data = message.Data.Trim();
        if (data == "[DONE]") return new List<HTTPStreamEvent> { HTTPStreamEvent.FinishedInstance };
        if (JsonHelper.TryParseObject(data) is not { } obj) return new List<HTTPStreamEvent>();
        return DecodeChunk(obj);
    }

    public static List<HTTPStreamEvent> DecodeChunk(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return new List<HTTPStreamEvent>();

        if (obj.TryGetProperty("error", out var errProp) &&
            errProp.ValueKind is JsonValueKind.Object or JsonValueKind.String)
        {
            throw HTTPModelErrors.Failure(obj, null)
                  ?? new HTTPModelFailure.Api(null, null, null, null);
        }

        var events = new List<HTTPStreamEvent>();
        bool hasChoicesProp = obj.TryGetProperty("choices", out var choicesProp);
        if (hasChoicesProp || JsonHelper.GetString(obj, "object") == "chat.completion.chunk")
        {
            events.Add(HTTPStreamEvent.StartedInstance);
        }

        if (hasChoicesProp && choicesProp.ValueKind == JsonValueKind.Array)
        {
            JsonElement? chosen = null;
            JsonElement? firstChoice = null;
            foreach (var c in choicesProp.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                firstChoice ??= c;
                if (c.TryGetProperty("index", out var idxProp) && JsonHelper.GetInt(idxProp) == 0)
                {
                    chosen = c;
                    break;
                }
            }
            chosen ??= firstChoice;

            if (chosen is { } choice)
            {
                JsonElement delta = default;
                if (choice.TryGetProperty("delta", out var dProp) && dProp.ValueKind == JsonValueKind.Object)
                    delta = dProp;
                else if (choice.TryGetProperty("message", out var mProp) && mProp.ValueKind == JsonValueKind.Object)
                    delta = mProp;

                if (delta.ValueKind == JsonValueKind.Object &&
                    delta.TryGetProperty("content", out var contentProp) &&
                    ContentText(contentProp) is { Length: > 0 } text)
                {
                    events.Add(new HTTPStreamEvent.Text(text));
                }

                if (JsonHelper.GetString(choice, "finish_reason") is { } reason)
                {
                    events.Add(new HTTPStreamEvent.StopReason(NormalizedStopReason(reason)));
                }
            }
        }

        if (obj.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
        {
            events.Add(new HTTPStreamEvent.Usage(HTTPUsage.FromOpenAI(usageProp)));
        }

        return events;
    }

    public static string? ContentText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;

        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            string type = JsonHelper.GetString(part, "type") ?? "text";
            if (type == "text" && JsonHelper.GetString(part, "text") is { } t)
                sb.Append(t);
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    public static string NormalizedStopReason(string reason) => reason switch
    {
        "length" => "max_tokens",
        "content_filter" => "refusal",
        "stop" => "end_turn",
        _ => reason
    };
}

/// <summary>
/// Hides reasoning that OpenAI-compatible servers put inline in <c>content</c> as <c>&lt;think&gt;…&lt;/think&gt;</c>,
/// even when a tag is split across chunks.
/// </summary>
public sealed class ThinkTagFilter
{
    public const string OpenTag = "<think>";
    public const string CloseTag = "</think>";

    private enum State
    {
        Start,
        Thinking,
        Undecided,
        Visible
    }

    public bool HoldsUntaggedStart { get; }
    private State _state = State.Start;
    private string _pending = "";
    private bool _dropsLeadingWhitespace;

    public ThinkTagFilter(bool holdsUntaggedStart = false)
    {
        HoldsUntaggedStart = holdsUntaggedStart;
    }

    public string Feed(string text)
    {
        _pending += text;
        var output = new StringBuilder();

        while (true)
        {
            switch (_state)
            {
                case State.Start:
                {
                    string trimmed = _pending.TrimStart();
                    if (trimmed.Length == 0 ||
                        (OpenTag.StartsWith(trimmed, StringComparison.Ordinal) && trimmed.Length < OpenTag.Length))
                    {
                        return output.ToString();
                    }
                    if (trimmed.StartsWith(OpenTag, StringComparison.Ordinal))
                    {
                        _pending = trimmed[OpenTag.Length..];
                        _state = State.Thinking;
                    }
                    else
                    {
                        _state = HoldsUntaggedStart ? State.Undecided : State.Visible;
                    }
                    break;
                }

                case State.Thinking:
                {
                    int close = _pending.IndexOf(CloseTag, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        int keep = Math.Min(_pending.Length, CloseTag.Length - 1);
                        _pending = keep > 0 ? _pending[^keep..] : "";
                        return output.ToString();
                    }
                    _pending = _pending[(close + CloseTag.Length)..];
                    _dropsLeadingWhitespace = true;
                    _state = State.Visible;
                    break;
                }

                case State.Undecided:
                {
                    int close = _pending.IndexOf(CloseTag, StringComparison.Ordinal);
                    if (close < 0) return output.ToString();
                    _pending = _pending[(close + CloseTag.Length)..];
                    _dropsLeadingWhitespace = true;
                    _state = State.Visible;
                    break;
                }

                case State.Visible:
                {
                    if (_dropsLeadingWhitespace)
                    {
                        _pending = _pending.TrimStart();
                        if (_pending.Length == 0) return output.ToString();
                        _dropsLeadingWhitespace = false;
                    }
                    int open = _pending.IndexOf(OpenTag, StringComparison.Ordinal);
                    if (open >= 0)
                    {
                        output.Append(_pending.AsSpan(0, open));
                        _pending = _pending[(open + OpenTag.Length)..];
                        _state = State.Thinking;
                        continue;
                    }
                    _pending = _pending.Replace(CloseTag, "", StringComparison.Ordinal);
                    int held = PartialTagSuffixLength(_pending);
                    if (held < _pending.Length)
                        output.Append(_pending.AsSpan(0, _pending.Length - held));
                    _pending = held > 0 ? _pending[^held..] : "";
                    return output.ToString();
                }
            }
        }
    }

    public string Finish()
    {
        string result = _state == State.Thinking ? "" : _pending;
        _pending = "";
        return result;
    }

    private static int PartialTagSuffixLength(string text)
    {
        int maxLength = Math.Min(text.Length, CloseTag.Length - 1);
        for (int len = maxLength; len >= 1; len--)
        {
            string suffix = text[^len..];
            if (OpenTag.StartsWith(suffix, StringComparison.Ordinal) ||
                CloseTag.StartsWith(suffix, StringComparison.Ordinal))
            {
                return len;
            }
        }
        return 0;
    }

    public static bool MayOpenUntagged(string model)
    {
        string id = model.ToLowerInvariant();
        if (id.Contains("think", StringComparison.Ordinal) ||
            id.Contains("reasoner", StringComparison.Ordinal) ||
            id.Contains("qwq", StringComparison.Ordinal))
        {
            return true;
        }
        string[] parts = id.Split(Array.Empty<char>(), StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in parts)
        {
            int start = -1;
            for (int i = 0; i <= token.Length; i++)
            {
                bool isAlnum = i < token.Length && char.IsLetterOrDigit(token[i]);
                if (isAlnum)
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    if (token.AsSpan(start, i - start).SequenceEqual("r1"))
                        return true;
                    start = -1;
                }
            }
        }
        return false;
    }
}

// MARK: - Transport & Redirect Guard

public static class HTTPRedirectGuard
{
    public static bool IsSameOrigin(Uri? from, Uri? to)
    {
        if (from is null || to is null || !from.IsAbsoluteUri || !to.IsAbsoluteUri)
            return false;
        string fromScheme = from.Scheme.ToLowerInvariant();
        string toScheme = to.Scheme.ToLowerInvariant();
        if (fromScheme != toScheme) return false;
        if (HTTPModelConfig.NormalizedHost(from) != HTTPModelConfig.NormalizedHost(to)) return false;
        return EffectivePort(from) == EffectivePort(to);
    }

    public static bool IsSameOrigin(string? from, string? to)
    {
        if (!Uri.TryCreate(from, UriKind.Absolute, out var f) ||
            !Uri.TryCreate(to, UriKind.Absolute, out var t))
            return false;
        return IsSameOrigin(f, t);
    }

    public static bool AllowsRedirect(Uri? from, Uri? to) => IsSameOrigin(from, to);

    public static HTTPModelFailure? Failure(HttpResponseMessage response, Uri requestUri)
    {
        int status = (int)response.StatusCode;
        if (status is < 300 or >= 400 || status == 304) return null;

        Uri? target = null;
        if (response.Headers.Location is { } loc)
        {
            target = loc.IsAbsoluteUri ? loc : (Uri.TryCreate(requestUri, loc, out var resolved) ? resolved : null);
        }
        else if (response.Headers.TryGetValues("Location", out var values))
        {
            string? raw = values.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(raw) && !raw.Any(char.IsWhiteSpace))
                Uri.TryCreate(requestUri, raw, out target);
        }

        string? host = target is not null ? HTTPModelConfig.NormalizedHost(target) : null;
        if (string.IsNullOrEmpty(host)) host = null;
        return new HTTPModelFailure.Redirected(host);
    }

    private static int EffectivePort(Uri url)
    {
        if (url.Port > 0) return url.Port;
        return url.Scheme.ToLowerInvariant() switch
        {
            "https" => 443,
            "http" => 80,
            _ => -1
        };
    }
}

public static class HTTPModelTransport
{
    private const int MaxRedirects = 10;

    public static async Task RunAsync(
        HTTPModelRequestPlan initialPlan,
        HttpClient client,
        Action<HTTPStreamEvent> emit,
        CancellationToken ct = default)
    {
        var plan = new HTTPModelRequestPlan(initialPlan.Config, initialPlan.Messages, initialPlan.DisabledFeatures);
        TimeSpan idleTimeout = TimeSpan.FromSeconds(Math.Max(0.001, plan.Config.RequestTimeout));

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (initialUri, factory) = HTTPModelWire.ChatRequestFactory(plan);

            using HttpResponseMessage response = await SendWithRedirectsAsync(
                client, factory, initialUri, HttpMethod.Post, idleTimeout, ct).ConfigureAwait(false);

            int status = (int)response.StatusCode;
            if (status is < 200 or >= 300)
            {
                await using Stream errStream = await ReadResponseStreamAsync(response, ct).ConfigureAwait(false);
                string body = await ReadBodyAsync(errStream, 64 * 1024, idleTimeout, ct).ConfigureAwait(false);
                var failure = HTTPModelErrors.Failure(status, body);
                if (failure.RejectedFeature(plan) is { } feature)
                {
                    plan.DisabledFeatures.Add(feature);
                    emit(new HTTPStreamEvent.FeatureRejected(feature));
                    continue;
                }
                throw failure;
            }

            string? contentType = response.Content.Headers.ContentType?.MediaType;
            bool isJson = contentType is not null &&
                          contentType.Contains("json", StringComparison.OrdinalIgnoreCase);

            await using Stream stream = await ReadResponseStreamAsync(response, ct).ConfigureAwait(false);
            if (plan.Config.Backend == ModelBackend.Ollama)
            {
                await ReadOllamaAsync(stream, idleTimeout, emit, ct).ConfigureAwait(false);
            }
            else if (plan.Config.Backend == ModelBackend.OpenAI)
            {
                if (isJson)
                {
                    await ReadOpenAIJsonAsync(stream, idleTimeout, emit, ct).ConfigureAwait(false);
                }
                else
                {
                    bool holds = ThinkTagFilter.MayOpenUntagged(plan.Config.Model);
                    await ReadOpenAISseAsync(stream, new ThinkTagFilter(holdsUntaggedStart: holds), idleTimeout, emit, ct).ConfigureAwait(false);
                }
            }
            else if (isJson)
            {
                await ReadAnthropicJsonAsync(stream, idleTimeout, emit, ct).ConfigureAwait(false);
            }
            else
            {
                await ReadAnthropicSseAsync(stream, idleTimeout, emit, ct).ConfigureAwait(false);
            }
            return;
        }
    }

    internal static async Task<(HttpResponseMessage Response, Uri FinalUri)> SendWithRedirectsDetailedAsync(
        HttpClient client,
        Func<Uri, HttpMethod, bool, HttpRequestMessage> requestFactory,
        Uri initialUri,
        HttpMethod initialMethod,
        TimeSpan timeout,
        CancellationToken ct)
    {
        Uri currentUri = initialUri;
        HttpMethod currentMethod = initialMethod;
        bool includeBody = true;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = requestFactory(currentUri, currentMethod, includeBody);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout > TimeSpan.Zero && timeout < TimeSpan.MaxValue)
                timeoutCts.CancelAfter(timeout);

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new HTTPModelFailure.Transport(TransportErrorKind.TimedOut);
            }
            catch (Exception ex) when (ex is not HTTPModelFailure)
            {
                throw HTTPModelErrors.ClassifyException(ex, ct);
            }

            int code = (int)response.StatusCode;
            if (code is >= 300 and < 400 && code != 304)
            {
                Uri? targetUri = ResolveRedirectUri(response, currentUri);
                var redirectFailure = HTTPRedirectGuard.Failure(response, currentUri)
                                      ?? new HTTPModelFailure.Redirected(null);
                response.Dispose();

                if (targetUri is not null &&
                    HTTPRedirectGuard.IsSameOrigin(currentUri, targetUri) &&
                    hop < MaxRedirects)
                {
                    if (code is 301 or 302 or 303 && currentMethod == HttpMethod.Post)
                    {
                        currentMethod = HttpMethod.Get;
                        includeBody = false;
                    }
                    currentUri = targetUri;
                    continue;
                }

                throw redirectFailure;
            }

            return (response, currentUri);
        }

        throw new HTTPModelFailure.InvalidResponse();
    }

    internal static async Task<HttpResponseMessage> SendWithRedirectsAsync(
        HttpClient client,
        Func<Uri, HttpMethod, bool, HttpRequestMessage> requestFactory,
        Uri initialUri,
        HttpMethod initialMethod,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var (response, _) = await SendWithRedirectsDetailedAsync(
            client, requestFactory, initialUri, initialMethod, timeout, ct).ConfigureAwait(false);
        return response;
    }

    private static Uri? ResolveRedirectUri(HttpResponseMessage response, Uri currentUri)
    {
        if (response.Headers.Location is { } loc)
        {
            if (loc.IsAbsoluteUri) return loc;
            return Uri.TryCreate(currentUri, loc, out var resolved) ? resolved : null;
        }
        if (response.Headers.TryGetValues("Location", out var values))
        {
            string? raw = values.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(raw) && !raw.Any(char.IsWhiteSpace) &&
                Uri.TryCreate(currentUri, raw, out var resolved))
            {
                return resolved;
            }
        }
        return null;
    }

    private static async Task<Stream> ReadResponseStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not HTTPModelFailure && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            throw HTTPModelErrors.ClassifyException(ex, ct);
        }
    }

    internal static async Task<byte[]> ReadBytesAsync(Stream stream, int limit, TimeSpan idleTimeout, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[Math.Min(8192, Math.Max(1, limit))];
        while (ms.Length < limit)
        {
            int toRead = (int)Math.Min(buffer.Length, limit - ms.Length);
            int read = await ReadWithIdleTimeoutAsync(stream, buffer, 0, toRead, idleTimeout, ct).ConfigureAwait(false);
            if (read == 0) break;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public static async Task<string> ReadBodyAsync(Stream stream, int limit, TimeSpan idleTimeout, CancellationToken ct)
    {
        byte[] bytes = await ReadBytesAsync(stream, limit, idleTimeout, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<int> ReadWithIdleTimeoutAsync(
        Stream stream,
        byte[] buffer,
        int offset,
        int count,
        TimeSpan idleTimeout,
        CancellationToken ct)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (idleTimeout > TimeSpan.Zero && idleTimeout < TimeSpan.MaxValue)
            idleCts.CancelAfter(idleTimeout);

        try
        {
            return await stream.ReadAsync(buffer.AsMemory(offset, count), idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && idleCts.IsCancellationRequested)
        {
            throw new HTTPModelFailure.Transport(TransportErrorKind.TimedOut);
        }
        catch (Exception ex) when (ex is not HTTPModelFailure && ex is not OperationCanceledException)
        {
            throw HTTPModelErrors.ClassifyException(ex, ct);
        }
    }

    private static async Task ReadAnthropicSseAsync(
        Stream stream,
        TimeSpan idleTimeout,
        Action<HTTPStreamEvent> emit,
        CancellationToken ct)
    {
        var splitter = new HTTPLineSplitter();
        var parser = new SSEParser();
        bool finished = false;
        var strayJson = new StringBuilder();

        void Handle(string line)
        {
            if (parser.Feed(line) is { } message)
            {
                foreach (var ev in AnthropicStreamDecoder.Decode(message))
                {
                    if (ev is HTTPStreamEvent.Finished) finished = true;
                    emit(ev);
                }
            }
            else if (line.StartsWith('{') && Encoding.UTF8.GetByteCount(strayJson.ToString()) < 64 * 1024)
            {
                strayJson.Append(line);
            }
        }

        byte[] buffer = new byte[4096];
        while (true)
        {
            int read = await ReadWithIdleTimeoutAsync(stream, buffer, 0, buffer.Length, idleTimeout, ct).ConfigureAwait(false);
            if (read == 0) break;
            foreach (string line in splitter.Push(buffer.AsSpan(0, read)))
                Handle(line);
        }

        if (splitter.Finish() is { } rem) Handle(rem);
        if (parser.Finish() is { } tail)
        {
            foreach (var ev in AnthropicStreamDecoder.Decode(tail))
            {
                if (ev is HTTPStreamEvent.Finished) finished = true;
                emit(ev);
            }
        }

        if (!finished)
        {
            if (strayJson.Length > 0 &&
                JsonHelper.TryParseObject(strayJson.ToString()) is { } obj &&
                HTTPModelErrors.Failure(obj, null) is { } failure)
            {
                throw failure;
            }
            throw HTTPModelFailure.TruncatedInstance;
        }
    }

    private static async Task ReadAnthropicJsonAsync(
        Stream stream,
        TimeSpan idleTimeout,
        Action<HTTPStreamEvent> emit,
        CancellationToken ct)
    {
        string body = await ReadBodyAsync(stream, 8 * 1024 * 1024, idleTimeout, ct).ConfigureAwait(false);
        if (JsonHelper.TryParseObject(body) is not { } obj)
            throw HTTPModelFailure.InvalidResponseInstance;
        if (HTTPModelErrors.Failure(obj, null) is { } failure)
            throw failure;
        if (!obj.TryGetProperty("content", out var contentProp) || contentProp.ValueKind != JsonValueKind.Array)
            throw HTTPModelFailure.InvalidResponseInstance;

        emit(HTTPStreamEvent.StartedInstance);
        if (obj.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
            emit(new HTTPStreamEvent.Usage(HTTPUsage.FromAnthropic(usageProp)));

        var text = new StringBuilder();
        foreach (var block in contentProp.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object &&
                JsonHelper.GetString(block, "type") == "text" &&
                JsonHelper.GetString(block, "text") is { } part)
            {
                text.Append(part);
            }
        }
        if (text.Length > 0) emit(new HTTPStreamEvent.Text(text.ToString()));
        if (JsonHelper.GetString(obj, "stop_reason") is { } reason)
            emit(new HTTPStreamEvent.StopReason(reason));
        emit(HTTPStreamEvent.FinishedInstance);
    }

    private static async Task ReadOpenAISseAsync(
        Stream stream,
        ThinkTagFilter filter,
        TimeSpan idleTimeout,
        Action<HTTPStreamEvent> emit,
        CancellationToken ct)
    {
        var splitter = new HTTPLineSplitter();
        var parser = new SSEParser();
        bool finished = false;
        bool sawStopReason = false;
        var strayJson = new StringBuilder();

        void FlushFilter()
        {
            string rest = filter.Finish();
            if (!string.IsNullOrEmpty(rest)) emit(new HTTPStreamEvent.Text(rest));
        }

        void Deliver(SSEParser.Message message)
        {
            if (finished) return;
            foreach (var ev in OpenAIStreamDecoder.Decode(message))
            {
                switch (ev)
                {
                    case HTTPStreamEvent.Text t:
                    {
                        string visible = filter.Feed(t.Value);
                        if (!string.IsNullOrEmpty(visible)) emit(new HTTPStreamEvent.Text(visible));
                        continue;
                    }
                    case HTTPStreamEvent.Finished:
                        finished = true;
                        FlushFilter();
                        break;
                    case HTTPStreamEvent.StopReason:
                        sawStopReason = true;
                        break;
                }
                emit(ev);
            }
        }

        void Handle(string line)
        {
            if (parser.Feed(line) is { } message)
            {
                Deliver(message);
            }
            else if ((line.StartsWith('{') || line.StartsWith('[')) &&
                     Encoding.UTF8.GetByteCount(strayJson.ToString()) < 64 * 1024)
            {
                strayJson.Append(line);
            }
        }

        byte[] buffer = new byte[4096];
        while (true)
        {
            int read = await ReadWithIdleTimeoutAsync(stream, buffer, 0, buffer.Length, idleTimeout, ct).ConfigureAwait(false);
            if (read == 0) break;
            foreach (string line in splitter.Push(buffer.AsSpan(0, read)))
                Handle(line);
        }

        if (splitter.Finish() is { } rem) Handle(rem);
        if (parser.Finish() is { } tail) Deliver(tail);
        if (finished) return;

        string strayText = strayJson.ToString();
        JsonElement? stray = JsonHelper.TryParseObject(strayText) ?? HTTPModelErrors.FirstJsonObjectInArray(strayText);
        if (stray is { } strayObj && HTTPModelErrors.Failure(strayObj, null) is { } failure)
            throw failure;

        if (!sawStopReason)
            throw HTTPModelFailure.TruncatedInstance;

        FlushFilter();
        emit(HTTPStreamEvent.FinishedInstance);
    }

    private static async Task ReadOpenAIJsonAsync(
        Stream stream,
        TimeSpan idleTimeout,
        Action<HTTPStreamEvent> emit,
        CancellationToken ct)
    {
        string body = await ReadBodyAsync(stream, 8 * 1024 * 1024, idleTimeout, ct).ConfigureAwait(false);
        JsonElement? obj = JsonHelper.TryParseObject(body) ?? HTTPModelErrors.FirstJsonObjectInArray(body);
        if (obj is not { } root)
            throw HTTPModelFailure.InvalidResponseInstance;
        if (HTTPModelErrors.Failure(root, null) is { } failure)
            throw failure;
        if (!root.TryGetProperty("choices", out var choicesProp) || choicesProp.ValueKind != JsonValueKind.Array)
            throw HTTPModelFailure.InvalidResponseInstance;

        var events = OpenAIStreamDecoder.DecodeChunk(root);
        if (!events.Any(e => e is HTTPStreamEvent.Started))
            emit(HTTPStreamEvent.StartedInstance);

        var filter = new ThinkTagFilter(holdsUntaggedStart: true);
        foreach (var ev in events)
        {
            if (ev is not HTTPStreamEvent.Text t)
            {
                emit(ev);
                continue;
            }
            string visible = filter.Feed(t.Value) + filter.Finish();
            if (!string.IsNullOrEmpty(visible))
                emit(new HTTPStreamEvent.Text(visible));
        }
        emit(HTTPStreamEvent.FinishedInstance);
    }

    private static async Task ReadOllamaAsync(
        Stream stream,
        TimeSpan idleTimeout,
        Action<HTTPStreamEvent> emit,
        CancellationToken ct)
    {
        var splitter = new HTTPLineSplitter();
        bool started = false;
        bool finished = false;

        void Handle(string line)
        {
            var events = OllamaStreamDecoder.Decode(line);
            if (events.Count == 0 && !line.Contains("\"message\"", StringComparison.Ordinal)) return;
            if (!started)
            {
                started = true;
                emit(HTTPStreamEvent.StartedInstance);
            }
            foreach (var ev in events)
            {
                if (ev is HTTPStreamEvent.Finished) finished = true;
                emit(ev);
            }
        }

        byte[] buffer = new byte[4096];
        while (true)
        {
            int read = await ReadWithIdleTimeoutAsync(stream, buffer, 0, buffer.Length, idleTimeout, ct).ConfigureAwait(false);
            if (read == 0) break;
            foreach (string line in splitter.Push(buffer.AsSpan(0, read)))
                Handle(line);
        }

        if (splitter.Finish() is { } rem) Handle(rem);
        if (!finished) throw HTTPModelFailure.TruncatedInstance;
    }
}
