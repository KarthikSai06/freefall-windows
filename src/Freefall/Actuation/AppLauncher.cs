using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Freefall.SystemServices;
using FreefallCore;
using Microsoft.Win32;

namespace Freefall.Actuation;

public sealed class AppLauncherException : Exception
{
    public AppLauncherException(string message) : base(message) { }
}

internal sealed record InstalledAppEntry(string DisplayName, string LaunchTarget, string? Arguments, string[] Keys);

/// <summary>
/// Resolves, launches, and focuses Windows desktop apps (Start Menu .lnk, App Paths registry,
/// shell:AppsFolder UWP/Store apps via IApplicationActivationManager, running processes, aliases),
/// files, and URLs, with confirmation checks for non-web schemes and arbitrary files.
/// </summary>
public sealed partial class AppLauncher
{
    private static readonly TimeSpan IndexLifetime = TimeSpan.FromSeconds(60);

    private static readonly IReadOnlyDictionary<string, string[]> Aliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["settings"] = new[] { "ms-settings:" },
        ["system settings"] = new[] { "ms-settings:" },
        ["system preferences"] = new[] { "ms-settings:" },
        ["preferences"] = new[] { "ms-settings:" },
        ["calculator"] = new[] { "calc.exe" },
        ["calc"] = new[] { "calc.exe" },
        ["telegram"] = new[] { "telegram desktop" },
        ["telegram desktop"] = new[] { "telegram" },
        ["notepad"] = new[] { "notepad.exe" },
        ["paint"] = new[] { "mspaint.exe" },
        ["mspaint"] = new[] { "mspaint.exe" },
        ["file explorer"] = new[] { "explorer.exe" },
        ["explorer"] = new[] { "explorer.exe" },
        ["finder"] = new[] { "explorer.exe" },
        ["terminal"] = new[] { "wt.exe" },
        ["windows terminal"] = new[] { "wt.exe" },
        ["command prompt"] = new[] { "cmd.exe" },
        ["cmd"] = new[] { "cmd.exe" },
        ["powershell"] = new[] { "powershell.exe" },
        ["task manager"] = new[] { "taskmgr.exe" },
        ["activity monitor"] = new[] { "taskmgr.exe" },
        ["edge"] = new[] { "microsoft edge", "msedge" },
        ["msedge"] = new[] { "microsoft edge", "edge" },
        ["chrome"] = new[] { "google chrome" },
        ["vscode"] = new[] { "visual studio code", "code" },
        ["vs code"] = new[] { "visual studio code", "code" },
        ["word"] = new[] { "microsoft word", "winword" },
        ["excel"] = new[] { "microsoft excel" },
        ["powerpoint"] = new[] { "microsoft powerpoint", "powerpnt" },
        ["power point"] = new[] { "powerpoint", "microsoft powerpoint", "powerpnt" },
        ["ppt"] = new[] { "powerpoint", "microsoft powerpoint", "powerpnt" },
        ["outlook"] = new[] { "microsoft outlook", "olk" },
        ["teams"] = new[] { "microsoft teams", "ms teams" },
        ["itunes"] = new[] { "media player" },
        ["snipping tool"] = new[] { "ms-screenclip:" }
    };

    private static readonly HashSet<string> TrustedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "mailto", "ms-settings", "ms-screenclip"
    };

    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "brave", "arc", "firefox", "opera", "vivaldi", "zen", "chromium"
    };

    private static readonly HashSet<string> SafeSystemExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "calc.exe", "notepad.exe", "mspaint.exe", "explorer.exe", "wt.exe", "taskmgr.exe"
    };

    private readonly object _indexLock = new();
    private List<InstalledAppEntry>? _cachedApps;
    private DateTimeOffset _cacheExpiresAt;
    private Task<List<InstalledAppEntry>>? _inFlightScan;

    public void Prewarm() => _ = GetInstalledAppsAsync();

    public static Uri? WebUrlFor(string rawTarget)
    {
        string trimmed = TrimTarget(rawTarget);
        if (trimmed.Length == 0) return null;
        var explicitUri = ExplicitUrl(trimmed);
        if (explicitUri is not null && explicitUri.Scheme is "http" or "https")
            return explicitUri;
        return BareDomainUrl(trimmed);
    }

    public static string? FrontmostBrowserWithWindow()
    {
        nint fg = Win32Native.GetForegroundWindow();
        if (fg == nint.Zero || !Win32Native.IsWindowVisible(fg)) return null;
        Win32Native.GetWindowThreadProcessId(fg, out int pid);
        if (pid <= 0 || pid == Environment.ProcessId) return null;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (BrowserProcessNames.Contains(proc.ProcessName))
                return proc.ProcessName;
        }
        catch { }
        return null;
    }

    internal static IReadOnlyList<string> CandidateQueriesFor(string rawOrNormalized)
    {
        string primary = Normalize(rawOrNormalized);
        var list = new List<string>();
        if (primary.Length > 0) list.Add(primary);
        if (Aliases.TryGetValue(primary, out var mapped))
        {
            foreach (string item in mapped)
            {
                string norm = Normalize(item);
                if (norm.Length > 0 && !list.Contains(norm, StringComparer.Ordinal))
                    list.Add(norm);
            }
        }
        return list;
    }

    public async Task<string> OpenAsync(string rawTarget, Func<string, Task<bool>> approveAsync, CancellationToken ct)
    {
        string query = TrimTarget(rawTarget);
        if (query.Length == 0)
            throw new AppLauncherException("open needs an app name or a URL");

        // 1. Explicit URL or local file/folder path
        if (ExplicitUrl(query) is { } url)
        {
            if (ApprovalPrompt(url) is { } prompt)
            {
                bool ok = await approveAsync(prompt);
                if (!ok) throw new OperationCanceledException("declined");
            }
            return await OpenUriAsync(url, query, ct);
        }

        string normalized = Normalize(query);
        Aliases.TryGetValue(normalized, out string[]? aliasTargets);

        // If primary alias resolves to a URI scheme (e.g. ms-settings:)
        if (aliasTargets is { Length: > 0 } && ExplicitUrl(aliasTargets[0]) is { } aliasUrl)
        {
            return await OpenUriAsync(aliasUrl, query, ct);
        }

        var candidateQueries = CandidateQueriesFor(normalized);

        // 2. Running app match across literal query + aliases (e.g. powerpoint -> powerpnt)
        foreach (string cand in candidateQueries)
        {
            if (FindRunningApp(cand, exactOnly: true) is { } runningExact)
                return await ActivateRunningProcessAsync(runningExact, ct);
        }

        // 3. Installed app exact match across literal query + aliases (keeps exact e.g. "PowerPoint" intact)
        var installed = await GetInstalledAppsAsync();
        foreach (string cand in candidateQueries)
        {
            if (installed.FirstOrDefault(a => a.Keys.Contains(cand)) is { } installedExact)
                return await LaunchEntryAsync(installedExact, ct);
        }

        // 4. Bare domain / IPv4
        if (BareDomainUrl(query) is { } bareUrl)
        {
            return await OpenUriAsync(bareUrl, query, ct);
        }

        // 5. Fuzzy app match (running or installed)
        foreach (string cand in candidateQueries)
        {
            if (cand.Length >= 2 && FindBestFuzzyMatch(cand, installed) is { } fuzzy)
            {
                return fuzzy.RunningPid is { } pid
                    ? await ActivateRunningProcessAsync((pid, fuzzy.DisplayName), ct)
                    : await LaunchEntryAsync(fuzzy.Entry!, ct);
            }
        }

        // 6. Direct system executable if on PATH / safe system exe
        foreach (string candidateTarget in new[] { query }.Concat(aliasTargets ?? Array.Empty<string>()))
        {
            if (SafeSystemExes.Contains(candidateTarget) || SafeSystemExes.Contains(candidateTarget + ".exe"))
            {
                string exe = candidateTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? candidateTarget
                    : candidateTarget + ".exe";
                return await LaunchExecutableAsync(exe, null, Path.GetFileNameWithoutExtension(exe), ct);
            }
        }

        var suggestions = BuildSuggestions(normalized, installed);
        if (suggestions.Count > 0)
        {
            string quoted = string.Join(", ", suggestions.Select(s => $"\"{s}\""));
            throw new AppLauncherException($"no app matches \"{query}\"; did you mean {quoted}?");
        }
        throw new AppLauncherException($"no app or website matches \"{query}\"");
    }

    private Task<List<InstalledAppEntry>> GetInstalledAppsAsync()
    {
        lock (_indexLock)
        {
            if (_cachedApps is not null && DateTimeOffset.UtcNow < _cacheExpiresAt)
                return Task.FromResult(_cachedApps);
            if (_inFlightScan is not null && !_inFlightScan.IsCompleted)
                return _inFlightScan;

            _inFlightScan = Task.Run(() =>
            {
                var scanned = ScanInstalledApps();
                lock (_indexLock)
                {
                    _cachedApps = scanned;
                    _cacheExpiresAt = DateTimeOffset.UtcNow + IndexLifetime;
                }
                return scanned;
            });
            return _inFlightScan;
        }
    }

    private static List<InstalledAppEntry> ScanInstalledApps()
    {
        var entries = new List<InstalledAppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Start Menu .lnk shortcuts
        string[] roots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs)
        };
        foreach (string root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("readme", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string key = Normalize(name);
                    if (key.Length == 0 || !seen.Add("lnk:" + key)) continue;
                    entries.Add(new InstalledAppEntry(name, lnk, null, new[] { key }));
                }
            }
            catch { }
        }

        // 2. App Paths registry
        foreach (var rootKey in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var appPaths = rootKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (appPaths is null) continue;
                foreach (string subName in appPaths.GetSubKeyNames())
                {
                    using var sub = appPaths.OpenSubKey(subName);
                    string? exe = sub?.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(exe)) continue;
                    exe = exe.Trim('"');
                    string display = Path.GetFileNameWithoutExtension(subName);
                    string key = Normalize(display);
                    if (key.Length == 0 || !seen.Add("apppath:" + key)) continue;
                    entries.Add(new InstalledAppEntry(display, exe, null, new[] { key }));
                }
            }
            catch { }
        }

        // 3. UWP / Store apps via shell:AppsFolder
        try
        {
            ScanShellAppsFolder(entries, seen);
        }
        catch { }

        return entries;
    }

    private static void ScanShellAppsFolder(List<InstalledAppEntry> entries, HashSet<string> seen)
    {
        Guid shellItemIid = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        if (ShellCom.SHCreateItemFromParsingName("shell:AppsFolder", nint.Zero, ref shellItemIid, out var folderObj) != 0 ||
            folderObj is not ShellCom.IShellItem folder)
            return;

        Guid bhidEnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
        Guid enumIid = new("70629033-e363-4a28-a567-0db78006e6d7");
        if (folder.BindToHandler(nint.Zero, ref bhidEnumItems, ref enumIid, out object? enumObj) != 0 ||
            enumObj is not ShellCom.IEnumShellItems enumerator)
            return;

        while (enumerator.Next(1, out var item, out uint fetched) == 0 && fetched == 1 && item is not null)
        {
            try
            {
                item.GetDisplayName(ShellCom.SIGDN.NORMALDISPLAY, out string? name);
                item.GetDisplayName(ShellCom.SIGDN.PARENTRELATIVEPARSING, out string? aumid);
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(aumid)) continue;
                // Only add AUMIDs / Store packages (Win32 .lnk are already captured above, though deduplicated cleanly)
                string key = Normalize(name);
                if (key.Length == 0 || !seen.Add("appx:" + key)) continue;
                entries.Add(new InstalledAppEntry(name, "shell:AppsFolder\\" + aumid, aumid, new[] { key }));
            }
            catch { }
        }
    }

    private async Task<string> LaunchEntryAsync(InstalledAppEntry entry, CancellationToken ct)
    {
        // UWP / AppX activation
        if (entry.LaunchTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase) && entry.Arguments is not null)
        {
            try
            {
                var mgr = (ShellCom.IApplicationActivationManager)new ShellCom.ApplicationActivationManagerClass();
                int hr = mgr.ActivateApplication(entry.Arguments, null, 0, out uint pid);
                Marshal.ThrowExceptionForHR(hr);
                bool front = await WaitUntilForegroundAsync((int)pid, ct);
                if (!front && !MatchesForeground(entry.DisplayName))
                    throw new AppLauncherException($"Could not focus {entry.DisplayName}. Select its window and try again.");
                return $"opened {entry.DisplayName}";
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or AppLauncherException))
            {
                return await LaunchExecutableAsync("explorer.exe", $"shell:AppsFolder\\{entry.Arguments}", entry.DisplayName, ct);
            }
        }

        return await LaunchExecutableAsync(entry.LaunchTarget, entry.Arguments, entry.DisplayName, ct);
    }

    private static async Task<string> LaunchExecutableAsync(string target, string? args, string displayName, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(target)
            {
                UseShellExecute = true,
                Arguments = args ?? ""
            };
            using var proc = Process.Start(psi);
            int pid = proc?.Id ?? 0;
            bool front = pid > 0
                ? await WaitUntilForegroundAsync(pid, ct)
                : await WaitUntilProcessNameForegroundAsync(Normalize(displayName), ct);
            if (!front && !MatchesForeground(displayName))
                throw new AppLauncherException($"Could not focus {displayName}. Select its window and try again.");
            return $"opened {displayName}";
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AppLauncherException))
        {
            throw new AppLauncherException($"couldn't open {displayName}: {ex.Message}");
        }
    }

    private static async Task<string> ActivateRunningProcessAsync((int Pid, string Name) running, CancellationToken ct)
    {
        try
        {
            using var proc = Process.GetProcessById(running.Pid);
            nint hwnd = proc.MainWindowHandle;
            if (hwnd != nint.Zero)
            {
                if (Win32Native.IsIconic(hwnd))
                    Win32Native.ShowWindow(hwnd, 9 /* SW_RESTORE */);
                Win32Native.SetForegroundWindow(hwnd);
                bool front = await WaitUntilForegroundAsync(running.Pid, ct);
                if (front) return $"switched to {running.Name}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        throw new AppLauncherException($"Could not focus {running.Name}. Select its window and try again.");
    }

    private static async Task<string> OpenUriAsync(Uri uri, string displayTarget, CancellationToken ct)
    {
        try
        {
            string target = uri.IsFile ? uri.LocalPath : uri.AbsoluteUri;
            using var proc = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            if (proc is not null)
                await WaitUntilForegroundAsync(proc.Id, ct);
            else
                await Task.Delay(250, ct);
            return $"opened {displayTarget.TruncatedForDisplay(80)}";
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AppLauncherException))
        {
            throw new AppLauncherException($"couldn't open {displayTarget}: {ex.Message}");
        }
    }

    private static async Task<bool> WaitUntilForegroundAsync(int pid, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < 3.0)
        {
            nint fg = Win32Native.GetForegroundWindow();
            if (fg != nint.Zero)
            {
                Win32Native.GetWindowThreadProcessId(fg, out int fgPid);
                if (fgPid == pid) return true;
            }
            await Task.Delay(25, ct);
        }
        return false;
    }

    private static bool MatchesForeground(string displayName)
    {
        nint fg = Win32Native.GetForegroundWindow();
        Win32Native.GetWindowThreadProcessId(fg, out int pid);
        if (pid <= 0 || pid == Environment.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return CandidateQueriesFor(displayName).Contains(Normalize(process.ProcessName));
        }
        catch { return false; }
    }

    private static async Task<bool> WaitUntilProcessNameForegroundAsync(string normalizedName, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < 3.0)
        {
            if (MatchesForeground(normalizedName)) return true;
            await Task.Delay(25, ct);
        }
        return false;
    }

    private static (int Pid, string Name)? FindRunningApp(string normalizedQuery, bool exactOnly)
    {
        int ownPid = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == ownPid || p.MainWindowHandle == nint.Zero) continue;
                string pn = Normalize(p.ProcessName);
                if (exactOnly ? pn == normalizedQuery : pn.Contains(normalizedQuery, StringComparison.Ordinal))
                    return (p.Id, p.ProcessName);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return null;
    }

    private sealed record FuzzyCandidate(int Group, int NotRunning, int Length, int NotPrefix, string DisplayName, int? RunningPid, InstalledAppEntry? Entry);

    private static FuzzyCandidate? FindBestFuzzyMatch(string key, List<InstalledAppEntry> installed)
    {
        var candidates = new List<FuzzyCandidate>();
        int ownPid = Environment.ProcessId;

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == ownPid || p.MainWindowHandle == nint.Zero) continue;
                string norm = Normalize(p.ProcessName);
                if (ScoreMatch(norm, key) is { } score)
                    candidates.Add(new FuzzyCandidate(score.Group, 0, norm.Length, score.NotPrefix, p.ProcessName, p.Id, null));
            }
            catch { }
            finally { p.Dispose(); }
        }

        foreach (var app in installed)
        {
            foreach (string k in app.Keys)
            {
                if (ScoreMatch(k, key) is { } score)
                    candidates.Add(new FuzzyCandidate(score.Group, 1, k.Length, score.NotPrefix, app.DisplayName, null, app));
            }
        }

        return candidates
            .OrderBy(c => c.Group)
            .ThenBy(c => c.NotRunning)
            .ThenBy(c => c.Length)
            .ThenBy(c => c.NotPrefix)
            .FirstOrDefault();
    }

    private static (int Group, int NotPrefix)? ScoreMatch(string name, string key)
    {
        if (name.StartsWith(key, StringComparison.Ordinal)) return (0, 0);
        if ((" " + name).Contains(" " + key, StringComparison.Ordinal)) return (0, 1);
        if (key.Length >= 3 && name.Contains(key, StringComparison.Ordinal)) return (1, 1);
        return null;
    }

    private static List<string> BuildSuggestions(string query, List<InstalledAppEntry> installed)
    {
        if (query.Length == 0) return new List<string>();
        int threshold = Math.Max(1, Math.Min(3, (query.Length + 1) / 3));
        var scored = new List<(int Dist, string Name)>();
        foreach (var app in installed)
        {
            int best = int.MaxValue;
            foreach (var k in app.Keys)
            {
                best = Math.Min(best, EditDistance(query, k));
                foreach (var word in k.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    best = Math.Min(best, EditDistance(query, word));
            }
            if (best <= threshold)
                scored.Add((best, app.DisplayName));
        }
        return scored.OrderBy(s => s.Dist).ThenBy(s => s.Name.Length)
            .Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
    }

    private static string? ApprovalPrompt(Uri uri)
    {
        if (uri.IsFile)
        {
            string local = uri.LocalPath;
            if (!File.Exists(local) && !Directory.Exists(local)) return null;
            if (Directory.Exists(local)) return null; // Plain folders open cleanly in Explorer
            // Shortcuts inside Start Menu or safe standard program files? Prompt for executables/scripts/docs
            string folder = Path.GetDirectoryName(local) ?? "";
            string startCommon = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            string startUser = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if ((!string.IsNullOrEmpty(startCommon) && folder.StartsWith(startCommon, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(startUser) && folder.StartsWith(startUser, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
            return $"Open {local.TruncatedForDisplay(200)}?";
        }

        if (TrustedSchemes.Contains(uri.Scheme))
            return null;

        return $"Open {uri.AbsoluteUri.TruncatedForDisplay(200)}?";
    }

    private static Uri? ExplicitUrl(string query)
    {
        if (Path.IsPathRooted(query) && (File.Exists(query) || Directory.Exists(query)))
            return new Uri(Path.GetFullPath(query));

        if (query.IndexOfAny(new[] { ' ', '\t' }) >= 0)
            return null;

        if (HostPortRegex().IsMatch(query))
        {
            string host = query.Split(':')[0];
            bool isLocal = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.All(c => char.IsAsciiDigit(c) || c == '.');
            if (Uri.TryCreate((isLocal ? "http://" : "https://") + query, UriKind.Absolute, out var hpUri))
                return hpUri;
        }

        // Ignore single-letter Windows drive paths handled above; match scheme:rest
        if (SchemeRegex().IsMatch(query) && Uri.TryCreate(query, UriKind.Absolute, out var schemeUri))
            return schemeUri;

        return null;
    }

    private static Uri? BareDomainUrl(string query)
    {
        if (query.IndexOfAny(new[] { ' ', '\t' }) >= 0 || !query.Contains('.')) return null;
        if (query.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || query.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return null;

        string hostPart = query.Split('/', '?', '#')[0];
        if (hostPart.Length == 0) return null;

        string[] labels = hostPart.Split('.');
        if (labels.Length < 2) return null;

        bool isIp = labels.Length == 4 && labels.All(l => byte.TryParse(l, out _));
        if (!isIp)
        {
            string tld = labels[^1];
            if (tld.Length is < 2 or > 24 || !tld.All(char.IsAsciiLetter)) return null;
            if (!labels.All(l => l.Length > 0 && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))) return null;
        }

        string scheme = isIp ? "http://" : "https://";
        return Uri.TryCreate(scheme + query, UriKind.Absolute, out var uri) ? uri : null;
    }

    private static string TrimTarget(string raw) =>
        raw.Trim().Trim('"', '\'', '“', '”', '‘', '’');

    private static string Normalize(string text)
    {
        string t = text.Trim().ToLowerInvariant();
        if (t.EndsWith(".app", StringComparison.Ordinal)) t = t[..^4];
        if (t.EndsWith(".exe", StringComparison.Ordinal)) t = t[..^4];
        t = t.Replace('-', ' ').Replace('_', ' ').Replace('.', ' ');
        return string.Join(' ', t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static int EditDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+:[0-9]{1,5}(?:[/?#].*)?$")]
    private static partial Regex HostPortRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]{1,}:")]
    private static partial Regex SchemeRegex();
}

internal static class ShellCom
{
    public enum SIGDN : uint
    {
        NORMALDISPLAY = 0x00000000,
        PARENTRELATIVEPARSING = 0x80018001
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(SIGDN sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string? ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("70629033-e363-4a28-a567-0db78006e6d7")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEnumShellItems
    {
        [PreserveSig] int Next(uint celt, out IShellItem? rgelt, out uint pceltFetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumShellItems ppenum);
    }

    [ComImport]
    [Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    public class ApplicationActivationManagerClass { }

    [ComImport]
    [Guid("2e941141-7f97-4756-899f-9dd0d2767799")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }
}
