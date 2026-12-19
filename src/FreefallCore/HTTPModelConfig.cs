using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FreefallCore;

/// <summary>Which model backend Freefall talks to.</summary>
public enum ModelBackend
{
    /// <summary>The local Claude Code CLI (<c>ClaudeSession</c>).</summary>
    ClaudeCode,
    /// <summary>Any Anthropic Messages-compatible HTTP API with an API key: Anthropic, MiniMax, DeepSeek, Kimi, OpenRouter, …</summary>
    AnthropicApi,
    /// <summary>A local Ollama server through its native <c>/api/chat</c> endpoint.</summary>
    Ollama,
    /// <summary>Any OpenAI Chat Completions-compatible HTTP API: OpenAI, Google Gemini, Groq, LM Studio, vLLM, …</summary>
    OpenAI
}

/// <summary>
/// How the API key is sent to an Anthropic Messages-compatible API.
/// (OpenAI-compatible APIs always get <c>Authorization: Bearer</c>.)
/// Anthropic's own API only ever gets <c>x-api-key</c>, whatever this says.
/// </summary>
public enum ApiKeyHeader
{
    /// <summary><c>x-api-key: &lt;key&gt;</c> (Anthropic, MiniMax, DeepSeek).</summary>
    XApiKey,
    /// <summary><c>Authorization: Bearer &lt;key&gt;</c> (Kimi, OpenRouter).</summary>
    Bearer,
    /// <summary>Both headers: works with most gateways when the right one isn't known.</summary>
    Both
}

public static class ApiKeyHeaderExtensions
{
    /// <summary><see cref="ApiKeyHeader.XApiKey"/> for Anthropic's own API (<c>*.anthropic.com</c>), <see cref="ApiKeyHeader.Both"/> for everything else.</summary>
    public static ApiKeyHeader DefaultHeader(Uri baseUrl) =>
        HTTPModelConfig.IsAnthropicHost(baseUrl) ? ApiKeyHeader.XApiKey : ApiKeyHeader.Both;

    /// <summary><see cref="ApiKeyHeader.XApiKey"/> for Anthropic's own API (<c>*.anthropic.com</c>), <see cref="ApiKeyHeader.Both"/> for everything else.</summary>
    public static ApiKeyHeader DefaultHeader(string baseUrl) =>
        HTTPModelConfig.IsAnthropicHost(baseUrl) ? ApiKeyHeader.XApiKey : ApiKeyHeader.Both;
}

/// <summary>
/// Everything <c>HTTPModelSession</c> needs to talk to one model.
/// <see cref="ToString"/> redacts the API key and URL credentials so logging cannot leak them.
/// </summary>
public sealed record HTTPModelConfig : IEquatable<HTTPModelConfig>
{
    /// <summary>The output limit used while the model may reason.</summary>
    public const int ReasoningOutputTokens = 8192;

    public ModelBackend Backend { get; set; }
    public string BaseUrl { get; set; }
    public string Model { get; set; }
    public string ApiKey { get; set; }
    public ApiKeyHeader ApiKeyHeader { get; set; }
    public string SystemPrompt { get; set; }
    public bool DisableThinking { get; set; }
    public string? ReasoningEffort { get; set; }
    public bool SendsImages { get; set; }
    public IReadOnlyDictionary<string, string> ExtraHeaders { get; set; }
    public int MaxTokens { get; set; }
    public double? Temperature { get; set; }
    public bool PromptCaching { get; set; }
    public string OllamaKeepAlive { get; set; }
    public int OllamaContextLength { get; set; }
    public double RequestTimeout { get; set; }
    public bool CompactOlderScreens { get; set; }
    public int? HistoryTokenBudget { get; set; }
    public string ExampleUser { get; set; } = "";
    public string ExampleReply { get; set; } = "";

