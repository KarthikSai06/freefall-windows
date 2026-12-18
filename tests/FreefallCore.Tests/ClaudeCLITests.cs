using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

public sealed class ClaudeCLITests : IDisposable
{
    private readonly string _tempDir;

    public ClaudeCLITests()
    {
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-tmp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        ClaudeCLI.ClearDetectionCache();
    }

    public void Dispose()
    {
        ClaudeCLI.ClearDetectionCache();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private string MakeFile(string relative, bool executable, string? content = null)
    {
        string path = Path.Combine(_tempDir, relative);
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        string body = content ?? (OperatingSystem.IsWindows()
            ? "@echo off\r\necho hi\r\n"
            : "#!/bin/sh\necho hi\n");
        File.WriteAllText(path, body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                executable
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                      UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                      UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        return path;
    }

    private static string ExecutableName(string baseName) =>
        OperatingSystem.IsWindows() ? baseName + ".cmd" : baseName;

    // MARK: Locating

    [Fact]
    public void TestOverrideWinsWhenExecutable()
    {
        string path = MakeFile(Path.Combine("bin", ExecutableName("claude")), executable: true);
        AssertEx.Equal(path, ClaudeCLI.Locate(path));
        AssertEx.Equal(path, ClaudeCLI.Locate($"  {path}\n"));
    }

    [Fact]
    public async Task TestResolveOffTheMainThread()
    {
        string path = MakeFile(Path.Combine("bin", ExecutableName("claude")), executable: true);
        Task<string?> resolveTask = ClaudeCLI.ResolveAsync(path);
        await TestAsync.WaitUntil(() => resolveTask.IsCompleted, "ClaudeCLI.ResolveAsync");
        string? resolved = await resolveTask;
        AssertEx.Equal(path, resolved);

        string? onMain = ClaudeCLI.Locate(path);
        AssertEx.Equal(path, onMain);
    }

    [Fact]
    public void TestUnusableOverrideFallsBackToAutoDetection()
    {
        string notExecutable = OperatingSystem.IsWindows()
            ? MakeFile(Path.Combine("bin", "claude"), executable: false, content: "not-an-exe\n")
            : MakeFile(Path.Combine("bin", "claude"), executable: false);
        string emptyExe = MakeFile(Path.Combine("bin", "empty.exe"), executable: true, content: "");

        string? auto = ClaudeCLI.Locate("");
        AssertEx.Equal(auto, ClaudeCLI.Locate(notExecutable));
        if (OperatingSystem.IsWindows())
            AssertEx.Equal(auto, ClaudeCLI.Locate(emptyExe), "a zero-byte .exe is not executable");
        AssertEx.Equal(auto, ClaudeCLI.Locate(_tempDir), "a directory is not an executable");
        AssertEx.Equal(auto, ClaudeCLI.Locate("~/definitely/not/here/claude"));
    }

    [Fact]
    public void TestCandidateOrderAndNVMNewestFirst()
    {
        string home = _tempDir;
        if (OperatingSystem.IsWindows())
        {
            foreach (string version in new[] { "v9.11.2", "v20.11.1", "v18.19.0", "v20.2.0" })
            {
                MakeFile(Path.Combine("nvm", version, "claude.exe"), executable: true);
            }

            string localAppData = Path.Combine(home, "AppData", "Local");
            string appData = Path.Combine(home, "AppData", "Roaming");
            string nvmHome = Path.Combine(home, "nvm");
            string nvmSymlink = Path.Combine(home, "nodejs");

            var candidates = ClaudeCLI.CandidatePaths(home, localAppData, appData, nvmHome, nvmSymlink);
            AssertEx.SequenceEqual(new[]
            {
                Path.Combine(home, ".local", "bin", "claude.exe"),
                Path.Combine(home, ".claude", "local", "claude.exe"),
                Path.Combine(localAppData, "Programs", "claude", "claude.exe"),
                Path.Combine(appData, "npm", "claude.cmd"),
                Path.Combine(home, ".bun", "bin", "claude.exe"),
            }, candidates.Take(5));

            AssertEx.SequenceEqual(new[]
            {
                Path.Combine(nvmHome, "v20.11.1", "claude.exe"),
                Path.Combine(nvmHome, "v20.11.1", "claude.cmd"),
                Path.Combine(nvmHome, "v20.2.0", "claude.exe"),
                Path.Combine(nvmHome, "v20.2.0", "claude.cmd"),
                Path.Combine(nvmHome, "v18.19.0", "claude.exe"),
                Path.Combine(nvmHome, "v18.19.0", "claude.cmd"),
                Path.Combine(nvmHome, "v9.11.2", "claude.exe"),
                Path.Combine(nvmHome, "v9.11.2", "claude.cmd"),
                Path.Combine(nvmSymlink, "claude.exe"),
                Path.Combine(nvmSymlink, "claude.cmd"),
            }, candidates.Skip(5));
        }
        else
        {
            foreach (string version in new[] { "v9.11.2", "v20.11.1", "v18.19.0", "v20.2.0" })
            {
                MakeFile($".nvm/versions/node/{version}/bin/claude", executable: true);
            }
            var candidates = ClaudeCLI.CandidatePaths(home, null, null, null, null);
            AssertEx.SequenceEqual(new[]
            {
                $"{home}/.local/bin/claude",
                $"{home}/.claude/local/claude",
                "/opt/homebrew/bin/claude",
                "/usr/local/bin/claude",
                $"{home}/.npm-global/bin/claude",
                $"{home}/.bun/bin/claude",
            }, candidates.Take(6));
            AssertEx.SequenceEqual(new[]
            {
                $"{home}/.nvm/versions/node/v20.11.1/bin/claude",
                $"{home}/.nvm/versions/node/v20.2.0/bin/claude",
                $"{home}/.nvm/versions/node/v18.19.0/bin/claude",
                $"{home}/.nvm/versions/node/v9.11.2/bin/claude",
            }, candidates.Skip(6));
        }

        AssertEx.SequenceEqual(new[] { 20, 11, 1 }, ClaudeCLI.VersionComponents("v20.11.1"));
        AssertEx.SequenceEqual(new[] { 21, 0, 0 }, ClaudeCLI.VersionComponents("21.0.0-nightly"));
    }

    [Fact]
    public void TestMakeLaunchConfig()
    {
        string path = MakeFile(Path.Combine("bin", ExecutableName("claude")), executable: true);
        string ws = Path.Combine(_tempDir, "ws");

        var settings = new AgentSettings
        {
            Model = "sonnet",
            Effort = "medium",
            CustomInstructions = "Be brief",
            ClaudePath = path,
        };
        var config = AssertEx.NotNull(ClaudeCLI.MakeLaunchConfig(settings, () => ws));
        AssertEx.Equal(path, config.ExecutablePath);
        AssertEx.Equal("sonnet", config.Model);
        AssertEx.Equal("medium", config.Effort);
        AssertEx.Equal(ws, config.WorkingDirectory);
        AssertEx.Equal(SystemPrompt.Build("Be brief"), config.SystemPrompt);

        var blank = new AgentSettings { Model = " ", Effort = "", ClaudePath = path };
        var fallback = AssertEx.NotNull(ClaudeCLI.MakeLaunchConfig(blank, () => ws));
        AssertEx.Equal("haiku", fallback.Model);
        AssertEx.Equal("low", fallback.Effort);
    }

    // MARK: Status interpretation

    private static ClaudeProcessOutput Output(
        string stdout,
        int status = 0,
        string stderr = "",
        bool timedOut = false) => new(status, stdout, stderr, timedOut);

    [Fact]
    public void TestParseVersion()
    {
        AssertEx.Equal("2.1.337", ClaudeCLI.ParseVersion("2.1.337 (Claude Code)\n"));
        AssertEx.Equal("claude version v2", ClaudeCLI.ParseVersion("\nclaude version v2\n"));
        AssertEx.Null(ClaudeCLI.ParseVersion("  \n"));
    }

    [Fact]
    public void TestNotLoggedInJSON()
    {
        var auth = Output("""{"loggedIn": false, "authMethod": "none", "apiProvider": "firstParty"}""", status: 1);
        var status = ClaudeCLI.InterpretStatus("/c", Output("2.1.337 (Claude Code)"), auth, hasApiKey: false);
        AssertEx.Equal("/c", status.CliPath);
        AssertEx.Equal("2.1.337", status.Version);
        AssertEx.False(status.LoggedIn);
        AssertEx.Equal("none", status.AuthMethod);
        AssertEx.Equal("Claude Code isn't signed in. Run claude in Terminal once and sign in there.", status.Detail);
        AssertEx.True(status.IsInstalled);
    }

    [Fact]
    public void TestSavedLoginCountsAsSignedInWhenAuthStatusCantSeeIt()
    {
        var auth = Output("""{"loggedIn": false, "authMethod": "none", "apiProvider": "firstParty"}""", status: 1);
        var status = ClaudeCLI.InterpretStatus("/c", Output("2.1.337"), auth, hasApiKey: false, hasSavedLogin: true);
        AssertEx.True(status.LoggedIn);
        AssertEx.Equal("claude.ai", status.AuthMethod);
        AssertEx.Equal("Using your Claude Code sign-in", status.Detail);
    }

    [Fact]
    public void TestAPIKeyCountsAsSignedIn()
    {
        var auth = Output("""{"loggedIn": false, "authMethod": "none", "apiProvider": "firstParty"}""");
        var status = ClaudeCLI.InterpretStatus("/c", Output("2.1.337"), auth, hasApiKey: true);
        AssertEx.True(status.LoggedIn);
        AssertEx.Equal("api_key", status.AuthMethod);
        AssertEx.Equal("Using an Anthropic API key", status.Detail);
    }

    [Fact]
    public void TestLoggedInWithNoiseAroundJSON()
    {
        var auth = Output("Warning: update available\n{\"loggedIn\": true, \"authMethod\": \"claude.ai\", \"email\": \"x\"}\n");
        var status = ClaudeCLI.InterpretStatus("/c", Output("2.1.337"), auth, hasApiKey: false);
        AssertEx.True(status.LoggedIn);
        AssertEx.Equal("claude.ai", status.AuthMethod);
        AssertEx.Equal("Signed in with claude.ai", status.Detail);
    }

    [Fact]
    public void TestThirdPartyProvider()
    {
        var auth = Output("""{"loggedIn": true, "authMethod": "aws", "apiProvider": "bedrock"}""");
        var status = ClaudeCLI.InterpretStatus("/c", null, auth, hasApiKey: false);
        AssertEx.Equal("Using Amazon Bedrock", status.Detail);
    }

    [Fact]
    public void TestPlainTextAndGarbage()
    {
        AssertEx.Equal(
            new ClaudeCLI.AuthInfo(LoggedIn: false),
            ClaudeCLI.ParseAuthStatus("Not logged in. Run claude auth login.", ""));
        AssertEx.Equal(
            new ClaudeCLI.AuthInfo(LoggedIn: true),
            ClaudeCLI.ParseAuthStatus("", "Logged in as someone"));
        AssertEx.Null(ClaudeCLI.ParseAuthStatus("¯\\_(ツ)_/¯", ""));

        var status = ClaudeCLI.InterpretStatus("/c", Output("2.1.337"), Output("???"), hasApiKey: false);
        AssertEx.False(status.LoggedIn);
        AssertEx.True(status.Detail?.StartsWith("Couldn't check the sign-in status", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void TestTimeoutsAndBrokenBinary()
    {
        var timedOut = ClaudeCLI.InterpretStatus(
            "/c",
            Output("2.1.337"),
            Output("", status: -1, timedOut: true),
            hasApiKey: false);
        AssertEx.False(timedOut.LoggedIn);
        AssertEx.Equal("Couldn't check the sign-in status (claude auth status timed out).", timedOut.Detail);

        var broken = ClaudeCLI.InterpretStatus("/c", null, null, hasApiKey: false);
        AssertEx.Null(broken.Version);
        AssertEx.Equal("Found Claude Code at /c, but it didn't run. Try reinstalling it.", broken.Detail);
    }

    // MARK: Process runner

    [Fact]
    public void TestRunnerCapturesOutputAndStatus()
    {
        if (OperatingSystem.IsWindows())
        {
            string pyScript = MakeFile(
                "echo_exit.py",
                executable: true,
                content: "import sys\nsys.stdout.buffer.write(b'out\\n')\nsys.stderr.buffer.write(b'err\\n')\nsys.exit(4)\n");
            var pyResult = AssertEx.NotNull(ClaudeProcessRunner.Run(pyScript, Array.Empty<string>(), timeout: TimeSpan.FromSeconds(5)));
            AssertEx.Equal("out\n", pyResult.Stdout);
            AssertEx.Equal("err\n", pyResult.Stderr);
            AssertEx.Equal(4, pyResult.Status);
            AssertEx.False(pyResult.TimedOut);

            string cmdScript = MakeFile(
                "echo_exit.cmd",
                executable: true,
                content: "@echo off\r\necho out\r\n(echo err)>&2\r\nexit /b 4\r\n");
            var cmdResult = AssertEx.NotNull(ClaudeProcessRunner.Run(cmdScript, Array.Empty<string>(), timeout: TimeSpan.FromSeconds(5)));
            AssertEx.Equal("out", cmdResult.Stdout.Trim());
            AssertEx.Equal("err", cmdResult.Stderr.Trim());
            AssertEx.Equal(4, cmdResult.Status);
            AssertEx.False(cmdResult.TimedOut);
        }
        else
        {
            var result = AssertEx.NotNull(ClaudeProcessRunner.Run("/bin/sh", new[] { "-c", "echo out; echo err >&2; exit 4" }, timeout: TimeSpan.FromSeconds(5)));
            AssertEx.Equal("out\n", result.Stdout);
            AssertEx.Equal("err\n", result.Stderr);
            AssertEx.Equal(4, result.Status);
            AssertEx.False(result.TimedOut);
        }
    }

    [Fact]
    public void TestRunnerTimesOut()
    {
        var sw = Stopwatch.StartNew();
        ClaudeProcessOutput? result;
        if (OperatingSystem.IsWindows())
        {
            string sleepPy = MakeFile("sleep.py", executable: true, content: "import time\ntime.sleep(10)\n");
            result = AssertEx.NotNull(ClaudeProcessRunner.Run(sleepPy, Array.Empty<string>(), timeout: TimeSpan.FromMilliseconds(200)));
        }
        else
        {
            result = AssertEx.NotNull(ClaudeProcessRunner.Run("/bin/sleep", new[] { "10" }, timeout: TimeSpan.FromMilliseconds(200)));
        }
        AssertEx.True(result.TimedOut);
        AssertEx.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected timeout < 2s, took {sw.Elapsed.TotalSeconds:F2}s");
    }

    [Fact]
    public void TestRunnerReportsUnlaunchableExecutable()
    {
        AssertEx.Null(ClaudeProcessRunner.Run(Path.Combine(_tempDir, "missing"), Array.Empty<string>(), timeout: TimeSpan.FromSeconds(1)));
        if (OperatingSystem.IsWindows())
        {
            AssertEx.Null(ClaudeProcessRunner.Run(Path.Combine(_tempDir, "missing.cmd"), Array.Empty<string>(), timeout: TimeSpan.FromSeconds(1)));
        }
    }
}
