using System;
using System.Text.Json;
using Microsoft.Win32;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore;

/// <summary>
/// Launch configuration for a per-turn <c>codex exec --json</c>
/// Codex CLI session.
/// </summary>
public sealed record CodexLaunchConfig
{
    public required string ExecutablePath { get; init; }
    public string Model { get; init; } = "";
    public string Effort { get; init; } = "low";
    public string SystemPrompt { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
}

/// <summary>
/// Locates the Codex CLI (<c>codex.exe</c> / <c>codex</c>), verifies availability,
/// and builds <see cref="CodexLaunchConfig"/> instances.
/// </summary>
public static class CodexCLI
{
    private static readonly TimeSpan LookupMissCacheInterval = TimeSpan.FromSeconds(60);
    private static readonly Lock CacheLock = new();
    private static readonly Lock LookupLock = new();

    private static string? _cachedPath;
    private static DateTimeOffset? _lastLookupMiss;

    /// <summary>
    /// Parses a Codex model selector (`"codex"`, `"codex/default"`, or `"codex/&lt;model&gt;"`).
    /// Returns null if <paramref name="modelId"/> does not select Codex CLI.
    /// </summary>
    public static (bool IsCodex, string Submodel)? ParseModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return null;

        string trimmed = modelId.Trim();
        if (trimmed.Equals("codex", StringComparison.OrdinalIgnoreCase))
            return (true, "");

        if (trimmed.StartsWith("codex/", StringComparison.OrdinalIgnoreCase))
        {
            string sub = trimmed["codex/".Length..].Trim();
            if (sub.Equals("default", StringComparison.OrdinalIgnoreCase))
                sub = "";
            return (true, sub);
        }

        return null;
    }

    public static bool IsCodexModel(string? modelId) => ParseModelId(modelId) is not null;

    /// <summary>
    /// Returns the <c>codex</c> executable path from <paramref name="override"/>, <c>FREEFALL_CODEX_PATH</c>,
    /// well-known install directories, or PATH (<c>where.exe</c> off-UI-thread).
    /// </summary>
    public static string? Locate(string @override = "")
    {
        string trimmed = (@override ?? "").Trim();
        if (trimmed.Length > 0)
        {
            string expanded = ClaudeCLI.ExpandHome(trimmed);
            return ClaudeCLI.IsExecutableFile(expanded) ? expanded : null;
        }

        string? envOverride = Environment.GetEnvironmentVariable("FREEFALL_CODEX_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            string expandedEnv = ClaudeCLI.ExpandHome(envOverride.Trim());
            if (ClaudeCLI.IsExecutableFile(expandedEnv))
                return expandedEnv;
        }

        return AutoDetect(allowLookup: SynchronizationContext.Current is null);
    }

    public static Task<string?> ResolveAsync(string @override = "", CancellationToken ct = default) =>
        Task.Run(() => Locate(@override), ct);

    internal static void ClearDetectionCache()
    {
        lock (CacheLock)
        {
            _cachedPath = null;
            _lastLookupMiss = null;
        }
    }

    private static string? AutoDetect(bool allowLookup)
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

            string? lookedUp = ClaudeCLI.PathLookup("codex");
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

    private static string? CachedOrWellKnown()
    {
        string? cached;
        lock (CacheLock)
        {
            cached = _cachedPath;
        }
        if (cached is not null)
        {
            if (ClaudeCLI.IsExecutableFile(cached))
                return cached;
            lock (CacheLock)
            {
                if (_cachedPath == cached)
                    _cachedPath = null;
            }
        }

        foreach (string candidate in CandidatePaths())
        {
            if (ClaudeCLI.IsExecutableFile(candidate))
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

    public static IReadOnlyList<string> CandidatePaths()
    {
        if (!OperatingSystem.IsWindows())
        {
            string home = ClaudeCLI.GetUserHome();
            return new[]
            {
                Path.Combine(home, ".local", "bin", "codex"),
                "/usr/local/bin/codex",
                "/opt/homebrew/bin/codex"
            };
        }

        var paths = new List<string>();
        // Explorer may not inherit the desktop app's bundled CLI in PATH.
        try
        {
            using var packages = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (packages is not null)
            {
                foreach (string name in packages.GetSubKeyNames()
                             .Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
                                         n.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase))
                             .OrderDescending())
                    paths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        "WindowsApps", name, "app", "resources", "codex.exe"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        paths.Add(Path.Combine(ClaudeCLI.GetUserHome(), ".local", "bin", "codex.exe"));
        paths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Codex", "codex.exe"));
        paths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "codex.cmd"));
        return paths;
    }

    internal static Dictionary<string, string> LoginEnvironment(IReadOnlyDictionary<string, string>? source = null)
    {
        var env = ClaudeCLI.SanitizedEnvironment(source);
        foreach (string name in new[] { "CODEX_API_KEY", "OPENAI_API_KEY", "OPENAI_BASE_URL", "GROQ_API_KEY", "OPENROUTER_API_KEY" })
            env.Remove(name);
        return env;
    }

