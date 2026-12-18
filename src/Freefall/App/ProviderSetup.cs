using System;
using Freefall.Contracts;
using FreefallCore;

namespace Freefall.App;

internal static class ProviderSetup
{
    public static string? SetupHint(
        AppSettings settings,
        APIKeyStore apiKeys,
        ClaudeStatus codex)
    {
        if (settings.IsCodexSelected)
        {
            if (!codex.IsInstalled)
                return "Install Codex CLI or choose an API provider in Settings.";
            return codex.CanLaunch ? null : codex.Detail ?? "Check Codex CLI in Settings.";
        }

        var preset = settings.ApiPreset;
        if (preset is null) return "Choose a provider in Settings.";
        if (string.IsNullOrWhiteSpace(settings.SelectedModelName))
            return $"Enter a model name for {preset.Title} in Settings.";

        if (!apiKeys.HasKey(preset.Id))
            return $"Add your {preset.Title} API key in Settings.";
        return null;
    }
}
