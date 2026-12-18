using FreefallCore;

namespace FreefallCore.Tests;

// Exercise wire-format compatibility and transport error handling without registering providers in Freefall.
internal static class TransportFixtures
{
    public static readonly ModelPreset Minimax = new(
        id: "minimax",
        title: "MiniMax",
        backend: ModelBackend.AnthropicApi,
        baseUrl: "https://api.minimax.io/anthropic",
        defaultModel: "DeepSeek-Flash",
        models: new[] { "DeepSeek-Flash", "MiniMax-M3.1-Flash", "MiniMax-M3" },
        needsApiKey: true,
        keyPageUrl: "https://platform.minimax.io",
        apiKeyHeader: ApiKeyHeader.XApiKey,
        setupNote: "Create an API key on the MiniMax platform and paste it here.");

    public static readonly ModelPreset DeepSeek = new(
        id: "deepseek",
        title: "DeepSeek",
        backend: ModelBackend.AnthropicApi,
        baseUrl: "https://api.deepseek.com/anthropic",
        defaultModel: "deepseek-flash",
        models: new[] { "deepseek-flash", "deepseek-v4-pro" },
        needsApiKey: true,
        keyPageUrl: "https://platform.deepseek.com/api_keys",
        apiKeyHeader: ApiKeyHeader.XApiKey,
        textOnlyModels: new[] { "deepseek-flash", "deepseek-v4-pro" },
        modelsUrl: "https://api.deepseek.com/models",
        setupNote: "Create an API key on the DeepSeek platform; DeepSeek models read the element list instead of screenshots.");

    public static readonly ModelPreset Kimi = new(
        id: "kimi",
        title: "Kimi (Moonshot)",
        backend: ModelBackend.AnthropicApi,
        baseUrl: "https://api.moonshot.ai/anthropic",
        defaultModel: "kimi-k2.7-code-highspeed",
        models: new[] { "kimi-k2.7-code-highspeed", "kimi-k3", "kimi-k2.6" },
        needsApiKey: true,
        keyPageUrl: "https://platform.moonshot.ai/console/api-keys",
        apiKeyHeader: ApiKeyHeader.Bearer,
        modelsUrl: "https://api.moonshot.ai/v1/models",
        setupNote: "Create a key at platform.moonshot.ai (for a platform.moonshot.cn key, use Other Anthropic-compatible API with https://api.moonshot.cn/anthropic).");

    public static readonly ModelPreset Gemini = new(
        id: "gemini",
        title: "Google Gemini",
        backend: ModelBackend.OpenAI,
        baseUrl: "https://generativelanguage.googleapis.com/v1beta/openai",
        defaultModel: "gemini-3.8-flash",
        models: new[] { "gemini-3.8-flash", "gemini-3.5-flash-lite", "gemini-4-hydrogen" },
        needsApiKey: true,
        keyPageUrl: "https://aistudio.google.com/apikey",
        reasoningEffort: "none",
        setupNote: "Create a free API key in Google AI Studio and paste it here.");

    public static readonly ModelPreset Anthropic = new(
        id: "anthropic",
        title: "Anthropic API",
        backend: ModelBackend.AnthropicApi,
        baseUrl: "https://api.anthropic.com",
        defaultModel: "claude-haiku-5-5",
        models: new[] { "claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5" },
        needsApiKey: true,
        keyPageUrl: "https://platform.claude.com/settings/keys",
        apiKeyHeader: ApiKeyHeader.XApiKey,
        setupNote: "Create an API key in the Claude Console (billed per token, separate from a Claude subscription).");

    public static readonly ModelPreset Ollama = new(
        id: "ollama",
        title: "Ollama (local)",
        backend: ModelBackend.Ollama,
        baseUrl: "http://localhost:11434",
        defaultModel: "qwen3.6:27b-q4_K_M",
        models: Array.Empty<string>(),
        needsApiKey: false,
        keyPageUrl: null,
        allowsCustomBaseUrl: true,
        isLocal: true,
        setupNote: "Install Ollama from ollama.com, then pull a model, e.g. ollama pull qwen3.6:27b-q4_K_M.");

    public static readonly ModelPreset LMStudio = new(
        id: "lmstudio",
        title: "LM Studio (local)",
        backend: ModelBackend.OpenAI,
        baseUrl: "http://localhost:1234/v1",
        defaultModel: "",
        models: Array.Empty<string>(),
        needsApiKey: false,
        keyPageUrl: null,
        allowsCustomBaseUrl: true,
        isLocal: true,
        setupNote: "In LM Studio, load a model and start the local server (Developer tab); no key needed.");

    public static readonly ModelPreset Custom = new(
        id: "custom",
        title: "Other Anthropic-compatible API",
        backend: ModelBackend.AnthropicApi,
        baseUrl: "https://api.example.com/anthropic",
        defaultModel: "",
        models: Array.Empty<string>(),
        needsApiKey: true,
        keyPageUrl: null,
        apiKeyHeader: ApiKeyHeader.Both,
        allowsCustomBaseUrl: true,
        setupNote: "Enter the base URL (Freefall adds /v1/messages), the model name and the key.");

    public static readonly ModelPreset CustomOpenAI = new(
        id: "custom-openai",
        title: "Other OpenAI-compatible API",
        backend: ModelBackend.OpenAI,
        baseUrl: "https://api.example.com/v1",
        defaultModel: "",
        models: Array.Empty<string>(),
        needsApiKey: false,
        keyPageUrl: null,
        allowsCustomBaseUrl: true,
        setupNote: "Enter the base URL (Freefall adds /chat/completions), the model name and, if the server needs one, the key.");
}