    /// <summary>
    /// Checks whether <c>codex</c> is installed and responsive via <c>codex --version</c>. Never throws.
    /// </summary>
    public static async Task<ClaudeStatus> StatusAsync(string @override = "", CancellationToken ct = default)
    {
        (string? located, string cwd) = await Task.Run(() => (Locate(@override), DefaultWorkingDirectory()), ct)
            .ConfigureAwait(false);

        if (located is null)
        {
            return new ClaudeStatus
            {
                Detail = "Codex CLI (codex) wasn't found. Install Codex CLI or choose an API provider."
            };
        }

        var env = LoginEnvironment();
        ClaudeProcessOutput? ver = await ClaudeProcessRunner.RunAsync(
            located, new[] { "--version" }, env, cwd, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);

        if (ver is null || ver.TimedOut || ver.Status != 0)
        {
            return new ClaudeStatus
            {
                CliPath = located,
                LoggedIn = false,
                Detail = ver is { TimedOut: true }
                    ? "Codex CLI timed out checking --version."
                    : "Codex CLI failed --version check."
            };
        }

        var login = await ClaudeProcessRunner.RunAsync(located, new[] { "login", "status" },
            env, cwd, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        bool signedIn = login is { TimedOut: false, Status: 0 } &&
            (login.Stdout + login.Stderr).Contains("using ChatGPT", StringComparison.OrdinalIgnoreCase);
        return new ClaudeStatus
        {
            CliPath = located,
            Version = ver.Stdout.Trim(),
            LoggedIn = signedIn,
            AuthMethod = signedIn ? "ChatGPT" : null,
            Detail = signedIn ? "Signed in with ChatGPT" :
                "Run codex login and choose Sign in with ChatGPT, then re-check."
        };
    }

    public static async Task<string> TestConnectionAsync(
        string path, string modelId, string effort, CancellationToken ct = default)
    {
        if (!IsCodexModel(modelId))
            throw new ArgumentException("Select a Codex model.", nameof(modelId));
        string exe = await ResolveAsync(path, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Install Codex CLI or check its path in Settings.");
        var config = MakeLaunchConfig(modelId, effort, "", exe);
        // Exercise the real session and response decoder without observing a screen or executing actions.
        using var session = new CodexSession(() => config);
        var completion = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.EventHandler = ev =>
        {
            if (ev is ClaudeEvent.Result result) completion.TrySetResult(result.TurnResult);
        };
        session.Send("<user>Connection check. Do not use any tools. Reply with just the two commands " +
            "say \"FREEFALL_OK\" and done, on separate lines.</user>", null);
        TurnResult response;
        try { response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(75), ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            throw new TimeoutException("Codex timed out. Check your connection and run codex login if needed.");
        }
        if (response.IsError)
            throw new InvalidOperationException(response.Text ?? "Codex failed to respond. Check codex login.");
        if (response.Text?.Contains("FREEFALL_OK", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Codex replied without the expected confirmation. Try the default model.");
        return "Connected to Codex CLI. No API key needed.";
    }

    public static async Task<string> AvailableModelsAsync(string path, CancellationToken ct = default)
    {
        var exe = await ResolveAsync(path, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Install Codex CLI or check its path in Settings.");
        var output = await ClaudeProcessRunner.RunAsync(exe, new[] { "debug", "models" }, LoginEnvironment(),
            DefaultWorkingDirectory(), TimeSpan.FromSeconds(35), ct).ConfigureAwait(false);
        if (output is null || output.TimedOut || output.Status != 0 || string.IsNullOrWhiteSpace(output.Stdout))
            throw new InvalidOperationException("Could not load Codex models. Check your sign-in with codex in a terminal.");
        using var catalog = JsonDocument.Parse(output.Stdout);
        var visible = catalog.RootElement.GetProperty("models").EnumerateArray()
            .Where(model => model.TryGetProperty("visibility", out var v) && v.GetString() == "list")
            .Select(model => model.GetProperty("slug").GetString());
        return string.Join(Environment.NewLine, visible);
    }

    public static string DefaultWorkingDirectory()
    {
        string workspace = Path.Combine(ClaudeCLI.ResolveDataDirectory(), "codex-workspace");
        try
        {
            Directory.CreateDirectory(workspace);
            return workspace;
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "Freefall", "codex-workspace");
        }
    }

    public static CodexLaunchConfig MakeLaunchConfig(
        string modelId,
        string effort,
        string customInstructions,
        string executablePath,
        string? workingDirectory = null)
    {
        string submodel = ParseModelId(modelId)?.Submodel ?? "";
        string cleanEffort = (effort ?? "").Trim().ToLowerInvariant();
        if (cleanEffort is not ("low" or "medium" or "high"))
            cleanEffort = "low";

        return new CodexLaunchConfig
        {
            ExecutablePath = executablePath,
            Model = submodel,
            Effort = cleanEffort,
            SystemPrompt = SystemPrompt.Build(customInstructions ?? ""),
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? DefaultWorkingDirectory()
                : workingDirectory,
        };
    }
}