    public HTTPModelConfig(
        ModelBackend backend,
        string baseUrl,
        string model,
        string apiKey = "",
        string systemPrompt = "",
        bool disableThinking = true,
        int maxTokens = 1024,
        double? temperature = null,
        bool? promptCaching = null,
        string ollamaKeepAlive = "30m",
        int ollamaContextLength = 16384,
        double requestTimeout = 60,
        bool? compactOlderScreens = null,
        int? historyTokenBudget = null,
        ApiKeyHeader? apiKeyHeader = null,
        string? reasoningEffort = null,
        bool sendsImages = true,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        Backend = backend;
        BaseUrl = baseUrl;
        Model = model;
        ApiKey = apiKey;
        ApiKeyHeader = apiKeyHeader ?? ApiKeyHeaderExtensions.DefaultHeader(baseUrl);
        SystemPrompt = systemPrompt;
        DisableThinking = disableThinking;
        ReasoningEffort = reasoningEffort;
        SendsImages = sendsImages;
        ExtraHeaders = extraHeaders is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(extraHeaders, StringComparer.Ordinal);
        MaxTokens = maxTokens;
        Temperature = temperature;
        PromptCaching = promptCaching ?? DefaultPromptCaching(backend, baseUrl);
        OllamaKeepAlive = ollamaKeepAlive;
        OllamaContextLength = ollamaContextLength;
        RequestTimeout = requestTimeout;
        HistoryTokenBudget = historyTokenBudget;
        CompactOlderScreens = compactOlderScreens
            ?? (backend == ModelBackend.Ollama || (backend == ModelBackend.OpenAI && IsLocalNetworkHost(baseUrl)));
    }

    public HTTPModelConfig(
        ModelBackend backend,
        Uri baseUrl,
        string model,
        string apiKey = "",
        string systemPrompt = "",
        bool disableThinking = true,
        int maxTokens = 1024,
        double? temperature = null,
        bool? promptCaching = null,
        string ollamaKeepAlive = "30m",
        int ollamaContextLength = 16384,
        double requestTimeout = 60,
        bool? compactOlderScreens = null,
        int? historyTokenBudget = null,
        ApiKeyHeader? apiKeyHeader = null,
        string? reasoningEffort = null,
        bool sendsImages = true,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
        : this(
            backend,
            baseUrl.OriginalString,
            model,
            apiKey,
            systemPrompt,
            disableThinking,
            maxTokens,
            temperature,
            promptCaching,
            ollamaKeepAlive,
            ollamaContextLength,
            requestTimeout,
            compactOlderScreens,
            historyTokenBudget,
            apiKeyHeader,
            reasoningEffort,
            sendsImages,
            extraHeaders)
    {
    }

    public Uri? ParsedBaseUri => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri : null;

    /// <summary>True when the server runs on Ollama or an OpenAI-compatible server on localhost or the local network.</summary>
    public bool HasSmallContextWindow =>
        Backend == ModelBackend.Ollama || (Backend == ModelBackend.OpenAI && IsLocalNetwork);

    /// <summary>The history budget in estimated tokens.</summary>
    public int EffectiveHistoryTokenBudget
    {
        get
        {
            if (HistoryTokenBudget.HasValue) return Math.Max(1, HistoryTokenBudget.Value);
            if (!HasSmallContextWindow) return 120_000;
            int budget = OllamaContextLength - Math.Max(1, MaxTokens) - HTTPModelHistory.EstimatedTokens(SystemPrompt) - 256;
            return Math.Max(1, budget);
        }
    }

    /// <summary>Whether the model may spend output tokens on reasoning under the current config.</summary>
    public bool MayReason => MayReasonWith(disabledFeatures: null);

    internal bool MayReasonWith(IReadOnlySet<HTTPModelFeature>? disabledFeatures)
    {
        switch (Backend)
        {
            case ModelBackend.OpenAI:
            {
                string? effort = ReasoningEffort?.ToLowerInvariant();
                if (string.IsNullOrEmpty(effort)) return false;
                return effort != "none" || (disabledFeatures?.Contains(HTTPModelFeature.ReasoningEffort) == true);
            }
            case ModelBackend.AnthropicApi:
            {
                bool sendsThinkingField = DisableThinking && (disabledFeatures?.Contains(HTTPModelFeature.ThinkingSetting) != true);
                if (!sendsThinkingField) return true;
                return HTTPModelWire.NoThinkingSettings(Model).Thinking is null;
            }
            case ModelBackend.Ollama:
            case ModelBackend.ClaudeCode:
            default:
                return false;
        }
    }

    /// <summary>The output token limit requested for this configuration.</summary>
    public int OutputTokenLimit => OutputTokenLimitWith(disabledFeatures: null);

    internal int OutputTokenLimitWith(IReadOnlySet<HTTPModelFeature>? disabledFeatures)
    {
        int baseTokens = Math.Max(1, MaxTokens);
        return MayReasonWith(disabledFeatures) ? Math.Max(baseTokens, ReasoningOutputTokens) : baseTokens;
    }

    /// <summary>Prompt caching is enabled by default only for Anthropic's own API (<c>*.anthropic.com</c>).</summary>
    public static bool DefaultPromptCaching(ModelBackend backend, Uri baseUrl) =>
        backend == ModelBackend.AnthropicApi && IsAnthropicHost(baseUrl);

    /// <summary>Prompt caching is enabled by default only for Anthropic's own API (<c>*.anthropic.com</c>).</summary>
    public static bool DefaultPromptCaching(ModelBackend backend, string baseUrl) =>
        backend == ModelBackend.AnthropicApi && IsAnthropicHost(baseUrl);

    /// <summary>True for Anthropic's own API (<c>anthropic.com</c> and its subdomains, ignoring trailing dots).</summary>
    public static bool IsAnthropicHost(Uri url) => IsAnthropicHostName(NormalizedHost(url));

    /// <summary>True for Anthropic's own API (<c>anthropic.com</c> and its subdomains, ignoring trailing dots).</summary>
    public static bool IsAnthropicHost(string hostOrUrl) => IsAnthropicHostName(NormalizedHost(hostOrUrl));

    private static bool IsAnthropicHostName(string host) =>
        host == "anthropic.com" || host.EndsWith(".anthropic.com", StringComparison.Ordinal);

    /// <summary>The URL's host lowercased, without trailing dot(s) of a fully qualified name.</summary>
    public static string NormalizedHost(Uri url)
    {
        if (!url.IsAbsoluteUri) return "";
        return NormalizeHostString(url.Host);
    }

    /// <summary>Normalizes a host name or URL string to a lowercased host without trailing dot(s).</summary>
    public static string NormalizedHost(string hostOrUrl)
    {
        if (string.IsNullOrWhiteSpace(hostOrUrl)) return "";
        string trimmed = hostOrUrl.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ? NormalizedHost(uri) : "";
        }
        return NormalizeHostString(trimmed);
    }

