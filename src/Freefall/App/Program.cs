using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Freefall.Actuation;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using Freefall.UI;
using FreefallCore;

namespace Freefall.App;

public static class Program
{
    public const string Version = "0.5.0";

    [STAThread]
    public static int Main(string[] args)
    {
        Win32Native.AttachParentConsoleIfInteractive();

        if (Array.IndexOf(args, "--version") >= 0)
        {
            Console.WriteLine($"Freefall {Version}");
            return 0;
        }

        if (Array.IndexOf(args, "--mcp-config") >= 0)
        {
            Console.WriteLine(McpServer.BuildMcpConfigJson());
            return 0;
        }

        var opts = new DebugOptions(args);

        if (opts.Problem is { } problem)
        {
            Console.Error.WriteLine(problem);
            return 2;
        }

        if (Array.IndexOf(args, "--mcp") >= 0)
        {
            return RunMcpMode();
        }

        if (opts.HasFlag("--bench"))
        {
            return LatencyBench.RunAsync(opts, DebugOptions.ValueAfter("--bench", args), AppSettings.Shared, APIKeyStore.Shared)
                .GetAwaiter().GetResult();
        }

        if (opts.HasFlag("--check-gemini"))
            return DebugCommands.CheckGeminiAsync(opts, AppSettings.Shared, APIKeyStore.Shared).GetAwaiter().GetResult();

        bool vision = opts.HasFlag("--check-agy-vision");
        if (opts.HasFlag("--check-codex") || opts.HasFlag("--check-agy") || vision)
        {
            var settings = AppSettings.Shared;
            try
            {
                bool agy = vision || opts.HasFlag("--check-agy");
                string model = opts.ModelId ?? (agy
                    ? settings.IsAntigravitySelected ? settings.Model : "agy"
                    : settings.IsCodexSelected ? settings.Model : "codex");
                var check = vision ? AntigravityVisionCheck.RunAsync(settings.AntigravityPath, model, retest: opts.HasFlag("--retest"))
                    : agy ? AntigravityCLI.TestConnectionAsync(settings.AntigravityPath, model)
                    : CodexCLI.TestConnectionAsync(settings.CodexPath, model, settings.Effort);
                Console.WriteLine(check.GetAwaiter().GetResult());
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }

        if (opts.HasFlag("--list-models"))
        {
            return DebugCommands.RunListModelsAsync(opts, args, AppSettings.Shared, APIKeyStore.Shared)
                .GetAwaiter().GetResult();
        }

        if (opts.HasFlag("--panel-snapshot"))
        {
            string? prefix = DebugOptions.ValueAfter("--panel-snapshot", args);
            if (!string.IsNullOrWhiteSpace(prefix))
                return RunPanelSnapshot(prefix);
            Console.Error.WriteLine("Usage: Freefall --panel-snapshot <prefix>");
            return 2;
        }

        if (opts.HasFlag("--dump-screen"))
        {
            using var perception = new PerceptionEngine(AppSettings.Shared);
            perception.Start();
            Thread.Sleep(250);
            return DebugCommands.RunDumpScreenAsync(perception).GetAwaiter().GetResult();
        }

        if (opts.HasFlag("--screenshot"))
        {
            string? outPath = DebugOptions.ValueAfter("--screenshot", args);
            if (string.IsNullOrWhiteSpace(outPath))
            {
                Console.Error.WriteLine("Usage: Freefall --screenshot <output.jpg>");
                return 2;
            }
            using var perception = new PerceptionEngine(AppSettings.Shared);
            perception.Start();
            Thread.Sleep(250);
            return DebugCommands.RunScreenshotAsync(perception, outPath).GetAwaiter().GetResult();
        }

        if (opts.HasFlag("--act"))
        {
            string? cmds = DebugOptions.ValueAfter("--act", args);
            if (string.IsNullOrWhiteSpace(cmds))
            {
                Console.Error.WriteLine("Usage: Freefall --act \"<commands>\"");
                return 2;
            }
            return RunStaAppAsync(async () =>
            {
                using var perception = new PerceptionEngine(AppSettings.Shared);
                using var overlay = new OverlayController();
                var executor = new ActionExecutor(perception, overlay, AppSettings.Shared, new InputController(), new AppLauncher());
                perception.Start();
                await Task.Delay(250);
                return await DebugCommands.RunActAsync(perception, executor, cmds);
            });
        }

        if (opts.HasFlag("--dry-run"))
        {
            string task = DebugOptions.ValueAfter("--dry-run", args) ?? "What's on my screen?";
            using var perception = new PerceptionEngine(AppSettings.Shared);
            perception.Start();
            Thread.Sleep(250);
            return DryRun.RunAsync(opts, task, AppSettings.Shared, APIKeyStore.Shared, perception)
                .GetAwaiter().GetResult();
        }

        if (opts.HasFlag("--run-task"))
        {
            string instruction = DebugOptions.ValueAfter("--run-task", args) ?? "";
            return RunStaAppAsync(async () =>
            {
                using var perception = new PerceptionEngine(AppSettings.Shared);
                using var overlay = new OverlayController();
                using var activity = new UserActivityMonitor();
                var executor = new ActionExecutor(perception, overlay, AppSettings.Shared, new InputController(), new AppLauncher());
                perception.Start();
                await Task.Delay(250);
                return await DebugCommands.RunTaskAsync(opts, instruction, AppSettings.Shared, APIKeyStore.Shared, perception, executor, activity);
            });
        }

        if (args.Length != 0)
        {
            Console.Error.WriteLine("Choose --version, --check-codex, --check-gemini, --check-agy, --check-agy-vision, --list-models, --dry-run, --run-task, --dump-screen, --screenshot, --act, --bench, --mcp or --panel-snapshot.");
            return 2;
        }

        // Normal interactive tray app
        using var reopen = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Freefall_Reopen");
        using var singleInstance = new Mutex(true, @"Local\Freefall_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            reopen.Set();
            return 0;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        using var appDelegate = new AppDelegate(AppSettings.Shared, APIKeyStore.Shared);
        var signal = ThreadPool.RegisterWaitForSingleObject(reopen,
            (_, _) => app.Dispatcher.BeginInvoke(appDelegate.ShowPanel), null, Timeout.Infinite, false);
        try { return app.Run(); }
        finally { signal.Unregister(null); }
    }

    private static int RunMcpMode()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        using var perception = new PerceptionEngine(AppSettings.Shared);
        using var overlay = new OverlayController();
        var executor = new ActionExecutor(perception, overlay, AppSettings.Shared, new InputController(), new AppLauncher());
        perception.Start();

        var mcp = new McpServer(app.Dispatcher, perception, executor, overlay);
        _ = Task.Run(async () =>
        {
            try { await mcp.RunAsync(); }
            finally { _ = app.Dispatcher.BeginInvoke(() => app.Shutdown(0)); }
        });
        return app.Run();
    }

    private static int RunStaAppAsync(Func<Task<int>> body)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        int exitCode = 1;
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { exitCode = await body(); }
            catch (Exception ex) { Console.Error.WriteLine($"Freefall failed. {ex.Message}"); }
            finally { app.Shutdown(exitCode); }
        });
        app.Run();
        return exitCode;
    }

    private static int RunPanelSnapshot(string prefix)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var keys = new APIKeyStore { UsesKeychain = false };
        var settings = new AppSettings(inMemory: true);
        var perms = new PermissionsManager();

        using var panel = new CommandPanelController(settings, keys);
        panel.DebugSnapshot($"{prefix}-idle.png", "idle");
        panel.DebugSnapshot($"{prefix}-details.png", "details");
        panel.DebugSnapshot($"{prefix}-compact.png", "compact");
        panel.Hide();

        using var settingsWin = new SettingsWindowController(
            settings, keys, perms, () => new ClaudeStatus { Detail = "Not checked in snapshot" }, () => { }, autosaveBounds: false);
        foreach (var preset in ModelPreset.All)
            settingsWin.DebugSnapshot($"{prefix}-settings-{preset.Id}.png", AppSettings.MakeModelId(preset.Id, preset.DefaultModel));
        settingsWin.DebugSnapshot($"{prefix}-settings-agy.png", "agy");
        settingsWin.DebugSnapshot($"{prefix}-settings-codex.png", "codex");

        using var onboarding = new OnboardingWindowController(
            settings, keys, perms, () => new ClaudeStatus { Detail = "Not checked in snapshot" }, () => { });
        onboarding.DebugSnapshot($"{prefix}-onboarding.png", AppSettings.MakeModelId("openai", ModelPreset.OpenAI.DefaultModel));

        Console.WriteLine($"Wrote {6 + ModelPreset.All.Count} panel snapshots with prefix {prefix}");
        return 0;
    }
}
