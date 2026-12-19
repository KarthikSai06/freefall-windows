using System;
using System.Collections.Generic;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.App;

/// <summary>
/// Manages API key lookup across FREEFALL_<PRESET>_API_KEY env overrides (DEBUG / CLI) and
/// DPAPI-encrypted local storage on D drive, with in-memory caching and throttled retry on failures.
/// </summary>
public sealed class APIKeyStore
{
    public static readonly APIKeyStore Shared = new();

    private readonly SecretStore _store;
    private readonly Dictionary<string, string> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _existence = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _readFailures = new(StringComparer.Ordinal);
    private static readonly TimeSpan ReadRetryInterval = TimeSpan.FromSeconds(5);

    public bool UsesKeychain { get; set; } = true;
    public int Revision { get; private set; }
    public event Action? RevisionChanged;

#if DEBUG
    public static bool AllowsEnvironmentOverride => true;
#else
    public static bool AllowsEnvironmentOverride => false;
#endif

    public APIKeyStore(SecretStore? store = null)
    {
        _store = store ?? new SecretStore();
    }

    public static string EnvironmentVariable(string presetId) =>
        $"FREEFALL_{presetId.ToUpperInvariant().Replace('-', '_')}_API_KEY";

    // Only use these for the official Google endpoint or an explicit Save action.
    internal static (string Name, string Value)? GoogleEnvironmentKey()
    {
        foreach (var name in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY" })
            if (Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } value)
                return (name, value);
        return null;
    }

    public string? EnvironmentKey(string presetId)
    {
        string? raw = Environment.GetEnvironmentVariable(EnvironmentVariable(presetId));
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    public string? OverrideKey(string presetId) =>
        AllowsEnvironmentOverride ? EnvironmentKey(presetId) : null;

    public bool KeyIsFromEnvironment(string presetId) =>
        OverrideKey(presetId) is not null;

    public bool KeychainReadFailed(string presetId)
    {
        if (OverrideKey(presetId) is not null) return false;
        if (_cache.ContainsKey(presetId)) return false;
        return _readFailures.ContainsKey(presetId);
    }

    public bool HasKey(string presetId)
    {
        if (OverrideKey(presetId) is not null) return true;
        if (_cache.TryGetValue(presetId, out string? cached)) return cached.Length > 0;
        if (!UsesKeychain) return false;
        if (_existence.TryGetValue(presetId, out bool exists)) return exists;
        bool found = _store.Exists(presetId);
        _existence[presetId] = found;
        return found;
    }

    public string Key(string presetId)
    {
        if (OverrideKey(presetId) is { } envKey) return envKey;
        if (_cache.TryGetValue(presetId, out string? cached)) return cached;
        if (!UsesKeychain) return "";

        if (_readFailures.TryGetValue(presetId, out var failedAt) &&
            DateTimeOffset.UtcNow - failedAt < ReadRetryInterval)
        {
            return "";
        }

        var result = _store.ReadValue(presetId);
        switch (result.Status)
        {
            case SecretStore.ReadStatus.Found:
                string val = (result.Value ?? "").Trim();
                _cache[presetId] = val;
                _existence[presetId] = val.Length > 0;
                _readFailures.Remove(presetId);
                return val;

            case SecretStore.ReadStatus.NotFound:
                _cache[presetId] = "";
                _existence[presetId] = false;
                _readFailures.Remove(presetId);
                return "";

            default:
                _readFailures[presetId] = DateTimeOffset.UtcNow;
                return "";
        }
    }

    public bool SetKey(string key, string presetId)
    {
        if (!UsesKeychain)
        {
            Revision++;
            RevisionChanged?.Invoke();
            return false;
        }

        string trimmed = key.Trim();
        bool ok = trimmed.Length == 0
            ? _store.Delete(presetId)
            : _store.Save(trimmed, presetId);

        if (ok)
        {
            _cache[presetId] = trimmed;
            _existence[presetId] = trimmed.Length > 0;
            _readFailures.Remove(presetId);
        }

        Revision++;
        RevisionChanged?.Invoke();
        return ok;
    }
}