    private static string NormalizeHostString(string host)
    {
        string h = host.Trim().ToLowerInvariant();
        while (h.EndsWith('.')) h = h[..^1];
        return h;
    }

    /// <summary>Host (loopback spellings and trailing dots unified) plus effective port, for matching base URLs.</summary>
    public static string EndpointKey(Uri url)
    {
        if (!url.IsAbsoluteUri) return ":";
        string host = IsLocalhost(url) ? "localhost" : NormalizedHost(url);
        string port = url.Port > 0 ? url.Port.ToString(CultureInfo.InvariantCulture) : "";
        return $"{host}:{port}";
    }

    /// <summary>Host (loopback spellings and trailing dots unified) plus effective port, for matching base URLs.</summary>
    public static string EndpointKey(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? EndpointKey(uri) : ":";

    /// <summary>Returns <paramref name="url"/> without userinfo, query, or fragment.</summary>
    public static string RedactedUrlString(Uri url)
    {
        if (!url.IsAbsoluteUri) return "<invalid URL>";
        bool hadSecrets = !string.IsNullOrEmpty(url.UserInfo) ||
                          !string.IsNullOrEmpty(url.Query) ||
                          !string.IsNullOrEmpty(url.Fragment);
        string port = url.IsDefaultPort || url.Port <= 0 ? "" : $":{url.Port}";
        string path = url.AbsolutePath;
        if (path == "/")
        {
            string beforeQuery = url.OriginalString.Split('?', '#')[0];
            if (!beforeQuery.EndsWith('/'))
                path = "";
        }
        string basePart = $"{url.Scheme}://{url.Host}{port}{path}";
        return hadSecrets ? basePart + " (credentials removed)" : basePart;
    }

    /// <summary>Returns <paramref name="url"/> without userinfo, query, or fragment.</summary>
    public static string RedactedUrlString(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? RedactedUrlString(uri) : "<invalid URL>";

    public string RedactedBaseUrl => RedactedUrlString(BaseUrl);

    public string ProviderName
    {
        get
        {
            if (Backend == ModelBackend.Ollama) return "Ollama";
            string host = NormalizedHost(BaseUrl);
            bool Matches(params string[] domains) =>
                domains.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal));

            if (Matches("minimax.io", "minimaxi.com", "minimax.chat")) return "MiniMax";
            if (Matches("anthropic.com")) return "Anthropic";
            if (Matches("deepseek.com")) return "DeepSeek";
            if (Matches("moonshot.ai", "moonshot.cn")) return "Kimi";
            if (Matches("openrouter.ai")) return "OpenRouter";
            if (Matches("openai.com")) return "OpenAI";
            if (host == "generativelanguage.googleapis.com") return "Google Gemini";
            if (Matches("groq.com")) return "Groq";
            if (IsLoopbackHost && ParsedBaseUri is { } uri)
            {
                if (uri.Port == 1234) return "LM Studio";
                if (uri.Port == 11434) return "Ollama";
            }
            return string.IsNullOrEmpty(host) ? "The model server" : host;
        }
    }

