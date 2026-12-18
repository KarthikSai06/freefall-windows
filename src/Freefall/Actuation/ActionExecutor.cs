using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using Freefall.Contracts;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Actuation;

internal sealed class ExecutorFailedException : Exception
{
    public ExecutorFailedException(string message) : base(message) { }
}

internal sealed class ExecutorDeclinedException : Exception
{
    public ExecutorDeclinedException(string message) : base(message) { }
}

/// <summary>
/// Executes streamed AgentActions sequentially on one FIFO worker task with generation isolation,
/// pause/resume waiters, password field protection, guarded Windows shortcuts, and overlay feedback.
/// </summary>
public sealed class ActionExecutor : IActionExecuting
{
    private const int MaxFeedbackItems = 20;
    private const double ApprovalWindowSeconds = 15.0;
    private const double PointAnnotationRadius = 22.0;
    private const int ClickSettleMs = 35;
    private const int KeySettleMs = 15;
    private const int FocusSettleMs = 40;
    private const int PassThroughSettleMs = 15;
    private const int FocusPollMs = 15;
    private const int FocusMoveTimeoutMs = 250;

    private readonly IElementResolving _resolver;
    private readonly IOverlayPresenting _overlay;
    private readonly AppSettings _settings;
    private readonly InputController _input;
    private readonly AppLauncher _launcher;

    private Queue<AgentAction> _queue = new();
    private Task? _worker;
    private bool _workerRunning;
    private CancellationTokenSource? _workerCts;
    private int _generation;
    private readonly Dictionary<Guid, TaskCompletionSource> _drainWaiters = new();
    private readonly List<TaskCompletionSource> _pauseWaiters = new();
    private bool _isPaused;
    private readonly List<string> _feedback = new();

    private readonly List<(object Element, long Tick)> _approvedPasswordFields = new();
    private (string Prompt, long Tick)? _lastExactApproval;
    private bool _skipRemaining;
    private int _skippedCount;

