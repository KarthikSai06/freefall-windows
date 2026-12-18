using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Actuation;
using Freefall.App;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using Freefall.UI;
using FreefallCore;

namespace Freefall.Tests;

public sealed class SystemSubsystemsAndRealAppTests
{
    [Fact]
    public async Task UserActivityMonitorIgnoresSyntheticInputAndCleansUpHooks()
    {
        Win32Native.GetCursorPos(out var saved);
        using var monitor = new UserActivityMonitor();
        int takeovers = 0;
        monitor.OnUserTakeover = () => takeovers++;
        monitor.Start();
        monitor.AgentActive = true;

        try
        {
            var primary = AssertEx.NotNull(ScreenGeometry.PrimaryScreen());
            var input = new InputController();
            await input.MoveMouseAsync(
                new PointD(primary.PhysicalBounds.X + 300, primary.PhysicalBounds.Y + 260),
                durationSeconds: 0,
                CancellationToken.None);
            await Task.Delay(100);
            AssertEx.Equal(0, takeovers, "Synthetic SendInput tagged with EventTag must never trigger OnUserTakeover.");
        }
        finally
        {
            monitor.AgentActive = false;
            monitor.Stop();
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point(saved.X, saved.Y);
        }
    }

    [Fact]
    public async Task ReplySpeakerAndSpeechListenerInitializeAndDisposeCleanly()
    {
        var settings = new AppSettings(inMemory: true)
        {
            SpeakReplies = false,
            VoiceLocale = "en-US"
        };

        using var speaker = new ReplySpeaker(settings);
        speaker.Speak("");
        speaker.Stop();

        using var listener = new SpeechListener(settings);
        if (Win32Native.waveInGetNumDevs() > 0)
        {
            await listener.StartAsync();
            AssertEx.True(listener.IsListening);
            await Task.Delay(180);
            listener.Stop();
            AssertEx.False(listener.IsListening);
        }
    }

    [Fact]
    public async Task RealNotepadEndToEndUiaObservationTypingOverlayAndCloseGuard()
    {
        string dir = TestTemp.CreateDir("notepad");
        string name = "Freefall-" + Guid.NewGuid().ToString("N")[..10];
        string scratch = Path.Combine(dir, name + ".txt");
        File.WriteAllText(scratch, "");
        var settings = new AppSettings(inMemory: true) { MouseSpeed = MouseSpeed.Instant };
        using var perception = new PerceptionEngine(settings);
        using var overlay = new OverlayController();
        var launcher = new AppLauncher();
        var executor = new ActionExecutor(perception, overlay, settings, new InputController(), launcher);
        var gate = new GuardedTestDelegate { ApproveConfirm = false };
        executor.Delegate = gate;
        perception.Start();

        bool IsScratchWindow()
        {
            var hwnd = Win32Native.GetForegroundWindow();
            Win32Native.GetWindowThreadProcessId(hwnd, out int pid);
            var title = new System.Text.StringBuilder(512);
            Win32Native.GetWindowTextW(hwnd, title, title.Capacity);
            if (!title.ToString().Contains(name, StringComparison.Ordinal)) return false;
            using var app = Process.GetProcessById(pid);
            return app.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase);
        }

        async Task RunOnScratch(AgentAction action)
        {
            AssertEx.True(IsScratchWindow(), "The scratch Notepad tab lost focus. No input was sent.");
            executor.Enqueue(action);
            await executor.DrainAsync().WaitAsync(TimeSpan.FromSeconds(8));
            executor.TakeFeedback();
        }

        try
        {
            // Use a unique disk-backed tab rather than assuming any existing user's tab is empty.
            using var proc = Process.Start(new ProcessStartInfo("notepad.exe")
            {
                UseShellExecute = false, ArgumentList = { scratch }
            });
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 8000 && !IsScratchWindow()) await Task.Delay(100);
            AssertEx.True(IsScratchWindow(), "The scratch Notepad tab did not become active.");
            await Task.Delay(300);
            var obs = await perception.ObserveAsync(includeScreenshot: true);
            AssertEx.Contains(name, obs.WindowTitle ?? "");
            AssertEx.True(obs.ScreenshotJpeg is { Length: > 2000 });
            AssertEx.True(obs.Elements.Count > 0);
            var editor = obs.Elements.FirstOrDefault(e => e.IsTextInput);
            if (editor is not null)
                await RunOnScratch(new AgentAction.Annotate(new Annotation(AnnotationKind.Box,
                    target: new Target.Element(editor.Id), label: "Notepad Editor")));
            const string phrase = "Freefall Win11 Verified!";
            await RunOnScratch(new AgentAction.Type(phrase));
            await RunOnScratch(new AgentAction.Key([KeyCodes.ParseCombo("ctrl+s")!]));
            await Task.Delay(450);
            AssertEx.Equal(phrase, File.ReadAllText(scratch).TrimEnd('\r', '\n'));
            await RunOnScratch(new AgentAction.Key([KeyCodes.ParseCombo("alt+f4")!]));
            AssertEx.True(gate.Prompts.Any(p => p.Contains("Alt+F4", StringComparison.OrdinalIgnoreCase)));
            await RunOnScratch(new AgentAction.Key([KeyCodes.ParseCombo("ctrl+w")!]));
        }
        finally
        {
            executor.CancelAll();
            TestTemp.DeleteDir(dir);
        }
    }

    [Fact]
    public async Task ExternalFreefallExeMcpProcessRespondsEndToEndOverStdio()
    {
        string exe = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "Freefall.exe");
        if (!File.Exists(exe))
        {
            // Sibling Freefall output folder
            string candidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\Freefall\Debug\net10.0-windows\Freefall.exe"));
            if (!File.Exists(candidate))
                candidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\Freefall\Release\net10.0-windows\Freefall.exe"));
            exe = candidate;
        }
        AssertEx.True(File.Exists(exe), $"Could not locate Freefall.exe next to tests: {exe}");

        var psi = new ProcessStartInfo(exe, "--mcp")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        using var proc = AssertEx.NotNull(Process.Start(psi));
        string payload =
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""" + "\n" +
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""" + "\n" +
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"freefall_status","arguments":{}}}""" + "\n" +
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"freefall_act","arguments":{"commands":"circle 250,250 \"Live\"\nsay \"live-mcp\"\ndone"}}}""" + "\n" +
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"freefall_clear","arguments":{}}}""" + "\n";

        await proc.StandardInput.WriteAsync(payload);
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        bool exited = proc.WaitForExit(15_000);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        AssertEx.True(exited, $"Freefall.exe --mcp did not exit cleanly after EOF. stderr={stderr}");
        AssertEx.Equal(0, proc.ExitCode);
        AssertEx.Contains("\"protocolVersion\":\"2024-11-05\"", stdout);
        AssertEx.Contains("\"freefall_observe\"", stdout);
        AssertEx.Contains("Displays:", stdout);
        AssertEx.Contains("live-mcp", stdout);
        AssertEx.Contains("Cleared all overlay drawings", stdout);
    }

    private sealed class GuardedTestDelegate : IActionExecutorDelegate
    {
        public bool ApproveConfirm { get; set; }
        public List<string> Prompts { get; } = new();
        public void ExecutorWillPerform(AgentAction action, string description) { }
        public void ExecutorDidFail(AgentAction action, string error) { }
        public void ExecutorDidSay(string text) { }
        public Task<bool> ExecutorNeedsConfirmationAsync(string message)
        {
            Prompts.Add(message);
            return Task.FromResult(ApproveConfirm);
        }
    }
}