    public string HostDescription
    {
        get
        {
            if (ParsedBaseUri is not { } uri || string.IsNullOrEmpty(uri.Host)) return BaseUrl;
            return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        }
    }

    public bool IsHttps =>
        ParsedBaseUri is { } uri && string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);

    public bool IsLoopbackHost => IsLocalhost(BaseUrl);

    public bool IsLocalNetwork => IsLocalNetworkHost(BaseUrl);

    public bool AllowsKey =>
        IsHttps || (ParsedBaseUri is { } uri &&
                    string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                    IsLocalNetwork);

    /// <summary>True for <c>localhost</c> (and <c>*.localhost</c>), <c>127.x.x.x</c>, and <c>::1</c>.</summary>
    public static bool IsLocalhost(Uri url) => IsLocalhostString(NormalizedHost(url));

    /// <summary>True for <c>localhost</c> (and <c>*.localhost</c>), <c>127.x.x.x</c>, and <c>::1</c>.</summary>
    public static bool IsLocalhost(string hostOrUrl) => IsLocalhostString(NormalizedHost(hostOrUrl));

    private static bool IsLocalhostString(string host)
    {
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host == "::1" || host == "[::1]")
            return true;
        int[]? octets = IPv4Octets(host);
        return octets is not null && octets[0] == 127;
    }

    /// <summary>
    /// True for loopback hosts, <c>*.local</c>, <c>*.lan</c>, <c>*.home.arpa</c>, private and link-local IPv4 ranges
    /// (<c>10/8</c>, <c>172.16/12</c>, <c>192.168/16</c>, <c>169.254/16</c>) and private or link-local IPv6 addresses
    /// (<c>fc00::/7</c>, <c>fe80::/10</c>).
    /// </summary>
    public static bool IsLocalNetworkHost(Uri url) => IsLocalNetworkHostName(NormalizedHost(url));

    /// <summary>
    /// True for loopback hosts, <c>*.local</c>, <c>*.lan</c>, <c>*.home.arpa</c>, private and link-local IPv4 ranges,
    /// and private or link-local IPv6 addresses.
    /// </summary>
    public static bool IsLocalNetworkHost(string hostOrUrl) => IsLocalNetworkHostName(NormalizedHost(hostOrUrl));

    private static bool IsLocalNetworkHostName(string host)
    {
        if (IsLocalhostString(host)) return true;
        if (host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".lan", StringComparison.Ordinal) ||
            host.EndsWith(".home.arpa", StringComparison.Ordinal))
            return true;
        if (host.Contains(':', StringComparison.Ordinal))
        {
            string address = host.Trim('[', ']');
            return address.StartsWith("fc", StringComparison.Ordinal) ||
                   address.StartsWith("fd", StringComparison.Ordinal) ||
                   address.StartsWith("fe8", StringComparison.Ordinal) ||
                   address.StartsWith("fe9", StringComparison.Ordinal) ||
                   address.StartsWith("fea", StringComparison.Ordinal) ||
                   address.StartsWith("feb", StringComparison.Ordinal);
        }
        int[]? octets = IPv4Octets(host);
        if (octets is null) return false;
        return octets[0] == 10 ||
               (octets[0] == 192 && octets[1] == 168) ||
               (octets[0] == 169 && octets[1] == 254) ||
               (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31);
    }

    private static int[]? IPv4Octets(string host)
    {
        string[] parts = host.Split('.');
        if (parts.Length != 4) return null;
        var octets = new int[4];
        for (int i = 0; i < 4; i++)
        {
            string part = parts[i];
            if (part.Length == 0 || part.Length > 3) return null;
            for (int j = 0; j < part.Length; j++)
            {
                if (!char.IsAsciiDigit(part[j])) return null;
            }
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value is < 0 or > 255)
                return null;
            octets[i] = value;
        }
        return octets;
    }

    public string TrimmedApiKey => ApiKey.Trim();

    public bool RequiresApiKey => Backend switch
    {
        ModelBackend.AnthropicApi => true,
        ModelBackend.OpenAI => !IsLocalNetwork,
        ModelBackend.Ollama or ModelBackend.ClaudeCode => false,
        _ => true
    };

    /// <summary>What is wrong with this configuration, if anything (checked by <c>Start()</c> and before every turn).</summary>
    public HTTPModelSessionError? ValidationError()
    {
        if (EndpointValidationError() is { } problem) return problem;
        if (string.IsNullOrWhiteSpace(Model)) return HTTPModelSessionError.MissingModel(ProviderName);
        return null;
    }

    /// <summary>The checks that don't need a model (listing models): backend, base URL, and API key.</summary>
    internal HTTPModelSessionError? EndpointValidationError()
    {
        if (Backend == ModelBackend.ClaudeCode) return HTTPModelSessionError.UnsupportedBackend;
        if (ParsedBaseUri is not { } uri) return HTTPModelSessionError.InvalidBaseUrl(ProviderName);
        string scheme = uri.Scheme.ToLowerInvariant();
        if ((scheme != "http" && scheme != "https") || string.IsNullOrEmpty(uri.Host))
            return HTTPModelSessionError.InvalidBaseUrl(ProviderName);
        if (RequiresApiKey && string.IsNullOrEmpty(TrimmedApiKey))
            return HTTPModelSessionError.MissingApiKey(ProviderName);
        if (scheme == "http" && !string.IsNullOrEmpty(TrimmedApiKey) && !IsLocalNetwork)
            return HTTPModelSessionError.InsecureBaseUrl(ProviderName);
        return null;
    }

    public override string ToString()
    {
        string keyState = string.IsNullOrEmpty(ApiKey) ? "none" : "<redacted>";
        return $"HTTPModelConfig({Backend}, {RedactedBaseUrl}, model: {Model}, apiKey: {keyState})";
    }

    public bool Equals(HTTPModelConfig? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (Backend != other.Backend ||
            BaseUrl != other.BaseUrl ||
            Model != other.Model ||
            ApiKey != other.ApiKey ||
            ApiKeyHeader != other.ApiKeyHeader ||
            SystemPrompt != other.SystemPrompt ||
            DisableThinking != other.DisableThinking ||
            ReasoningEffort != other.ReasoningEffort ||
            SendsImages != other.SendsImages ||
            MaxTokens != other.MaxTokens ||
            Nullable.Compare(Temperature, other.Temperature) != 0 ||
            PromptCaching != other.PromptCaching ||
            OllamaKeepAlive != other.OllamaKeepAlive ||
            OllamaContextLength != other.OllamaContextLength ||
            Math.Abs(RequestTimeout - other.RequestTimeout) > 1e-12 ||
            CompactOlderScreens != other.CompactOlderScreens ||
            HistoryTokenBudget != other.HistoryTokenBudget ||
            ExampleUser != other.ExampleUser ||
            ExampleReply != other.ExampleReply)
            return false;

        if (ExtraHeaders.Count != other.ExtraHeaders.Count) return false;
        foreach (var kv in ExtraHeaders)
        {
            if (!other.ExtraHeaders.TryGetValue(kv.Key, out var val) || val != kv.Value)
                return false;
        }
        return true;
    }

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Backend);
        h.Add(BaseUrl);
        h.Add(Model);
        h.Add(ApiKey);
        h.Add(ApiKeyHeader);
        h.Add(SystemPrompt);
        h.Add(DisableThinking);
        h.Add(ReasoningEffort);
        h.Add(SendsImages);
        h.Add(MaxTokens);
        h.Add(Temperature);
        h.Add(PromptCaching);
        h.Add(OllamaKeepAlive);
        h.Add(OllamaContextLength);
        h.Add(RequestTimeout);
        h.Add(CompactOlderScreens);
        h.Add(HistoryTokenBudget);
        h.Add(ExampleUser);
        h.Add(ExampleReply);
        h.Add(ExtraHeaders.Count);
        return h.ToHashCode();
    }
}

