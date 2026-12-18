using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using Freefall.Actuation;
using Freefall.App;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using Freefall.UI;
using FreefallCore;

namespace Freefall.Tests;

// Explicit opt-in only. No ambient desktop data or credentials are written to the report.
internal sealed class ProviderLiveCheck : IPerceiving, IActionExecuting
{
    private const string Phrase = "Freefall verified";
    private readonly PerceptionEngine _perception;
    private readonly ActionExecutor _executor;
    private readonly Process _child;
    private int TargetPid => _child.Id;
    private AgentAction.Set? _pending;
    private int _field;
    private bool _applied;
    private bool _blocked;

    private ProviderLiveCheck(PerceptionEngine perception, ActionExecutor executor, Process child)
        => (_perception, _executor, _child) = (perception, executor, child);

    public static int Run(string provider)
    {
        bool groq = provider == "--groq-live";
        var key = !groq ? null : Environment.GetEnvironmentVariable("FREEFALL_GROQ_API_KEY");
        Environment.SetEnvironmentVariable("FREEFALL_GROQ_API_KEY", null);
        if (groq && string.IsNullOrWhiteSpace(key))
        {
            Console.Write("Groq API key (hidden): ");
            var input = new StringBuilder();
            while (true)
            {
                var k = Console.ReadKey(intercept: true);
                if (k.Key == ConsoleKey.Enter) break;
                if (k.Key == ConsoleKey.Backspace && input.Length > 0) input.Length--;
                if (!char.IsControl(k.KeyChar)) input.Append(k.KeyChar);
            }
            key = input.ToString().Trim();
            input.Clear();
            Console.WriteLine();
        }
        if (groq && string.IsNullOrWhiteSpace(key)) return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.InvokeAsync(async () =>
        {
            int code = 1;
            try
            {
                await CheckAsync(key, provider == "--agy-live");
                code = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(key is null ? ex.Message : ex.Message.Replace(key, "[redacted]")); }
            finally { app.Shutdown(code); }
        });
        return app.Run();
    }

