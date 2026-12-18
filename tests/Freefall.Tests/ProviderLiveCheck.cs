using System.Diagnostics;
using System.IO;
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
    private readonly int _pid;
    private int _field;
    private bool _applied;
    private bool _blocked;

    private ProviderLiveCheck(PerceptionEngine perception, ActionExecutor executor, int pid)
        => (_perception, _executor, _pid) = (perception, executor, pid);

    public static int Run(bool codex)
    {
        var key = codex ? null : Environment.GetEnvironmentVariable("FREEFALL_GROQ_API_KEY");
        Environment.SetEnvironmentVariable("FREEFALL_GROQ_API_KEY", null);
        if (!codex && string.IsNullOrWhiteSpace(key))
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
        if (!codex && string.IsNullOrWhiteSpace(key)) return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.InvokeAsync(async () =>
        {
            int code = 1;
            try
            {
                await CheckAsync(key);
                code = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(key is null ? ex.Message : ex.Message.Replace(key, "[redacted]")); }
            finally { app.Shutdown(code); }
        });
        return app.Run();
    }

    private static async Task CheckAsync(string? key)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        IClaudeSessioning session;
        string model;
        if (key is null)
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
            Win32Native.SetForegroundWindow(child.MainWindowHandle);
            var settings = new AppSettings(inMemory: true)
            {
                Model = model, ScreenshotPolicy = ScreenshotPolicy.Never,
                MouseSpeed = MouseSpeed.Instant, MaxStepsPerTask = 1
            };
            using var perception = new PerceptionEngine(settings);
            using var overlay = new OverlayController();
            var executor = new ActionExecutor(perception, overlay, settings, new InputController(), new AppLauncher());
            var check = new ProviderLiveCheck(perception, executor, child.Id);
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

    public async Task<ScreenObservation> ObserveAsync(bool includeScreenshot, CancellationToken ct = default)
    {
        var obs = await _perception.ObserveAsync(false, ct);
        AssertEx.Equal(_pid, obs.Pid, "The test window must be in the foreground.");
        var field = obs.Elements.Single(e => e.Label == "Notes Input" && e.IsTextInput && !e.IsSecure);
        _field = field.Id;
        return new ScreenObservation("Freefall Test", canvas: obs.Canvas,
            elements: [field with { Value = null }], screenRecordingAvailable: false);
    }

    public void Enqueue(AgentAction action)
    {
        Win32Native.GetWindowThreadProcessId(Win32Native.GetForegroundWindow(), out int pid);
        if (pid != _pid || _blocked || _applied ||
            action is not AgentAction.Set { Target: Target.Element target, Text: Phrase } || target.Id != _field)
        {
            Console.Error.WriteLine($"Blocked {action.GetType().Name}. Target foreground={pid == _pid}, already applied={_applied}, expected field=#{_field}.");
            if (action is AgentAction.Set set)
                Console.Error.WriteLine($"Proposed target={set.Target.ShortDescription}, exact test phrase={set.Text == Phrase}.");
            _blocked = true;
            return;
        }
        _applied = true;
        _executor.Enqueue(action);
    }

    public IActionExecutorDelegate? Delegate { get => _executor.Delegate; set => _executor.Delegate = value; }
    public bool IsPaused { get => _executor.IsPaused; set => _executor.IsPaused = value; }
    public Task DrainAsync(CancellationToken ct = default) => _executor.DrainAsync(ct);
    public void CancelAll() => _executor.CancelAll();
    public IReadOnlyList<string> TakeFeedback() => _executor.TakeFeedback();
}