/// <summary>A provider choice for Settings: where to connect, how to authenticate, and which models to offer.</summary>
public sealed record ModelPreset : IEquatable<ModelPreset>
{
    public string Id { get; }
    public string Title { get; }
    public ModelBackend Backend { get; }
    public string BaseUrl { get; }
    public string DefaultModel { get; }
    public IReadOnlyList<string> Models { get; }
    public bool NeedsApiKey { get; }
    public string? KeyPageUrl { get; }
    public ApiKeyHeader ApiKeyHeader { get; }
    public string? ReasoningEffort { get; }
    public IReadOnlySet<string> TextOnlyModels { get; }
    public string? ModelsUrl { get; }
    public bool AllowsCustomBaseUrl { get; }
    public bool IsLocal { get; }
    public IReadOnlyDictionary<string, string> ExtraHeaders { get; }
    public string SetupNote { get; }

    public ModelPreset(
        string id,
        string title,
        ModelBackend backend,
        string baseUrl,
        string defaultModel,
        IReadOnlyList<string> models,
        bool needsApiKey,
        string? keyPageUrl,
        ApiKeyHeader? apiKeyHeader = null,
        string? reasoningEffort = null,
        IEnumerable<string>? textOnlyModels = null,
        string? modelsUrl = null,
        bool allowsCustomBaseUrl = false,
        bool isLocal = false,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        string setupNote = "")
    {
        Id = id;
        Title = title;
        Backend = backend;
        BaseUrl = baseUrl;
        DefaultModel = defaultModel;
        Models = models.ToArray();
        NeedsApiKey = needsApiKey;
        KeyPageUrl = keyPageUrl;
        ApiKeyHeader = apiKeyHeader ?? ApiKeyHeaderExtensions.DefaultHeader(baseUrl);
        ReasoningEffort = reasoningEffort;
        TextOnlyModels = textOnlyModels is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(textOnlyModels, StringComparer.OrdinalIgnoreCase);
        ModelsUrl = modelsUrl;
        AllowsCustomBaseUrl = allowsCustomBaseUrl;
        IsLocal = isLocal;
        ExtraHeaders = extraHeaders is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(extraHeaders, StringComparer.Ordinal);
        SetupNote = setupNote;
    }

