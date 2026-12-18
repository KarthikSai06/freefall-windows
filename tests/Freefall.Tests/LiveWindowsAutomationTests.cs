using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Freefall.Actuation;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;
using Freefall.UI;
using FreefallCore;

namespace Freefall.Tests;

public sealed class LiveWindowsAutomationTests
{
    [Fact]
    public async Task LiveUiaReadsChildWindowRedactsPasswordAndExecutesClickAndSetAndOverlay()
    {
        string dir = TestTemp.CreateDir("liveuia");
        string readyFile = Path.Combine(dir, "ready.txt");
        string reportFile = Path.Combine(dir, "report.json");
        string exe = Environment.ProcessPath!;

        Process? child = null;
        Win32Native.GetCursorPos(out var originalCursor);

        try
        {
            child = AssertEx.NotNull(Process.Start(new ProcessStartInfo(exe)
            {
                Arguments = $"--child-target \"{readyFile}\" \"{reportFile}\"",
                UseShellExecute = false
            }));

            // Wait for child window ready signal and click its non-interactive header so Windows focuses it
            var sw = Stopwatch.StartNew();
            while (!File.Exists(readyFile) && sw.ElapsedMilliseconds < 8000)
                await Task.Delay(40);
            AssertEx.True(File.Exists(readyFile), "Child WPF target window did not render in time.");
            await Task.Delay(250);

            var settings = new AppSettings(inMemory: true) { MouseSpeed = MouseSpeed.Instant };
            using var perception = new PerceptionEngine(settings);
            using var overlay = new OverlayController();
            var input = new InputController();
            var launcher = new AppLauncher();
            var executor = new ActionExecutor(perception, overlay, settings, input, launcher);

            child.Refresh();
            Win32Native.SetForegroundWindow(child.MainWindowHandle);
            await Task.Delay(250);

            perception.Start();
            await Task.Delay(200);

            var obs = await perception.ObserveAsync(includeScreenshot: true);
            string formatted = ObservationFormatter.Format(obs);

            // Verify real cross-process Windows UIA read the child window and elements
            AssertEx.Equal(child.Id, obs.Pid);
            AssertEx.Contains("Freefall Child Test Target", obs.WindowTitle ?? "");
            AssertEx.True(obs.Elements.Count >= 4, $"Expected UIA controls, got {obs.Elements.Count}:\n{formatted}");
            AssertEx.DoesNotContain("super-secret-pin-99", formatted);

            var btn = AssertEx.NotNull(obs.Elements.FirstOrDefault(e => e.Label.Contains("Action Trigger", StringComparison.OrdinalIgnoreCase)), $"Button not found in UIA tree:\n{formatted}");
            var edit = AssertEx.NotNull(obs.Elements.FirstOrDefault(e => e.Label.Contains("Notes Input", StringComparison.OrdinalIgnoreCase)), $"TextBox not found in UIA tree:\n{formatted}");
            var pwd = AssertEx.NotNull(obs.Elements.FirstOrDefault(e => e.Label.Contains("Secret PIN", StringComparison.OrdinalIgnoreCase)), $"PasswordBox not found in UIA tree:\n{formatted}");
            AssertEx.True(pwd.IsSecure, "PasswordBox should have IsSecure == true.");
            AssertEx.True(obs.ScreenshotJpeg is { Length: > 1000 });

            // Test overlay visual annotations + cursor glide + click + set + password guard
            var uiDelegate = new TestExecutorDelegate { ApproveConfirm = false };
            executor.Delegate = uiDelegate;

            executor.Enqueue(new AgentAction.Annotate(new Annotation(AnnotationKind.Circle, target: new Target.Element(btn.Id), label: "Target Btn")));
            executor.Enqueue(new AgentAction.Annotate(new Annotation(AnnotationKind.Box, target: new Target.Element(edit.Id), label: "Edit")));
            executor.Enqueue(new AgentAction.Annotate(new Annotation(AnnotationKind.Arrow, target: new Target.Element(btn.Id), label: "Here")));
            executor.Enqueue(new AgentAction.Annotate(new Annotation(AnnotationKind.Note, target: new Target.Element(btn.Id), label: "Note")));
            executor.Enqueue(new AgentAction.Annotate(new Annotation(AnnotationKind.Path, points: new[] { new PointD(10, 10), new PointD(80, 80) }, label: "Path")));
            executor.Enqueue(new AgentAction.Click(new Target.Element(btn.Id)));
            executor.Enqueue(new AgentAction.Set(new Target.Element(edit.Id), "Hello Freefall Windows!"));
            await executor.DrainAsync();

            int clicks = 0;
            string txt = "";
            var textSw = Stopwatch.StartNew();
            while (textSw.ElapsedMilliseconds < 2000)
            {
                if (File.Exists(reportFile))
                {
                    try
                    {
                        string reportJson = File.ReadAllText(reportFile);
                        using var doc = JsonDocument.Parse(reportJson);
                        clicks = doc.RootElement.GetProperty("clicks").GetInt32();
                        txt = doc.RootElement.GetProperty("editText").GetString() ?? "";
                        if (clicks >= 1 && txt == "Hello Freefall Windows!")
                            break;
                    }
                    catch { }
                }
                await Task.Delay(30);
            }
            AssertEx.True(clicks >= 1, $"Expected button click >= 1 in child target, got {clicks}.");
            AssertEx.Equal("Hello Freefall Windows!", txt);

            using (var panel = new CommandPanelController(settings, new Freefall.App.APIKeyStore { UsesKeychain = false }))
            {
                panel.FocusInput();
                await Task.Delay(100);
                var target = await perception.ObserveAsync(false);
                AssertEx.Equal(child.Id, target.Pid);
                executor.Enqueue(new AgentAction.Type(" ok"));
                await executor.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(120);
                using var updated = JsonDocument.Parse(File.ReadAllText(reportFile));
                AssertEx.Equal("Hello Freefall Windows! ok", updated.RootElement.GetProperty("editText").GetString());
            }

            // Password field Set/Type WITHOUT confirm approval must prompt & refuse
            uiDelegate.ConfirmPrompts.Clear();
            executor.Enqueue(new AgentAction.Set(new Target.Element(pwd.Id), "blocked-secret"));
            await executor.DrainAsync();
            AssertEx.True(uiDelegate.ConfirmPrompts.Count >= 1, "Password field Set must request confirmation.");

            // Clean up overlay
            executor.Enqueue(new AgentAction.ClearAnnotations());
            await executor.DrainAsync();
            overlay.HideAgentCursor();
            overlay.SetWorking(false);
        }
        finally
        {
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point(originalCursor.X, originalCursor.Y);
            if (child is not null && !child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); } catch { }
            }
            TestTemp.DeleteDir(dir);
        }
    }

    private sealed class TestExecutorDelegate : IActionExecutorDelegate
    {
        public bool ApproveConfirm { get; set; }
        public System.Collections.Generic.List<string> ConfirmPrompts { get; } = new();
        public void ExecutorWillPerform(AgentAction action, string description) { }
        public void ExecutorDidFail(AgentAction action, string error) { }
        public void ExecutorDidSay(string text) { }
        public Task<bool> ExecutorNeedsConfirmationAsync(string message)
        {
            ConfirmPrompts.Add(message);
            return Task.FromResult(ApproveConfirm);
        }
    }
}
