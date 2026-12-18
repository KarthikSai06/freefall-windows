using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FreefallCore;

/// <summary>
/// Locates the Claude Code CLI on Windows (or Unix), checks installation and sign-in status,
/// sanitizes child environments, and builds <see cref="ClaudeLaunchConfig"/> instances.
/// </summary>
public static class ClaudeCLI
{
    public sealed record AuthInfo(bool? LoggedIn = null, string? AuthMethod = null, string? ApiProvider = null);

    private static readonly TimeSpan LookupMissCacheInterval = TimeSpan.FromSeconds(60);
    private static readonly Lock CacheLock = new();
    private static readonly Lock LookupLock = new();

    private static string? _cachedPath;
    private static DateTimeOffset? _lastLookupMiss;

    private static readonly HashSet<string> WindowsExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".cmd", ".bat", ".com", ".py"
    };

    private static readonly string[] WindowsSystemEnvKeys =
    {
        "SystemRoot", "COMSPEC", "PATHEXT", "WINDIR", "TEMP", "TMP"
    };

    // MARK: Locating the binary

    /// <summary>
    /// Returns the <c>claude</c> executable path: <paramref name="override"/> (with <c>~</c> expanded)
    /// when it names an executable file, otherwise an auto-detected install.
    /// Avoids slow PATH lookup (<c>where.exe</c>) when called on a thread with a <see cref="SynchronizationContext"/>;
    /// await <see cref="ResolveAsync"/> from UI threads first.
    /// </summary>
    public static string? Locate(string @override = "")
    {
        string trimmed = (@override ?? "").Trim();
        if (trimmed.Length > 0)
        {
            string expanded = ExpandHome(trimmed);
            if (IsExecutableFile(expanded))
                return expanded;
        }
        return AutoDetect(allowLookup: SynchronizationContext.Current is null);
    }

    /// <summary>Runs <see cref="Locate"/> off the UI thread so <c>where.exe</c> lookup can run if needed.</summary>
    public static Task<string?> ResolveAsync(string @override = "", CancellationToken ct = default) =>
        Task.Run(() => Locate(@override), ct);

    internal static string? AutoDetect(bool allowLookup)
    {
        if (CachedOrWellKnown() is { } found)
            return found;

        if (!allowLookup || LookupRecentlyMissed())
            return null;

        lock (LookupLock)
        {
            if (CachedOrWellKnown() is { } cached)
                return cached;
            if (LookupRecentlyMissed())
                return null;

            string? lookedUp = PathLookup("claude");
            if (lookedUp is not null)
            {
                lock (CacheLock)
                {
                    _cachedPath = lookedUp;
                    _lastLookupMiss = null;
                }
                return lookedUp;
            }

            lock (CacheLock)
            {
                _lastLookupMiss = DateTimeOffset.UtcNow;
            }
            return null;
        }
    }

    internal static void ClearDetectionCache()
    {
        lock (CacheLock)
        {
            _cachedPath = null;
            _lastLookupMiss = null;
        }
    }

    private static string? CachedOrWellKnown()
    {
        string? cached;
        lock (CacheLock)
        {
            cached = _cachedPath;
        }
        if (cached is not null)
        {
            if (IsExecutableFile(cached))
                return cached;
            lock (CacheLock)
            {
                if (_cachedPath == cached)
                    _cachedPath = null;
            }
        }

        foreach (string candidate in CandidatePaths())
        {
            if (IsExecutableFile(candidate))
            {
                lock (CacheLock)
                {
                    _cachedPath = candidate;
                }
                return candidate;
            }
        }

        return null;
    }

    private static bool LookupRecentlyMissed()
    {
        lock (CacheLock)
        {
            return _lastLookupMiss is { } miss &&
                   (DateTimeOffset.UtcNow - miss) < LookupMissCacheInterval;
        }
    }

    /// <summary>Well-known install locations on the current OS, most common first.</summary>
    public static IReadOnlyList<string> CandidatePaths()
    {
        if (OperatingSystem.IsWindows())
        {
            return CandidatePaths(
                userProfile: GetUserHome(),
                localAppData: Environment.GetEnvironmentVariable("LOCALAPPDATA"),
                appData: Environment.GetEnvironmentVariable("APPDATA"),
                nvmHome: Environment.GetEnvironmentVariable("NVM_HOME"),
                nvmSymlink: Environment.GetEnvironmentVariable("NVM_SYMLINK"));
        }

        return UnixCandidatePaths(GetUserHome());
    }

    internal static IReadOnlyList<string> CandidatePaths(
        string userProfile,
        string? localAppData = null,
        string? appData = null,
        string? nvmHome = null,
        string? nvmSymlink = null)
    {
        if (!OperatingSystem.IsWindows())
            return UnixCandidatePaths(userProfile);

        var paths = new List<string>();
        string resolvedLocal = localAppData ?? Path.Combine(userProfile, "AppData", "Local");
        string resolvedAppData = appData ?? Path.Combine(userProfile, "AppData", "Roaming");

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            paths.Add(Path.Combine(userProfile, ".local", "bin", "claude.exe"));
            paths.Add(Path.Combine(userProfile, ".claude", "local", "claude.exe"));
        }
        if (!string.IsNullOrWhiteSpace(resolvedLocal))
            paths.Add(Path.Combine(resolvedLocal, "Programs", "claude", "claude.exe"));
        if (!string.IsNullOrWhiteSpace(resolvedAppData))
            paths.Add(Path.Combine(resolvedAppData, "npm", "claude.cmd"));
        if (!string.IsNullOrWhiteSpace(userProfile))
            paths.Add(Path.Combine(userProfile, ".bun", "bin", "claude.exe"));

        var nvmRoots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddNvmRoot(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return;
            string full;
            try { full = Path.GetFullPath(root); }
            catch { full = root; }
            if (seenRoots.Add(full))
                nvmRoots.Add(root);
        }

        AddNvmRoot(nvmHome);
        if (!string.IsNullOrWhiteSpace(resolvedAppData))
            AddNvmRoot(Path.Combine(resolvedAppData, "nvm"));

        foreach (string root in nvmRoots)
            paths.AddRange(NvmCandidates(root));

        if (!string.IsNullOrWhiteSpace(nvmSymlink))
        {
            paths.Add(Path.Combine(nvmSymlink, "claude.exe"));
            paths.Add(Path.Combine(nvmSymlink, "claude.cmd"));
        }

        return paths;
    }

    private static IReadOnlyList<string> UnixCandidatePaths(string home)
    {
        var paths = new List<string>
        {
            Path.Combine(home, ".local", "bin", "claude"),
            Path.Combine(home, ".claude", "local", "claude"),
            "/opt/homebrew/bin/claude",
            "/usr/local/bin/claude",
            Path.Combine(home, ".npm-global", "bin", "claude"),
            Path.Combine(home, ".bun", "bin", "claude"),
        };
        paths.AddRange(NvmCandidates(Path.Combine(home, ".nvm", "versions", "node")));
        return paths;
    }

    /// <summary>NVM node versions sorted newest-first using <see cref="VersionComponents"/>.</summary>
    internal static IReadOnlyList<string> NvmCandidates(string nvmRoot)
    {
        if (string.IsNullOrWhiteSpace(nvmRoot) || !Directory.Exists(nvmRoot))
            return Array.Empty<string>();

        List<(string Name, string FullPath, int[] Version)> entries;
        try
        {
            entries = Directory.EnumerateDirectories(nvmRoot)
                .Select(dir => (Name: Path.GetFileName(dir), FullPath: dir))
                .Where(e => !string.IsNullOrEmpty(e.Name) && !e.Name.StartsWith('.'))
                .Select(e => (e.Name, e.FullPath, Version: VersionComponents(e.Name)))
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }

        entries.Sort((a, b) => CompareVersionsDescending(a.Version, b.Version));

        var result = new List<string>(entries.Count * 2);
        foreach (var entry in entries)
        {
            if (OperatingSystem.IsWindows())
            {
                result.Add(Path.Combine(entry.FullPath, "claude.exe"));
                result.Add(Path.Combine(entry.FullPath, "claude.cmd"));
            }
            else
            {
                result.Add(Path.Combine(entry.FullPath, "bin", "claude"));
            }
        }
        return result;
    }

    /// <summary><c>"v20.11.1"</c> -> <c>[20, 11, 1]</c>. Non-numeric suffixes/parts count as 0.</summary>
    public static int[] VersionComponents(string name)
    {
        if (string.IsNullOrEmpty(name))
            return Array.Empty<int>();

        ReadOnlySpan<char> span = name.AsSpan();
        if (span.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            span = span[1..];

        string[] parts = span.ToString().Split('.');
        int[] nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            int digits = 0;
            while (digits < part.Length && char.IsAsciiDigit(part[digits]))
                digits++;
            nums[i] = digits > 0 && int.TryParse(part.AsSpan(0, digits), out int n) ? n : 0;
        }
        return nums;
    }

    private static int CompareVersionsDescending(int[] a, int[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            int cmp = b[i].CompareTo(a[i]);
            if (cmp != 0)
                return cmp;
        }
        return b.Length.CompareTo(a.Length);
    }

    internal static string? PathLookup(string command = "claude")
    {
        var env = SanitizedEnvironment();
        if (OperatingSystem.IsWindows())
        {
            string systemWhere = Path.Combine(Environment.SystemDirectory, "where.exe");
            string whereExe = File.Exists(systemWhere) ? systemWhere : "where.exe";
            var output = ClaudeProcessRunner.Run(whereExe, new[] { command }, env, timeout: TimeSpan.FromSeconds(3));
            if (output is null || output.TimedOut || output.Status != 0)
                return null;

            string? best = null;
            int bestRank = int.MaxValue;
            foreach (string raw in output.Stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = raw.Trim();
                if (!IsExecutableFile(candidate))
                    continue;
                int rank = WindowsPathRank(candidate);
                if (rank < bestRank)
                {
                    best = candidate;
                    bestRank = rank;
                    if (rank == 0)
                        break;
                }
            }
            return best;
        }

        var unixOut = ClaudeProcessRunner.Run("/bin/sh", new[] { "-lc", $"command -v {command}" }, env, timeout: TimeSpan.FromSeconds(3));
        if (unixOut is null || unixOut.TimedOut || unixOut.Status != 0)
            return null;

        string[] lines = unixOut.Stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string candidate = lines[i].Trim();
            if (candidate.StartsWith('/') && IsExecutableFile(candidate))
                return candidate;
        }
        return null;
    }

    private static int WindowsPathRank(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".exe" => 0,
            ".cmd" => 1,
            ".bat" => 2,
            ".com" => 3,
            ".py" => 4,
            _ => 5,
        };
    }

    public static bool IsExecutableFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            if (!File.Exists(path))
                return false;
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.Directory) != 0)
                return false;

            var info = new FileInfo(path);
            if (info.Length <= 0)
                return false;

            if (OperatingSystem.IsWindows())
                return WindowsExecutableExtensions.Contains(Path.GetExtension(path));

            UnixFileMode mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch
        {
            return false;
        }
    }

    // MARK: Status

    /// <summary>
    /// Checks whether the CLI is installed and signed in by running <c>claude --version</c>
    /// and <c>claude auth status</c> concurrently off the UI thread. Never throws.
    /// </summary>
    public static async Task<ClaudeStatus> StatusAsync(string @override = "", CancellationToken ct = default)
    {
        (string? located, string cwd) = await Task.Run(() => (Locate(@override), DefaultWorkingDirectory()), ct)
            .ConfigureAwait(false);

        if (located is null)
        {
            return new ClaudeStatus
            {
                Detail = "Claude Code isn't installed. Install it, then run claude auth login in Terminal."
            };
        }

        var env = SanitizedEnvironment();
        Task<ClaudeProcessOutput?> versionTask = ClaudeProcessRunner.RunAsync(
            located, new[] { "--version" }, env, cwd, TimeSpan.FromSeconds(5), ct);
        Task<ClaudeProcessOutput?> authTask = ClaudeProcessRunner.RunAsync(
            located, new[] { "auth", "status" }, env, cwd, TimeSpan.FromSeconds(5), ct);
        Task<bool> savedTask = Task.Run(HasSavedLogin, ct);

        await Task.WhenAll(versionTask, authTask, savedTask).ConfigureAwait(false);

        bool hasApiKey = env.TryGetValue("ANTHROPIC_API_KEY", out string? apiKey) &&
                         !string.IsNullOrWhiteSpace(apiKey);

        return InterpretStatus(
            located,
            await versionTask.ConfigureAwait(false),
            await authTask.ConfigureAwait(false),
            hasApiKey,
            await savedTask.ConfigureAwait(false));
    }

    internal static bool HasSavedLogin()
    {
        string home = GetUserHome();
        string? customConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        string configDir = !string.IsNullOrWhiteSpace(customConfigDir)
            ? customConfigDir
            : Path.Combine(home, ".claude");

        if (File.Exists(Path.Combine(configDir, ".credentials.json")))
            return true;

        if (OperatingSystem.IsMacOS())
        {
            var lookup = ClaudeProcessRunner.Run(
                "/usr/bin/security",
                new[] { "find-generic-password", "-s", "Claude Code-credentials" },
                workingDirectory: home,
                timeout: TimeSpan.FromSeconds(3));
            if (lookup is { TimedOut: false, Status: 0 })
                return true;
        }

        if (HasOAuthAccountInFile(Path.Combine(home, ".claude.json")))
            return true;

        string configClaudeJson = Path.Combine(configDir, ".claude.json");
        if (!string.Equals(configClaudeJson, Path.Combine(home, ".claude.json"), StringComparison.OrdinalIgnoreCase) &&
            HasOAuthAccountInFile(configClaudeJson))
        {
            return true;
        }

        return false;
    }

    private static bool HasOAuthAccountInFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            using FileStream fs = File.OpenRead(path);
            using JsonDocument doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("oauthAccount", out JsonElement account) &&
                account.ValueKind == JsonValueKind.Object)
            {
                using JsonElement.ObjectEnumerator enumerator = account.EnumerateObject();
                return enumerator.MoveNext();
            }
        }
        catch
        {
            // Ignore malformed or unreadable config files.
        }
        return false;
    }

    /// <summary>Builds a <see cref="ClaudeStatus"/> from <c>--version</c> and <c>auth status</c> output.</summary>
    public static ClaudeStatus InterpretStatus(
        string path,
        ClaudeProcessOutput? version,
        ClaudeProcessOutput? auth,
        bool hasApiKey,
        bool hasSavedLogin = false)
    {
        string? parsedVersion = version is { TimedOut: false, Status: 0 }
            ? ParseVersion(version.Stdout)
            : null;

        AuthInfo? parsed = auth is { TimedOut: false }
            ? ParseAuthStatus(auth.Stdout, auth.Stderr)
            : null;

        bool loggedIn = parsed?.LoggedIn ?? false;
        string? authMethod = parsed?.AuthMethod;

        if (!loggedIn && hasApiKey)
        {
            loggedIn = true;
            authMethod = "api_key";
        }

        if (!loggedIn && hasSavedLogin)
        {
            return new ClaudeStatus
            {
                CliPath = path,
                Version = parsedVersion,
                LoggedIn = true,
                AuthMethod = "claude.ai",
                Detail = "Using your Claude Code sign-in",
            };
        }

        string detail;
        if (loggedIn)
        {
            detail = DescribeSignIn(authMethod, parsed?.ApiProvider);
        }
        else if (parsed?.LoggedIn == false)
        {
            detail = "Claude Code isn't signed in. Run claude in Terminal once and sign in there.";
        }
        else if (auth?.TimedOut == true)
        {
            detail = "Couldn't check the sign-in status (claude auth status timed out).";
        }
        else if (version is null || version.TimedOut || version.Status != 0)
        {
            detail = $"Found Claude Code at {path}, but it didn't run. Try reinstalling it.";
        }
        else
        {
            detail = "Couldn't check the sign-in status. Run claude auth login in Terminal if Freefall can't reach Claude.";
        }

        return new ClaudeStatus
        {
            CliPath = path,
            Version = parsedVersion,
            LoggedIn = loggedIn,
            AuthMethod = authMethod,
            Detail = detail,
        };
    }

    /// <summary><c>"2.1.337 (Claude Code)"</c> -> <c>"2.1.337"</c>. Falls back to the first non-empty line.</summary>
    public static string? ParseVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;

        string? firstLine = null;
        foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = raw.Trim();
            if (trimmed.Length > 0)
            {
                firstLine = trimmed;
                break;
            }
        }
        if (firstLine is null)
            return null;

        foreach (string token in firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (char.IsAsciiDigit(token[0]))
                return token;
        }

        return firstLine.Length <= 40 ? firstLine : firstLine[..40];
    }

    /// <summary>Parses <c>claude auth status</c> JSON (even with surrounding text) or plain-text output.</summary>
    public static AuthInfo? ParseAuthStatus(string stdout, string stderr)
    {
        int start = stdout.IndexOf('{');
        int end = stdout.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(stdout.AsMemory(start, end - start + 1));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    JsonElement root = doc.RootElement;
                    bool? loggedIn = null;
                    if (root.TryGetProperty("loggedIn", out JsonElement li))
                    {
                        loggedIn = li.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            JsonValueKind.String => li.GetString()?.ToLowerInvariant() is "true" or "yes" or "1",
                            _ => null,
                        };
                    }

                    string? authMethod = null;
                    if (root.TryGetProperty("authMethod", out JsonElement am) &&
                        am.ValueKind == JsonValueKind.String &&
                        am.GetString() is { Length: > 0 } methodStr)
                    {
                        authMethod = methodStr;
                    }

                    string? apiProvider = null;
                    if (root.TryGetProperty("apiProvider", out JsonElement ap) &&
                        ap.ValueKind == JsonValueKind.String)
                    {
                        apiProvider = ap.GetString();
                    }

                    return new AuthInfo(loggedIn, authMethod, apiProvider);
                }
            }
            catch (JsonException)
            {
                // Fall back to plain-text parsing below.
            }
        }

        string text = (stdout + "\n" + stderr).ToLowerInvariant();
        if (text.Contains("not logged in", StringComparison.Ordinal) ||
            text.Contains("not signed in", StringComparison.Ordinal) ||
            text.Contains("logged out", StringComparison.Ordinal))
        {
            return new AuthInfo(LoggedIn: false);
        }
        if (text.Contains("logged in", StringComparison.Ordinal) ||
            text.Contains("signed in", StringComparison.Ordinal))
        {
            return new AuthInfo(LoggedIn: true);
        }
        return null;
    }

    public static string DescribeSignIn(string? method, string? provider)
    {
        if (!string.IsNullOrEmpty(provider) && !provider.Equals("firstParty", StringComparison.OrdinalIgnoreCase))
        {
            string name = provider.ToLowerInvariant() switch
            {
                "bedrock" => "Amazon Bedrock",
                "vertex" => "Google Vertex AI",
                "foundry" => "Microsoft Foundry",
                _ => provider,
            };
            return $"Using {name}";
        }

        string m = (method ?? "").ToLowerInvariant();
        if (m.Contains("claude.ai", StringComparison.Ordinal) ||
            m.Contains("claudeai", StringComparison.Ordinal) ||
            m.Contains("oauth", StringComparison.Ordinal) ||
            m.Contains("subscription", StringComparison.Ordinal))
        {
            return "Signed in with claude.ai";
        }
        if (m.Contains("api", StringComparison.Ordinal))
            return "Using an Anthropic API key";
        if (m.Contains("console", StringComparison.Ordinal))
            return "Signed in with the Anthropic Console";

        return m.Length == 0 || m == "none" ? "Signed in" : $"Signed in ({method})";
    }

    // MARK: Environment & launch configuration

    /// <summary>
    /// Builds a sanitized child environment that strips parent Claude Code session variables
    /// while preserving user configuration (<c>CLAUDE_CODE_USE_*</c>, etc.), API credentials,
    /// Windows system variables (<c>SystemRoot</c>, <c>COMSPEC</c>, <c>PATHEXT</c>, <c>WINDIR</c>,
    /// <c>USERPROFILE</c>, <c>APPDATA</c>, <c>LOCALAPPDATA</c>, <c>HOME</c>, <c>TEMP</c>, <c>TMP</c>),
    /// and updates <c>PATH</c> with common CLI install locations.
    /// </summary>
    public static Dictionary<string, string> SanitizedEnvironment(IReadOnlyDictionary<string, string>? baseEnv = null)
    {
        StringComparer comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var env = new Dictionary<string, string>(comparer);

        if (baseEnv is null)
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string val && ShouldKeepEnvKey(key))
                    env[key] = val;
            }
        }
        else
        {
            foreach (var kv in baseEnv)
            {
                if (ShouldKeepEnvKey(kv.Key))
                    env[kv.Key] = kv.Value;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            // Ensure core Windows system keys remain available if a caller passed a sparse custom dict.
            foreach (string sysKey in WindowsSystemEnvKeys)
            {
                if (!env.ContainsKey(sysKey) && Environment.GetEnvironmentVariable(sysKey) is { Length: > 0 } sysVal)
                    env[sysKey] = sysVal;
            }

            string userProfile = GetValue(env, "USERPROFILE")
                ?? GetValue(env, "HOME")
                ?? (baseEnv is null ? GetUserHome() : "");
            string? localAppData = GetValue(env, "LOCALAPPDATA")
                ?? (baseEnv is null ? Environment.GetEnvironmentVariable("LOCALAPPDATA") : null);
            string? appData = GetValue(env, "APPDATA")
                ?? (baseEnv is null ? Environment.GetEnvironmentVariable("APPDATA") : null);

            var extra = new List<string>();
            if (!string.IsNullOrEmpty(userProfile))
            {
                extra.Add(Path.Combine(userProfile, ".local", "bin"));
                extra.Add(Path.Combine(userProfile, ".claude", "local"));
            }
            if (!string.IsNullOrEmpty(localAppData))
                extra.Add(Path.Combine(localAppData, "Programs", "claude"));
            if (!string.IsNullOrEmpty(appData))
                extra.Add(Path.Combine(appData, "npm"));
            if (!string.IsNullOrEmpty(userProfile))
                extra.Add(Path.Combine(userProfile, ".bun", "bin"));

            string existingPath = GetValue(env, "PATH") ?? "";
            env["PATH"] = MergePathEntries(extra, existingPath, ';', StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            string home = GetValue(env, "HOME") ?? GetUserHome();
            var extra = new[]
            {
                Path.Combine(home, ".local", "bin"),
                Path.Combine(home, ".claude", "local"),
                "/opt/homebrew/bin",
                "/usr/local/bin",
            };
            string existingPath = GetValue(env, "PATH") ?? "/usr/bin:/bin:/usr/sbin:/sbin";
            env["PATH"] = MergePathEntries(extra, existingPath, ':', StringComparer.Ordinal);
        }

        return env;
    }

    internal static bool ShouldKeepEnvKey(string key)
    {
        if (key.StartsWith("FREEFALL_", StringComparison.OrdinalIgnoreCase) &&
            key.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase)) return false;
        if (key.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase))
            return IsUserConfiguration(key);

        return !(key.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("CLAUDE_PID", StringComparison.OrdinalIgnoreCase) ||
                 key.StartsWith("CLAUDE_AGENT_SDK", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("CLAUDE_EFFORT", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsUserConfiguration(string key) =>
        key.StartsWith("CLAUDE_CODE_USE_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("CLAUDE_CODE_SKIP_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("CLAUDE_CODE_CLIENT_", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_CODE_OAUTH_TOKEN", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_CODE_API_KEY_HELPER_TTL_MS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", StringComparison.OrdinalIgnoreCase);

    private static string MergePathEntries(
        IEnumerable<string> extra,
        string existingPath,
        char separator,
        StringComparer comparer)
    {
        var current = existingPath.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var seen = new HashSet<string>(current, comparer);
        var merged = new List<string>();
        foreach (string item in extra)
        {
            if (!string.IsNullOrEmpty(item) && seen.Add(item))
                merged.Add(item);
        }
        merged.AddRange(current);
        return string.Join(separator, merged);
    }

    private static string? GetValue(IReadOnlyDictionary<string, string> dict, string key)
    {
        if (dict.TryGetValue(key, out string? value))
            return value;
        foreach (var kv in dict)
        {
            if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }

    /// <summary>
    /// Returns the isolated workspace directory used by the CLI so it never picks up a repo's
    /// <c>CLAUDE.md</c> or project settings: <c>%FREEFALL_DATA_DIR%\workspace</c>,
    /// <c>&lt;repo&gt;\data\workspace</c>, or <c>&lt;AppContext.BaseDirectory&gt;\data\workspace</c>.
    /// </summary>
    public static string DefaultWorkingDirectory()
    {
        string dataDir = ResolveDataDirectory();
        string workspace = Path.Combine(dataDir, "workspace");
        try
        {
            Directory.CreateDirectory(workspace);
            return workspace;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Couldn't create the workspace directory: {ex.Message}");
            return Path.GetTempPath();
        }
    }

    internal static string ResolveDataDirectory()
    {
        string? envDir = Environment.GetEnvironmentVariable("FREEFALL_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            return envDir.Trim();

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "Freefall.sln")))
                return Path.Combine(dir, "data");
            dir = Directory.GetParent(dir)?.FullName;
        }

        string legacy = Path.Combine(AppContext.BaseDirectory, "data");
        if (File.Exists(Path.Combine(legacy, "settings.json")) || File.Exists(Path.Combine(legacy, "keys.dpapi")))
            return legacy;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Freefall");
    }

    public static ClaudeLaunchConfig MakeLaunchConfig(
        string model,
        string effort,
        string customInstructions,
        string executablePath,
        string? workingDirectory = null)
    {
        string cleanModel = (model ?? "").Trim();
        string cleanEffort = (effort ?? "").Trim();
        return new ClaudeLaunchConfig
        {
            ExecutablePath = executablePath,
            Model = cleanModel.Length == 0 ? "haiku" : cleanModel,
            Effort = cleanEffort.Length == 0 ? "low" : cleanEffort,
            SystemPrompt = SystemPrompt.Build(customInstructions ?? ""),
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? DefaultWorkingDirectory()
                : workingDirectory,
        };
    }

    public static ClaudeLaunchConfig? MakeLaunchConfig(AgentSettings settings) =>
        MakeLaunchConfig(settings, DefaultWorkingDirectory);

    internal static ClaudeLaunchConfig? MakeLaunchConfig(AgentSettings settings, Func<string> workingDirectory)
    {
        string? path = Locate(settings.ClaudePath);
        if (path is null)
            return null;
        return MakeLaunchConfig(
            settings.Model,
            settings.Effort,
            settings.CustomInstructions,
            path,
            workingDirectory());
    }

    internal static string GetUserHome()
    {
        string? profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
            return profile;
        return Environment.GetEnvironmentVariable("USERPROFILE")
            ?? Environment.GetEnvironmentVariable("HOME")
            ?? AppContext.BaseDirectory;
    }

    internal static string ExpandHome(string path)
    {
        if (path == "~")
            return GetUserHome();
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(GetUserHome(), path[2..]);
        return path;
    }
}

public sealed record ClaudeProcessOutput(int Status, string Stdout, string Stderr, bool TimedOut);

/// <summary>Runs short-lived CLI helper commands (<c>--version</c>, <c>auth status</c>, <c>where.exe</c>) with hard timeouts.</summary>
public static class ClaudeProcessRunner
{
    public static ClaudeProcessOutput? Run(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        string? workingDirectory = null,
        TimeSpan? timeout = null)
    {
        return RunAsync(executable, arguments, environment, workingDirectory, timeout, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    public static async Task<ClaudeProcessOutput?> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        string? standardInput = null)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return null;

        if (!ClaudeProcessLaunch.CanAttemptLaunch(executable))
            return null;

        ProcessStartInfo psi = ClaudeProcessLaunch.BuildStartInfo(executable, arguments, environment, workingDirectory);
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        try
        {
            if (!process.Start())
                return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Trace.TraceError($"Couldn't run {executable}: {ex.Message}");
            return null;
        }

        using var job = Win32JobObject.TryCreateAndAssign(process);

        var stdoutBuffer = new LockedByteBuffer();
        var stderrBuffer = new LockedByteBuffer();
        Task stdoutTask = DrainStreamAsync(process.StandardOutput.BaseStream, stdoutBuffer);
        Task stderrTask = DrainStreamAsync(process.StandardError.BaseStream, stderrBuffer);

        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(5);
        bool timedOut = false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            try
            {
                if (standardInput is not null)
                    await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(standardInput), timeoutCts.Token).ConfigureAwait(false);
            }
            catch (IOException) { /* Argument errors may close stdin before the prompt is read. */ }
            finally
            {
                try { process.StandardInput.Close(); } catch (IOException) { }
            }
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryKillTree(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            TryKillTree(process);
            using var settleCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await process.WaitForExitAsync(settleCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore if process still hasn't settled within 1s.
            }
        }

        // A grandchild could keep pipes open; don't wait indefinitely for EOF.
        try
        {
            await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(250, CancellationToken.None))
                .ConfigureAwait(false);
        }
        catch
        {
            // Ignore drain errors on exit.
        }

        int exitCode = -1;
        try
        {
            if (process.HasExited)
                exitCode = process.ExitCode;
        }
        catch
        {
            exitCode = -1;
        }

        return new ClaudeProcessOutput(
            Status: exitCode,
            Stdout: stdoutBuffer.ToUtf8String(),
            Stderr: stderrBuffer.ToUtf8String(),
            TimedOut: timedOut);
    }

    private static async Task DrainStreamAsync(Stream stream, LockedByteBuffer buffer)
    {
        byte[] chunk = new byte[64 * 1024];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(chunk, 0, chunk.Length, CancellationToken.None).ConfigureAwait(false);
                if (n <= 0)
                    break;
                buffer.Append(chunk.AsSpan(0, n));
            }
        }
        catch
        {
            // Pipe closed or process killed.
        }
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort termination.
        }
    }

    private sealed class LockedByteBuffer
    {
        private readonly Lock _lock = new();
        private readonly MemoryStream _stream = new();

        public void Append(ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                _stream.Write(data);
            }
        }

        public string ToUtf8String()
        {
            lock (_lock)
            {
                if (_stream.Length == 0)
                    return "";
                return Encoding.UTF8.GetString(_stream.GetBuffer(), 0, (int)_stream.Length);
            }
        }
    }
}