    public static readonly ModelPreset OpenRouter = new(
        id: "openrouter",
        title: "OpenRouter",
        backend: ModelBackend.AnthropicApi,
        baseUrl: "https://openrouter.ai/api",
        defaultModel: "openai/gpt-6-luna",
        models: new[]
        {
            "openai/gpt-6.3-astra", "openai/gpt-6.2-sol", "openai/gpt-6.1-terra", "openai/gpt-6-luna",
            "deepseek/deepseek-v4.1-flash-1214", "z-ai/glm-5.3-flash", "moonshotai/kimi-k3.1-pro",
            "anthropic/claude-opus-5.5"
        },
        needsApiKey: true,
        keyPageUrl: "https://openrouter.ai/settings/keys",
        apiKeyHeader: ApiKeyHeader.Bearer,
        modelsUrl: "https://openrouter.ai/api/v1/models",
        extraHeaders: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HTTP-Referer"] = "https://github.com/KarthikSai06/freefall-windows",
            ["X-Title"] = "Freefall"
        },
        setupNote: "Choose a model or enter its full ID from OpenRouter.");

    public static readonly ModelPreset OpenAI = new(
        id: "openai",
        title: "OpenAI",
        backend: ModelBackend.OpenAI,
        baseUrl: "https://api.openai.com/v1",
        defaultModel: "gpt-6.1-terra",
        models: new[] { "gpt-6.3-astra", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6-luna" },
        needsApiKey: true,
        keyPageUrl: "https://platform.openai.com/api-keys",
        reasoningEffort: "low",
        setupNote: "Use an OpenAI API key with billing enabled. Model access depends on your project.");

    public static readonly ModelPreset Gemini = new(
        id: "gemini",
        title: "Google Gemini",
        backend: ModelBackend.OpenAI,
        baseUrl: GeminiModels.Endpoint,
        defaultModel: "gemini-flash-lite-latest",
        models: GeminiModels.Bundled,
        needsApiKey: true,
        keyPageUrl: "https://aistudio.google.com/apikey",
        modelsUrl: GeminiModels.Catalog,
        reasoningEffort: "low",
        setupNote: "Use a Google AI Studio API key. The full catalog includes specialized models, shown in gray. Choose a chat model for desktop tasks.");

    public static readonly ModelPreset Groq = new(
        id: "groq",
        title: "Groq",
        backend: ModelBackend.OpenAI,
        baseUrl: "https://api.groq.com/openai/v1",
        defaultModel: "openai/gpt-oss-120b",
        models: new[] { "openai/gpt-oss-120b", "openai/gpt-oss-20b", "llama-3.3-70b-versatile", "llama-3.1-8b-instant" },
        needsApiKey: true,
        keyPageUrl: "https://console.groq.com/keys",
        reasoningEffort: "low",
        textOnlyModels: new[] { "openai/gpt-oss-120b", "openai/gpt-oss-20b", "llama-3.3-70b-versatile", "llama-3.1-8b-instant" },
        setupNote: "GPT-OSS and Llama use Windows control labels. Some models require enterprise access.");

    public static readonly IReadOnlyList<ModelPreset> All = new[]
    {
        OpenAI, Gemini, OpenRouter, Groq
    };

    public static ModelPreset? Preset(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    public static ModelPreset? PresetFor(Uri baseUrl, ModelBackend backend) =>
        All.FirstOrDefault(p => p.Backend == backend &&
            HTTPModelConfig.EndpointKey(p.BaseUrl) == HTTPModelConfig.EndpointKey(baseUrl));

    public bool SupportsChat(string model)
    {
        if (Id == "gemini") return GeminiModels.SupportsChat(model);
        string id = model.Trim().ToLowerInvariant();
        if (id.Length == 0 || id.Contains("whisper") || id.Contains("tts") || id.Contains("embedding") ||
            id.Contains("transcribe") || id.Contains("moderation") || id.Contains("prompt-guard") ||
            id.Contains("orpheus") || id.Contains("realtime") || id.Contains("audio") ||
            id.Contains("gpt-image") || id.Contains("image-gen") || id.Contains("rerank")) return false;
        return Id != "openai" || id.StartsWith("gpt-") || id.StartsWith("o1") ||
               id.StartsWith("o3") || id.StartsWith("o4") || id.StartsWith("ft:");
    }

    /// <summary>True when <paramref name="model"/> is one of <see cref="TextOnlyModels"/> (case-insensitive).</summary>
    public bool IsTextOnly(string model)
    {
        string id = model.Trim().ToLowerInvariant();
        return TextOnlyModels.Any(m => string.Equals(m, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Builds an <see cref="HTTPModelConfig"/> using this preset's headers, reasoning effort, and image capability.</summary>
    public HTTPModelConfig MakeConfig(
        string? model = null,
        string apiKey = "",
        string systemPrompt = "",
        string? baseUrl = null)
    {
        string chosenModel = model ?? DefaultModel;
        if (Id == "gemini") chosenModel = GeminiModels.Normalize(chosenModel);
        bool omitEffort = (Id == "groq" && chosenModel.StartsWith("llama-", StringComparison.OrdinalIgnoreCase))
            || (Id == "gemini" && !chosenModel.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase));
        return new HTTPModelConfig(
            backend: Backend,
            baseUrl: baseUrl ?? BaseUrl,
            model: chosenModel,
            apiKey: Backend == ModelBackend.Ollama ? "" : apiKey,
            systemPrompt: systemPrompt,
            apiKeyHeader: ApiKeyHeader,
            reasoningEffort: omitEffort ? null : ReasoningEffort,
            sendsImages: !IsTextOnly(chosenModel),
            extraHeaders: ExtraHeaders);
    }

    /// <summary>Builds an <see cref="HTTPModelConfig"/> using a <see cref="Uri"/> override for the base URL.</summary>
    public HTTPModelConfig MakeConfig(
        string? model,
        string apiKey,
        string systemPrompt,
        Uri? baseUrl) =>
        MakeConfig(model, apiKey, systemPrompt, baseUrl?.OriginalString);

    public bool Equals(ModelPreset? other) =>
        other is not null && Id == other.Id;

    public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
}

/// <summary>Outcome of <c>HTTPModelSession.TestConnectionAsync</c> (Settings' Test button).</summary>
public sealed record ModelConnectionTest(bool Ok, int? FirstTokenMs, int? TotalMs, string Message);

public enum HTTPModelSessionErrorKind
{
    NotConfigured,
    MissingApiKey,
    MissingModel,
    InvalidBaseUrl,
    InsecureBaseUrl,
    UnsupportedBackend
}

/// <summary>Configuration problems reported by <c>HTTPModelSession.Start()</c> / <c>Restart()</c>.</summary>
public sealed class HTTPModelSessionError : Exception, IEquatable<HTTPModelSessionError>
{
    public HTTPModelSessionErrorKind Kind { get; }
    public string? Provider { get; }
    public string ErrorDescription => Message;

    private HTTPModelSessionError(HTTPModelSessionErrorKind kind, string? provider)
        : base(FormatMessage(kind, provider))
    {
        Kind = kind;
        Provider = provider;
    }

    public static HTTPModelSessionError NotConfigured { get; } =
        new(HTTPModelSessionErrorKind.NotConfigured, null);

    public static HTTPModelSessionError UnsupportedBackend { get; } =
        new(HTTPModelSessionErrorKind.UnsupportedBackend, null);

    public static HTTPModelSessionError MissingApiKey(string provider) =>
        new(HTTPModelSessionErrorKind.MissingApiKey, provider);

    public static HTTPModelSessionError MissingModel(string provider) =>
        new(HTTPModelSessionErrorKind.MissingModel, provider);

    public static HTTPModelSessionError InvalidBaseUrl(string provider) =>
        new(HTTPModelSessionErrorKind.InvalidBaseUrl, provider);

    public static HTTPModelSessionError InsecureBaseUrl(string provider) =>
        new(HTTPModelSessionErrorKind.InsecureBaseUrl, provider);

    private static string FormatMessage(HTTPModelSessionErrorKind kind, string? provider) => kind switch
    {
        HTTPModelSessionErrorKind.NotConfigured =>
            "Choose a model provider and add its API key in Freefall Settings.",
        HTTPModelSessionErrorKind.MissingApiKey =>
            $"Add your {provider} API key in Freefall Settings.",
        HTTPModelSessionErrorKind.MissingModel =>
            $"Choose a {provider} model in Freefall Settings.",
        HTTPModelSessionErrorKind.InvalidBaseUrl =>
            $"The {provider} base URL isn't valid. Check it in Freefall Settings.",
        HTTPModelSessionErrorKind.InsecureBaseUrl =>
            $"The {provider} base URL uses http://, which would send your API key unencrypted. Use https:// (or remove the key for a server that doesn't need one) in Freefall Settings.",
        HTTPModelSessionErrorKind.UnsupportedBackend =>
            "This provider can't be used over HTTP. Choose OpenAI, Google Gemini, OpenRouter or Groq in Freefall Settings.",
        _ => "Check Freefall Settings."
    };

    public bool Equals(HTTPModelSessionError? other) =>
        other is not null && Kind == other.Kind && Provider == other.Provider;

    public override bool Equals(object? obj) => Equals(obj as HTTPModelSessionError);

    public override int GetHashCode() => HashCode.Combine(Kind, Provider);

    public static bool operator ==(HTTPModelSessionError? left, HTTPModelSessionError? right) =>
        Equals(left, right);

    public static bool operator !=(HTTPModelSessionError? left, HTTPModelSessionError? right) =>
        !Equals(left, right);
}
