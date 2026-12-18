using System;
using Freefall.Contracts;
using FreefallCore;

namespace Freefall.App;

internal static class ProviderSetup
{
    public static string? SetupHint(
        AppSettings settings,
        APIKeyStore apiKeys,
        ClaudeStatus cli)
    {
        if (settings.IsCliSelected)
            return cli.CanLaunch ? null : cli.Detail ?? $"Check {settings.SelectedCliTitle} in Settings.";

        var preset = settings.ApiPreset;
        if (preset is null) return "Choose a provider in Settings.";
        if (string.IsNullOrWhiteSpace(settings.SelectedModelName))
            return $"Enter a model name for {preset.Title} in Settings.";

        if (!apiKeys.HasKey(preset.Id))
            return $"Add your {preset.Title} API key in Settings.";
        return null;
    }
}