    public IActionExecutorDelegate? Delegate { get; set; }

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (_isPaused == value) return;
            _isPaused = value;
            if (!value) ResumePauseWaiters();
        }
    }

    public ActionExecutor(
        IElementResolving resolver,
        IOverlayPresenting overlay,
        AppSettings settings,
        InputController input,
        AppLauncher launcher)
    {
        _resolver = resolver;
        _overlay = overlay;
        _settings = settings;
        _input = input;
        _launcher = launcher;
        _launcher.Prewarm();
    }

    public void Enqueue(AgentAction action)
    {
        if (action.IsControl) return;
        if (_skipRemaining)
        {
            _skippedCount++;
            return;
        }
        _queue.Enqueue(action);
        StartWorkerIfNeeded();
    }

    public async Task DrainAsync(CancellationToken ct = default)
    {
        if (!_workerRunning && _queue.Count == 0) return;
        var id = Guid.NewGuid();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drainWaiters[id] = tcs;
        using var reg = ct.Register(() =>
        {
            tcs.TrySetCanceled(ct);
        });
        try { await tcs.Task; }
        finally { _drainWaiters.Remove(id); }
    }

    public void CancelAll()
    {
        unchecked { _generation++; }
        _queue.Clear();
        _feedback.Clear();
        try { _workerCts?.Cancel(); } catch { }
        _workerCts?.Dispose();
        _workerCts = null;
        _worker = null;
        _workerRunning = false;

        _skipRemaining = false;
        _skippedCount = 0;
        _approvedPasswordFields.Clear();
        _lastExactApproval = null;

        ResumePauseWaiters();
        ResumeDrainWaiters();
    }

    public IReadOnlyList<string> TakeFeedback()
    {
        if (_skippedCount > 0)
        {
            AddFeedback($"skipped {_skippedCount} later command(s) after the action stopped");
        }
        _skipRemaining = false;
        _skippedCount = 0;
        _lastExactApproval = null;
        _approvedPasswordFields.Clear();
        var copy = _feedback.ToList();
        _feedback.Clear();
        return copy;
    }

    private void StartWorkerIfNeeded()
    {
        if (_workerRunning) return;
        int gen = _generation;
        _workerCts?.Dispose();
        _workerCts = new CancellationTokenSource();
        _workerRunning = true;
        var task = RunQueueAsync(gen, _workerCts.Token);
        if (_workerRunning)
            _worker = task;
    }

    private async Task RunQueueAsync(int gen, CancellationToken ct)
    {
        try
        {
            while (gen == _generation && !ct.IsCancellationRequested)
            {
                if (_isPaused)
                {
                    var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pauseWaiters.Add(waiter);
                    await waiter.Task;
                    continue;
                }
                if (_queue.Count == 0) break;
                var action = _queue.Dequeue();
                await PerformAsync(action, gen, ct);
            }
        }
        finally
        {
            if (gen == _generation)
            {
                _workerRunning = false;
                _worker = null;
                ResumeDrainWaiters();
            }
        }
    }

    private async Task PerformAsync(AgentAction action, int gen, CancellationToken ct)
    {
        try
        {
            await ExecuteAsync(action, gen, ct);
        }
        catch (ExecutorDeclinedException ex)
        {
            if (gen == _generation)
            {
                AddFeedback($"User declined: {ex.Message}");
                _queue.Clear();
                _skipRemaining = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || gen != _generation) { }
        catch (Exception ex)
        {
            if (gen != _generation) return;
            _queue.Clear();
            _skipRemaining = true;
            AddFeedback(ex.Message);
            Delegate?.ExecutorDidFail(action, ex.Message);
        }
    }

    private async Task ExecuteAsync(AgentAction action, int gen, CancellationToken ct)
    {
        switch (action)
        {
            case AgentAction.Click c:
            {
                Delegate?.ExecutorWillPerform(c, c.ShortDescription);
                var resolved = await ResolveTargetAsync(c.Target);
                ct.ThrowIfCancellationRequested();

                await WithPointerPassThroughAsync(new[] { resolved.Point }, async () =>
                {
                    await GlideAsync(resolved.Point, ct);
                    ct.ThrowIfCancellationRequested();

                    bool canFastPress = c.Button == MouseButton.Left && c.Count == 1 &&
                                        c.EffectiveModifiers.Count == 0 &&
                                        resolved.Element?.NativeElement is not null &&
                                        resolved.Element.Info.Role is "AXMenuItem" or "AXMenuBarItem";
                    if (canFastPress)
                    {
                        var outcome = await ActuationAX.PressAsync(resolved.Element!.NativeElement);
                        ct.ThrowIfCancellationRequested();
                        if (outcome == PressOutcome.Performed)
                        {
                            _overlay.ShowClickRipple(resolved.Point);
                            await Task.Delay(ClickSettleMs, ct);
                            return;
                        }
                    }

                    await _input.ClickAsync(resolved.Point, c.Button, c.Count, c.EffectiveModifiers, ct);
                    _overlay.ShowClickRipple(resolved.Point);
                    await Task.Delay(ClickSettleMs, ct);
                });
                break;
            }

            case AgentAction.Move m:
            {
                Delegate?.ExecutorWillPerform(m, m.ShortDescription);
                var resolved = await ResolveTargetAsync(m.Target);
                ct.ThrowIfCancellationRequested();
                await WithPointerPassThroughAsync(new[] { resolved.Point }, () => GlideAsync(resolved.Point, ct));
                break;
            }

            case AgentAction.Drag d:
            {
                Delegate?.ExecutorWillPerform(d, d.ShortDescription);
                var start = await ResolveTargetAsync(d.From);
                var end = await ResolveTargetAsync(d.To);
                ct.ThrowIfCancellationRequested();
                await WithPointerPassThroughAsync(new[] { start.Point, end.Point }, async () =>
                {
                    await GlideAsync(start.Point, ct);
                    ct.ThrowIfCancellationRequested();
                    double dur = Math.Max(0.2, _settings.MouseSpeed.GlideDurationSeconds() * 1.5);
                    _overlay.MoveAgentCursor(end.Point, dur);
                    await _input.DragAsync(start.Point, end.Point, dur, ct);
                    await Task.Delay(ClickSettleMs, ct);
                });
                break;
            }

            case AgentAction.Scroll s:
            {
                Delegate?.ExecutorWillPerform(s, s.ShortDescription);
                PointD? pt = null;
                if (s.Target is not null)
                    pt = (await ResolveTargetAsync(s.Target)).Point;
                ct.ThrowIfCancellationRequested();
                await WithPointerPassThroughAsync(new[] { pt ?? _input.MouseLocation }, async () =>
                {
                    if (pt is { } p)
                    {
                        await GlideAsync(p, ct);
                        ct.ThrowIfCancellationRequested();
                    }
                    await _input.ScrollAsync(pt, s.Dx, s.Dy, ct);
                });
                break;
            }

            case AgentAction.Type t:
            {
                await PrepareKeyboardAsync(ct);
                var typingWindow = Win32Native.GetForegroundWindow();
                var field = await ActuationAX.FocusedFieldAsync();
                ct.ThrowIfCancellationRequested();
                string first = FocusParts(t.Text).FirstOrDefault() ?? t.Text;
                Delegate?.ExecutorWillPerform(t, TypeDescription(first, field));
                await CheckPasswordFieldAsync(field, gen, ct);
                await TypeGuardedAsync(t.Text, field, t, gen, typingWindow, ct);
                break;
            }

            case AgentAction.Set s:
            {
                bool knownSecure = _resolver.Resolve((s.Target as Target.Element)?.Id ?? -1)?.Info.IsSecure ?? false;
                Delegate?.ExecutorWillPerform(s, knownSecure ? $"Fill password field {s.Target.ShortDescription}" : s.ShortDescription);
                var resolved = await ResolveTargetAsync(s.Target);
                ct.ThrowIfCancellationRequested();

                if (knownSecure)
                {
                    var preField = new FocusedField(resolved.Element?.NativeElement, null, FieldSecurity.Secure);
                    await CheckPasswordFieldAsync(preField, gen, ct);
                }

                await WithPointerPassThroughAsync(new[] { resolved.Point }, async () =>
                {
                    await GlideAsync(resolved.Point, ct);
                    ct.ThrowIfCancellationRequested();
                    await _input.ClickAsync(resolved.Point, MouseButton.Left, 1, Array.Empty<KeyModifier>(), ct);
                    _overlay.ShowClickRipple(resolved.Point);
                    await Task.Delay(ClickSettleMs, ct);
                });

                await PrepareKeyboardAsync(ct);
                nint targetWindow = Win32Native.GetForegroundWindow();
                Win32Native.GetWindowThreadProcessId(targetWindow, out int targetPid);
                if (resolved.Element is { Pid: > 0 } intended && targetPid != intended.Pid)
                    throw new ExecutorFailedException("The selected field is in a different window. Select it again.");
                var liveField = await ActuationAX.FocusedFieldAsync();
                ct.ThrowIfCancellationRequested();
                if (!knownSecure)
                {
                    await CheckPasswordFieldAsync(liveField, gen, ct);
                }

                await PrepareKeyboardAsync(ct);
                RequireForeground(targetWindow);
                await _input.PressAsync(new[] { new KeyCombo(new[] { KeyModifier.Control }, "a") }, ct);
                await Task.Delay(KeySettleMs, ct);
                ct.ThrowIfCancellationRequested();

                RequireForeground(targetWindow);
                if (s.Text.Length == 0)
                {
                    await _input.PressAsync(new[] { new KeyCombo("delete") }, ct);
                    await Task.Delay(KeySettleMs, ct);
                }
                else
                {
                    await TypeGuardedAsync(s.Text, liveField, s, gen, targetWindow, ct);
                }
                break;
            }

            case AgentAction.Key k:
            {
                Delegate?.ExecutorWillPerform(k, k.ShortDescription);
                var unknown = _input.UnknownKeys(k.Combos);
                if (unknown.Count > 0)
                    throw new ExecutorFailedException($"unknown key {string.Join(", ", unknown.Select(u => $"\"{u}\""))}");

                await PrepareKeyboardAsync(ct);
                nint keyWindow = Win32Native.GetForegroundWindow();
                if (GuardedShortcutPrompt(k.Combos) is { } prompt)
                    await RequireExactApprovalAsync(prompt, gen, ct);

                await PrepareKeyboardAsync(ct);
                RequireForeground(keyWindow);
                await _input.PressAsync(k.Combos, ct);
                await Task.Delay(KeySettleMs, ct);
                break;
            }

            case AgentAction.Open o:
            {
                Delegate?.ExecutorWillPerform(o, o.ShortDescription);
                if (AppLauncher.WebUrlFor(o.Target) is { } webUrl && AppLauncher.FrontmostBrowserWithWindow() is { } browser)
                {
                    await PrepareKeyboardAsync(ct);
                    nint browserWindow = Win32Native.GetForegroundWindow();
                    await _input.PressAsync(new[] { new KeyCombo(new[] { KeyModifier.Control }, "l") }, ct);
                    await Task.Delay(KeySettleMs, ct);
                    ct.ThrowIfCancellationRequested();
                    RequireForeground(browserWindow);
                    await _input.TypeAsync(webUrl.AbsoluteUri, ct);
                    RequireForeground(browserWindow);
                    await _input.PressAsync(new[] { new KeyCombo("return") }, ct);
                    await Task.Delay(KeySettleMs, ct);
                    AddFeedback($"opened {webUrl.AbsoluteUri.TruncatedForDisplay(80)} in the current {browser} tab");
                    return;
                }

                try
                {
                    string fb = await _launcher.OpenAsync(o.Target, prompt => RequireExactApprovalOrBoolAsync(prompt, gen, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    AddFeedback(fb);
                }
                catch (AppLauncherException ex)
                {
                    throw new ExecutorFailedException(ex.Message);
                }
                break;
            }

            case AgentAction.Wait w:
                Delegate?.ExecutorWillPerform(w, w.ShortDescription);
                await Task.Delay(Math.Clamp(w.Milliseconds, 0, 15_000), ct);
                break;

            case AgentAction.Say say:
                Delegate?.ExecutorWillPerform(say, say.ShortDescription);
                Delegate?.ExecutorDidSay(say.Text);
                break;

            case AgentAction.Annotate ann:
            {
                Delegate?.ExecutorWillPerform(ann, ann.ShortDescription);
                var resolved = await ResolveAnnotationAsync(ann.Annotation);
                _overlay.ShowAnnotation(resolved);
                break;
            }

            case AgentAction.ClearAnnotations clr:
                Delegate?.ExecutorWillPerform(clr, clr.ShortDescription);
                _overlay.ClearAnnotations();
                break;

            case AgentAction.Confirm conf:
            {
                Delegate?.ExecutorWillPerform(conf, conf.ShortDescription);
                await AskUserAsync(conf.Question, gen, ct);
                _lastExactApproval = null;
                break;
            }
        }
    }

    private static void RequireForeground(nint intended)
    {
        if (intended == nint.Zero || Win32Native.GetForegroundWindow() != intended)
            throw new ExecutorFailedException("The active window changed. Select the intended window and try again.");
    }

    private async Task TypeGuardedAsync(string text, FocusedField firstField, AgentAction action, int gen, nint intended, CancellationToken ct)
    {
        await PrepareKeyboardAsync(ct);
        RequireForeground(intended);
        if (_input.WillPaste(text))
        {
            await _input.TypeAsync(text, ct);
            return;
        }

        var parts = FocusParts(text);
        var currentField = firstField;
        for (int i = 0; i < parts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string part = parts[i];
            if (i > 0)
            {
                currentField = await FocusedFieldAfterAsync(parts[i - 1], currentField, ct);
                Delegate?.ExecutorWillPerform(action, TypeDescription(part, currentField));
                await CheckPasswordFieldAsync(currentField, gen, ct);
                await PrepareKeyboardAsync(ct);
            }
            RequireForeground(intended);
            await _input.TypeAsync(part, ct);
        }
    }

    private async Task<FocusedField> FocusedFieldAfterAsync(string previousPart, FocusedField previous, CancellationToken ct)
    {
        bool expectMove = previous.Role != "AXTextArea" &&
                          (previousPart.Contains('\t') || previous.Role is "AXTextField" or "AXComboBox");
        if (!expectMove)
            return await ActuationAX.FocusedFieldAsync();

        var uia = ActuationAX.GetThreadUia();
        long start = Stopwatch.GetTimestamp();
        FocusedField latest;
        do
        {
            await Task.Delay(FocusPollMs, ct);
            latest = await ActuationAX.FocusedFieldAsync();
            if (!latest.IsSameElement(previous, uia))
                return latest;
        } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < FocusMoveTimeoutMs);

        return latest;
    }

    private async Task CheckPasswordFieldAsync(FocusedField field, int gen, CancellationToken ct)
    {
        if (field.Security == FieldSecurity.NotSecure) return;

        if (field.Security == FieldSecurity.Secure)
        {
            if (field.NativeElement is not null && IsApprovedPasswordField(field.NativeElement))
                return;

            await AskUserAsync("Type into a password field?", gen, ct);
            _lastExactApproval = null;
            if (field.NativeElement is not null)
                _approvedPasswordFields.Add((field.NativeElement, Stopwatch.GetTimestamp()));
            return;
        }

        // Unknown field security requires explicit approval.
        await AskUserAsync("Type into a field that may be a password field?", gen, ct);
        _lastExactApproval = null;
    }

    private bool IsApprovedPasswordField(object nativeElement)
    {
        long now = Stopwatch.GetTimestamp();
        _approvedPasswordFields.RemoveAll(e => Stopwatch.GetElapsedTime(e.Tick, now).TotalSeconds >= ApprovalWindowSeconds);
        foreach (var entry in _approvedPasswordFields)
        {
            if (ReferenceEquals(entry.Element, nativeElement)) return true;
        }
        return false;
    }

    private async Task RequireExactApprovalAsync(string prompt, int gen, CancellationToken ct)
    {
        if (_lastExactApproval is { } prev &&
            prev.Prompt == prompt &&
            Stopwatch.GetElapsedTime(prev.Tick).TotalSeconds < ApprovalWindowSeconds)
        {
            return;
        }
        await AskUserAsync(prompt, gen, ct);
        _lastExactApproval = (prompt, Stopwatch.GetTimestamp());
    }

    private async Task<bool> RequireExactApprovalOrBoolAsync(string prompt, int gen, CancellationToken ct)
    {
        await RequireExactApprovalAsync(prompt, gen, ct);
        return true;
    }

    private async Task AskUserAsync(string question, int gen, CancellationToken ct)
    {
        bool approved = Delegate is not null && await Delegate.ExecutorNeedsConfirmationAsync(question);
        if (gen != _generation || ct.IsCancellationRequested)
            throw new OperationCanceledException();
        if (!approved)
            throw new ExecutorDeclinedException(question);
    }

    private async Task PrepareKeyboardAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ActuationWindows.ResignKeyFocus())
        {
            await Task.Delay(FocusSettleMs, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (!ActuationWindows.ExternalHasFocus())
            throw new ExecutorFailedException("Select the target window before sending keyboard input.");
    }

    private async Task WithPointerPassThroughAsync(IReadOnlyList<PointD> points, Func<Task> body)
    {
        var modified = ActuationWindows.LetMouseThrough(points);
        try
        {
            if (modified.Count > 0) await Task.Delay(PassThroughSettleMs);
            await body();
        }
        finally
        {
            if (modified.Count > 0)
            {
                ActuationWindows.RestoreMouse(modified);
                await Task.Delay(PassThroughSettleMs);
            }
        }
    }

    private async Task GlideAsync(PointD physicalPoint, CancellationToken ct)
    {
        double baseDur = _settings.MouseSpeed.GlideDurationSeconds();
        double dist = _input.MouseLocation.DistanceTo(physicalPoint);
        double duration = baseDur > 0 && dist >= 1.0
            ? baseDur * Math.Min(1.0, Math.Max(0.4, dist / 600.0))
            : 0.0;
        _overlay.MoveAgentCursor(physicalPoint, duration);
        await _input.MoveMouseAsync(physicalPoint, duration, ct);
    }

    private async Task<(PointD Point, ResolvedElement? Element)> ResolveTargetAsync(Target target)
    {
        switch (target)
        {
            case Target.Element elTarget:
            {
                var el = _resolver.Resolve(elTarget.Id)
                    ?? throw new ExecutorFailedException($"#{elTarget.Id} is no longer on screen; look again");
                var live = await ActuationAX.CurrentFrameAsync(el.NativeElement);
                if (live.Outcome == LiveFrameOutcome.Gone)
                    throw new ExecutorFailedException($"#{elTarget.Id} is no longer on screen; look again");

                var frame = live.Outcome == LiveFrameOutcome.Frame ? live.Frame : el.Info.Frame;
                if (frame.Width <= 0 || frame.Height <= 0)
                    throw new ExecutorFailedException($"#{elTarget.Id} is no longer on screen; look again");

                var pt = OnScreenPoint(frame)
                    ?? throw new ExecutorFailedException($"#{elTarget.Id} is off screen; scroll it into view or look again");
                return (pt, el);
            }

            case Target.Point ptTarget:
            {
                var pt = _resolver.CurrentCanvas.ToScreen(ptTarget.CanvasPoint);
                if (ScreenGeometry.ScreenContaining(pt) is null)
                    throw new ExecutorFailedException($"{ptTarget.ShortDescription} is outside the screen");
                return (pt, null);
            }

            default:
                throw new ExecutorFailedException("invalid target");
        }
    }

    private async Task<ResolvedAnnotation> ResolveAnnotationAsync(Annotation ann)
    {
        var canvas = _resolver.CurrentCanvas;
        RectD? rect = null;
        if (ann.Rect is { } cr)
        {
            rect = canvas.ToScreen(cr.Standardized);
        }
        else if (ann.Target is Target.Element elTarget)
        {
            var el = _resolver.Resolve(elTarget.Id)
                ?? throw new ExecutorFailedException($"#{elTarget.Id} is no longer on screen; look again");
            var live = await ActuationAX.CurrentFrameAsync(el.NativeElement);
            if (live.Outcome == LiveFrameOutcome.Gone)
                throw new ExecutorFailedException($"#{elTarget.Id} is no longer on screen; look again");
            rect = live.Outcome == LiveFrameOutcome.Frame ? live.Frame : el.Info.Frame;
        }
        else if (ann.Target is Target.Point ptTarget)
        {
            var p = canvas.ToScreen(ptTarget.CanvasPoint);
            rect = new RectD(p.X - PointAnnotationRadius, p.Y - PointAnnotationRadius,
                             PointAnnotationRadius * 2, PointAnnotationRadius * 2);
        }

        var points = ann.Points.Select(p => canvas.ToScreen(p)).ToList();
        return new ResolvedAnnotation(ann.Kind, rect, points, ann.Label, ParseColor(ann.Color));
    }

    private static PointD? OnScreenPoint(RectD frame)
    {
        if (ScreenGeometry.ScreenContaining(frame.Center) is not null)
            return frame.Center;

        double bestArea = 0;
        PointD? bestPt = null;
        foreach (var s in ScreenGeometry.AllScreens())
        {
            var overlap = frame.Intersection(s.PhysicalBounds);
            double area = overlap.Width * overlap.Height;
            if (overlap.Width >= 1 && overlap.Height >= 1 && area > bestArea)
            {
                bestArea = area;
                bestPt = overlap.Center;
            }
        }
        return bestPt;
    }

    private static string? GuardedShortcutPrompt(IReadOnlyList<KeyCombo> combos)
    {
        string appName = "the app";
        bool inExplorer = false;
        nint fg = Win32Native.GetForegroundWindow();
        if (fg != nint.Zero)
        {
            Win32Native.GetWindowThreadProcessId(fg, out int pid);
            if (pid > 0)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    appName = p.ProcessName;
                    inExplorer = string.Equals(p.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
                }
                catch { }
            }
        }

        foreach (var combo in combos)
        {
            var mods = new HashSet<KeyModifier>(combo.Modifiers);
            if (combo.Key == "f4" && mods.SetEquals(new[] { KeyModifier.Alt }))
                return $"Quit {appName} (Alt+F4)?";
            if (combo.Key == "q" && mods.SetEquals(new[] { KeyModifier.Control }))
                return $"Quit {appName} (Ctrl+Q)?";
            if (combo.Key == "q" && mods.SetEquals(new[] { KeyModifier.Control, KeyModifier.Shift }))
                return $"Quit {appName} (Ctrl+Shift+Q)?";
            if (combo.Key == "l" && mods.SetEquals(new[] { KeyModifier.Win }))
                return "Lock the screen (Win+L)?";
            if (combo.Key == "escape" && mods.SetEquals(new[] { KeyModifier.Control, KeyModifier.Shift }))
                return "Open Task Manager (Ctrl+Shift+Esc)?";
            if (combo.Key == "forwarddelete" && mods.SetEquals(new[] { KeyModifier.Control, KeyModifier.Alt }))
                return "Open Windows Security (Ctrl+Alt+Del)?";
            if (combo.Key == "forwarddelete" && mods.SetEquals(new[] { KeyModifier.Shift }))
                return "Permanently delete the selected items (Shift+Del)?";
            if (inExplorer && combo.Key == "forwarddelete" && mods.Count == 0)
                return "Move the selected items to the Recycle Bin (Del)?";
            if (inExplorer && combo.Key == "d" && mods.SetEquals(new[] { KeyModifier.Control }))
                return "Move the selected items to the Recycle Bin (Ctrl+D)?";
        }
        return null;
    }

    private static List<string> FocusParts(string text)
    {
        var parts = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\t' or '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                parts.Add(text[start..(i + 1)]);
                start = i + 1;
            }
        }
        if (start < text.Length) parts.Add(text[start..]);
        return parts;
    }

    private static string TypeDescription(string text, FocusedField field)
    {
        if (field.Security != FieldSecurity.NotSecure)
            return "Type into password field";
        return $"Type “{text.TruncatedForDisplay(40)}”";
    }

    internal static Color? ParseColor(string? named)
    {
        if (string.IsNullOrWhiteSpace(named)) return null;
        string s = named.Trim().ToLowerInvariant();
        switch (s)
        {
            case "red": return Color.FromRgb(255, 59, 48);
            case "orange": return Color.FromRgb(255, 149, 0);
            case "yellow": return Color.FromRgb(255, 204, 0);
            case "green": return Color.FromRgb(52, 199, 89);
            case "blue": return Color.FromRgb(0, 122, 255);
            case "purple": return Color.FromRgb(175, 82, 222);
            case "pink": return Color.FromRgb(255, 45, 85);
            case "white": return Colors.White;
            case "black": return Colors.Black;
            case "gray":
            case "grey": return Color.FromRgb(142, 142, 147);
            case "cyan": return Color.FromRgb(50, 173, 230);
            case "teal": return Color.FromRgb(48, 176, 199);
            case "indigo": return Color.FromRgb(88, 86, 214);
            case "brown": return Color.FromRgb(162, 132, 94);
            case "mint": return Color.FromRgb(0, 199, 190);
        }

        if (s.StartsWith('#'))
        {
            string hex = s[1..];
            if (hex.Length == 3)
            {
                hex = string.Create(6, hex, (span, h) =>
                {
                    span[0] = span[1] = h[0];
                    span[2] = span[3] = h[1];
                    span[4] = span[5] = h[2];
                });
            }
            if (hex.Length == 6 &&
                byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
                byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
                byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                return Color.FromRgb(r, g, b);
            }
        }
        return null;
    }

    private void AddFeedback(string line)
    {
        _feedback.Add(line);
        if (_feedback.Count > MaxFeedbackItems)
            _feedback.RemoveAt(0);
    }

    private void ResumePauseWaiters()
    {
        if (_pauseWaiters.Count == 0) return;
        var list = _pauseWaiters.ToList();
        _pauseWaiters.Clear();
        foreach (var w in list) w.TrySetResult();
    }

    private void ResumeDrainWaiters()
    {
        if (_drainWaiters.Count == 0) return;
        var list = _drainWaiters.Values.ToList();
        _drainWaiters.Clear();
        foreach (var w in list) w.TrySetResult();
    }
}