    private static async Task CheckAsync(string? key, bool agy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(agy ? 150 : 90));
        var ct = timeout.Token;
        IClaudeSessioning session;
        string model;
        if (agy)
        {
            model = "agy";
            session = await DebugCommands.CreateCliAsync(model, new AppSettings(inMemory: true))
                ?? throw new Exception("Antigravity CLI not found");
        }
        else if (key is null)
        {
            model = "codex";
            var path = await CodexCLI.ResolveAsync("", ct) ?? throw new Exception("Codex CLI not found");
            session = new CodexSession(() => CodexCLI.MakeLaunchConfig(model, "low", "", path));
        }
        else
        {
            var cfg = ModelPreset.Groq.MakeConfig("openai/gpt-oss-120b", key, SystemPrompt.Build());
            AssertEx.False(cfg.SendsImages);
            var probe = await HTTPModelSession.TestConnectionAsync(cfg, ct: ct);
            AssertEx.True(probe.Ok && probe.FirstTokenMs.HasValue, probe.Message);
            Console.WriteLine(probe.Message);
            session = new HTTPModelSession(() => cfg);
            model = "groq/" + cfg.Model;
        }
        using var lifetime = (IDisposable)session;
        string dir = TestTemp.CreateDir("live");
        string ready = Path.Combine(dir, "ready.txt");
        string report = Path.Combine(dir, "report.json");
        Win32Native.GetCursorPos(out var original);
        using var child = AssertEx.NotNull(Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            ArgumentList = { "--child-target", ready, report }
        }));
        try
        {
            while (!File.Exists(ready) && !child.HasExited) await Task.Delay(50, ct);
            await Task.Delay(250, ct);
            await FocusTestWindowAsync(child, ct);
            var settings = new AppSettings(inMemory: true)
            {
                Model = model, ScreenshotPolicy = ScreenshotPolicy.Never,
                MouseSpeed = MouseSpeed.Instant, MaxStepsPerTask = 1
            };
            using var perception = new PerceptionEngine(settings);
            using var overlay = new OverlayController();
            var executor = new ActionExecutor(perception, overlay, settings, new InputController(), new AppLauncher());
            var check = new ProviderLiveCheck(perception, executor, child);
            perception.Start();
            await Task.Delay(300, ct);
            var ui = new TaskRunnerUI(_ => { Console.WriteLine("Blocked unexpected confirmation."); check._blocked = true; });
            var agent = new AgentController(session, check, check, ui, settings.ToAgentSettings);
            try
            {
                agent.Submit($"Use a single set command to put exactly \"{Phrase}\" in Notes Input, then done.", InputSource.Typed);
                while (agent.Phase.IsBusy) await Task.Delay(50, ct);
                if (agent.Phase is AgentPhase.Error err) throw new Exception(err.Message);
                AssertEx.True(check._applied && !check._blocked, "Expected exactly one permitted field update.");
                await Task.Delay(180, ct);
                using var result = JsonDocument.Parse(await File.ReadAllTextAsync(report, ct));
                AssertEx.Equal(Phrase, result.RootElement.GetProperty("editText").GetString());
                AssertEx.Equal(0, result.RootElement.GetProperty("clicks").GetInt32());
                Console.WriteLine($"PASS: {model} returned the command and Windows reported the exact text.");
            }
            finally { agent.Stop(); }
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point(original.X, original.Y);
            TestTemp.DeleteDir(dir);
        }
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Win32Native.POINT point);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref Win32Native.POINT point);

    private static async Task FocusTestWindowAsync(Process child, CancellationToken ct)
    {
        child.Refresh();
        nint handle = child.MainWindowHandle;
        AssertEx.True(handle != 0 && !child.HasExited, "The test window did not open.");
        Win32Native.SetForegroundWindow(handle);
        await Task.Delay(200, ct);
        if (Win32Native.GetForegroundWindow() == handle) return;

        // Windows can decline focus from a background runner. Only click the test window's empty padding.
        var point = new Win32Native.POINT { X = 9, Y = 9 };
        Win32Native.GetWindowThreadProcessId(handle, out int owner);
        AssertEx.True(owner == child.Id && ClientToScreen(handle, ref point) && WindowFromPoint(point) == handle,
            "The test window is covered. No click sent.");
        await new InputController().ClickAsync(new PointD(point.X, point.Y), MouseButton.Left, 1, [], ct);
        await Task.Delay(200, ct);
        AssertEx.True(Win32Native.GetForegroundWindow() == handle, "Could not activate the test window.");
    }

    public async Task<ScreenObservation> ObserveAsync(bool includeScreenshot, CancellationToken ct = default)
    {
        Win32Native.GetWindowThreadProcessId(Win32Native.GetForegroundWindow(), out int activePid);
        AssertEx.Equal(TargetPid, activePid, "Stopped before reading an unrelated window.");
        var obs = await _perception.ObserveAsync(false, ct);
        AssertEx.Equal(TargetPid, obs.Pid, "The test window must be in the foreground.");
        var field = obs.Elements.Single(e => e.Label == "Notes Input" && e.IsTextInput && !e.IsSecure);
        _field = field.Id;
        return new ScreenObservation("Freefall Test", canvas: obs.Canvas,
            elements: [field with { Value = null }], screenRecordingAvailable: false);
    }

    public void Enqueue(AgentAction action)
    {
        // Check the entire batch before performing any input. Only this temporary field is allowed.
        if (_blocked || _applied || _pending is not null ||
            action is not AgentAction.Set { Target: Target.Element target, Text: Phrase } set || target.Id != _field)
        {
            Console.Error.WriteLine($"Blocked unexpected {action.GetType().Name} in the test.");
            _blocked = true;
            return;
        }
        _pending = set;
    }

    public IActionExecutorDelegate? Delegate { get => _executor.Delegate; set => _executor.Delegate = value; }
    public bool IsPaused { get => _executor.IsPaused; set => _executor.IsPaused = value; }
    public async Task DrainAsync(CancellationToken ct = default)
    {
        if (_pending is not { } action || _blocked) return;
        if (Win32Native.GetForegroundWindow() != _child.MainWindowHandle)
        {
            Console.WriteLine("Rechecking the temporary test window after the model reply.");
            await FocusTestWindowAsync(_child, ct);
        }
        if (_pending != action || _blocked) return;
        _pending = null;
        Win32Native.GetWindowThreadProcessId(Win32Native.GetForegroundWindow(), out int pid);
        AssertEx.Equal(TargetPid, pid, "Stopped before acting on an unrelated window.");
        var element = AssertEx.NotNull(_perception.Resolve(_field));
        AssertEx.Equal(TargetPid, element.Pid);
        AssertEx.Equal("Notes Input", element.Info.Label);
        var center = element.Info.Frame.Center;
        var point = new Win32Native.POINT { X = (int)center.X, Y = (int)center.Y };
        AssertEx.Equal(_child.MainWindowHandle, WindowFromPoint(point), "The test field is covered.");
        _applied = true;
        _executor.Enqueue(action);
        await _executor.DrainAsync(ct);
    }
    public void CancelAll()
    {
        _pending = null;
        _executor.CancelAll();
    }
    public IReadOnlyList<string> TakeFeedback() => _executor.TakeFeedback();
}
