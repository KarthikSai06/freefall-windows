namespace FreefallCore;

/// <summary>Public model IDs from Google's models.list. A live refresh replaces the bundled snapshot.</summary>
internal static class GeminiModels
{
    internal const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/openai";
    internal const string Catalog = "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000";

    // Keep the full catalog available before sign-in, including models requiring specialized endpoints.
    internal static readonly string[] Bundled =
    [
        "gemini-flash-lite-latest",
        "gemini-flash-latest",
        "gemini-pro-latest",
        "gemini-helium",
        "gemini-4-helium",
        "gemini-4-neon",
        "gemini-4-carbon",
        "gemini-4-hydrogen",
        "nano-banana-pro-preview",
        "lyria-4",
        "lyria-3.5",
        "lyria-3-pro-preview",
        "lyria-3-clip-preview",
        "genie-4",
        "gemma-4-31b-it",
        "gemma-4-26b-a4b-it",
        "gemini-transcribe-live-1",
        "gemini-transcribe-1",
        "gemini-robotics-er-2-streaming-preview",
        "gemini-robotics-er-2-preview",
        "gemini-omni-flash-preview",
        "gemini-omni-1.2-flash",
        "gemini-omni-1.1-flash",
        "gemini-nano-banana-3",
        "gemini-nano-banana-2.1",
        "gemini-live-duplex-1",
        "gemini-live-1",
        "gemini-embedding-2-preview",
        "gemini-embedding-2",
        "gemini-embedding-001",
        "gemini-decision-2",
        "gemini-decision-1",
        "gemini-4-live-translate",
        "gemini-4-live",
        "gemini-4-argon",
        "gemini-3.8-live-extended-thinking",
        "gemini-3.8-live",
        "gemini-3.8-flash-tts",
        "gemini-3.8-flash-lite-tts",
        "gemini-3.8-flash",
        "gemini-3.7-flash",
        "gemini-3.6-flash",
        "gemini-3.5-transcribe-live",
        "gemini-3.5-transcribe",
        "gemini-3.5-live-translate-preview",
        "gemini-3.5-flash-lite",
        "gemini-3.5-flash",
        "gemini-3.1-pro-preview-customtools",
        "gemini-3.1-pro-preview",
        "gemini-3.1-flash-tts-preview",
        "gemini-3.1-flash-live-preview",
        "gemini-3.1-flash-lite-preview",
        "gemini-3.1-flash-lite-image",
        "gemini-3.1-flash-lite",
        "gemini-3.1-flash-image-preview",
        "gemini-3.1-flash-image",
        "gemini-3-pro-image-preview",
        "gemini-3-pro-image",
        "gemini-3-flash-preview",
        "gemini-2.5-pro-preview-tts",
        "gemini-2.5-pro",
        "gemini-2.5-flash-preview-tts",
        "gemini-2.5-flash-native-audio-preview-12-2025",
        "gemini-2.5-flash-native-audio-preview-09-2025",
        "gemini-2.5-flash-native-audio-latest",
        "gemini-2.5-flash-lite",
        "gemini-2.5-flash-image",
        "gemini-2.5-flash",
        "gemini-2.5-computer-use-preview-10-2025",
        "deep-research-preview-04-2026",
        "deep-research-max-preview-04-2026",
        "aqa",
        "antigravity-preview-latest",
        "antigravity-preview-09-2026",
        "antigravity-preview-05-2026",
    ];

    public static string Normalize(string id)
    {
        var name = id.Trim();
        return name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name[7..].Trim() : name;
    }

    // These families require different APIs or return media instead of text commands.
    // Unknown and future chat IDs stay selectable, including models from the Gemma family.
    public static bool SupportsChat(string model)
    {
        var id = Normalize(model).ToLowerInvariant();
        if (id.Length == 0 || id == "aqa" || id.StartsWith("lyria-") || id.StartsWith("genie-") ||
            id.StartsWith("deep-research-") || id.StartsWith("antigravity-") ||
            id.Contains("nano-banana") || id.Contains("computer-use")) return false;
        return !id.Split('-').Any(part => part is "tts" or "transcribe" or "audio" or "embedding"
            or "live" or "decision" or "streaming" or "image" or "omni");
    }
}