/// <summary>Shared Windows/cross-platform process launch helpers (direct .exe, python for .py, cmd.exe /c for .cmd/.bat, and Win32 Job Objects).</summary>
internal static class ClaudeProcessLaunch
{
    public static bool CanAttemptLaunch(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return false;

        string ext = Path.GetExtension(executable);
        if (OperatingSystem.IsWindows() &&
            (ext.Equals(".py", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            return File.Exists(executable);
        }

        if (executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar))
            return File.Exists(executable);

        return true;
    }

    public static ProcessStartInfo BuildStartInfo(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        if (environment is not null)
        {
            psi.Environment.Clear();
            foreach (var kv in environment)
                psi.Environment[kv.Key] = kv.Value;

            if (OperatingSystem.IsWindows())
            {
                foreach (string sysKey in new[] { "SystemRoot", "COMSPEC", "PATHEXT", "WINDIR", "TEMP", "TMP" })
                {
                    if (!psi.Environment.ContainsKey(sysKey) &&
                        Environment.GetEnvironmentVariable(sysKey) is { Length: > 0 } val)
                    {
                        psi.Environment[sysKey] = val;
                    }
                }
            }
        }

        string ext = Path.GetExtension(executable);
        if (OperatingSystem.IsWindows() && ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = FindPythonExecutable(environment);
            psi.ArgumentList.Add(executable);
            foreach (string arg in arguments)
                psi.ArgumentList.Add(arg);

            if (!psi.Environment.ContainsKey("PYTHONUTF8"))
                psi.Environment["PYTHONUTF8"] = "1";
            if (!psi.Environment.ContainsKey("PYTHONIOENCODING"))
                psi.Environment["PYTHONIOENCODING"] = "utf-8";
        }
        else if (OperatingSystem.IsWindows() &&
                 (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                  ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            psi.FileName = ResolveComSpec(environment);
            psi.Arguments = BuildCmdExeArguments(executable, arguments);
        }
        else
        {
            psi.FileName = executable;
            foreach (string arg in arguments)
                psi.ArgumentList.Add(arg);
        }

        return psi;
    }

    private static string ResolveComSpec(IReadOnlyDictionary<string, string>? environment)
    {
        if (environment is not null)
        {
            foreach (var kv in environment)
            {
                if (kv.Key.Equals("COMSPEC", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kv.Value))
                {
                    return kv.Value;
                }
            }
        }
        string? envComSpec = Environment.GetEnvironmentVariable("COMSPEC");
        if (!string.IsNullOrWhiteSpace(envComSpec))
            return envComSpec;
        return Path.Combine(Environment.SystemDirectory, "cmd.exe");
    }

    private static string FindPythonExecutable(IReadOnlyDictionary<string, string>? environment)
    {
        string? pathValue = null;
        if (environment is not null)
        {
            foreach (var kv in environment)
            {
                if (kv.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                {
                    pathValue = kv.Value;
                    break;
                }
            }
        }
        pathValue ??= Environment.GetEnvironmentVariable("PATH") ?? "";

        string[] dirs = pathValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] names = { "python.exe", "python3.exe" };

        // Prefer a real python.exe over Microsoft Store WindowsApps aliases so Process.Id matches the Python PID.
        for (int pass = 0; pass < 2; pass++)
        {
            bool allowWindowsApps = pass == 1;
            foreach (string rawDir in dirs)
            {
                string dir = rawDir.Trim('"');
                if (string.IsNullOrEmpty(dir))
                    continue;
                if (!allowWindowsApps && dir.Contains(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (string name in names)
                {
                    string candidate = Path.Combine(dir, name);
                    if (IsNonEmptyFile(candidate))
                        return candidate;
                }
            }
        }

        foreach (string rawDir in dirs)
        {
            string dir = rawDir.Trim('"');
            if (string.IsNullOrEmpty(dir))
                continue;
            string py = Path.Combine(dir, "py.exe");
            if (IsNonEmptyFile(py))
                return py;
        }

        string winPy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "py.exe");
        if (IsNonEmptyFile(winPy))
            return winPy;

        return "python";
    }

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildCmdExeArguments(string executable, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        sb.Append("/d /s /c \"");
        AppendCmdQuoted(sb, executable);
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            AppendCmdQuoted(sb, arg);
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static void AppendCmdQuoted(StringBuilder sb, string arg)
    {
        // cmd.exe stops parsing command lines at raw CR/LF characters.
        string sanitized = arg.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in sanitized)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }
}

/// <summary>
/// Wraps a Windows Job Object configured with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so every
/// descendant process terminates automatically when the job handle is closed or the host exits.
/// </summary>
internal sealed class Win32JobObject : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    private SafeJobHandle? _handle;

    private Win32JobObject(SafeJobHandle handle)
    {
        _handle = handle;
    }

    public static Win32JobObject? TryCreateAndAssign(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            SafeJobHandle job = CreateJobObjectW(nint.Zero, null);
            if (job.IsInvalid)
            {
                job.Dispose();
                return null;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };

            uint size = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, size) ||
                !AssignProcessToJobObject(job, process.Handle))
            {
                job.Dispose();
                return null;
            }

            return new Win32JobObject(job);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _handle, null)?.Dispose();
    }

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeJobHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeJobHandle CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInfoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
