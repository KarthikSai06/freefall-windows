using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

public static class TestTurnResults
{
    public static readonly TurnResult Ok = new()
    {
        IsError = false,
        Subtype = "success",
        Text = "",
        DurationMs = 10,
    };

    public static readonly TurnResult Interrupted = new()
    {
        IsError = true,
        Subtype = "error_during_execution",
        TerminalReason = "interrupted",
    };
}

public sealed class MockSession : IClaudeSessioning
{
    public Action<ClaudeEvent>? EventHandler { get; set; }
    public Action<string?>? TerminationHandler { get; set; }
    public bool IsRunning { get; set; }
    public Exception? StartError { get; set; }
    public List<(string Text, byte[]? Image)> Sent { get; } = new();
    public int Interrupts { get; private set; }
    public int Restarts { get; private set; }
    public int Starts { get; private set; }

    public IReadOnlyList<string> SentTexts => Sent.Select(x => x.Text).ToList();

    public void Start()
    {
        if (StartError is not null) throw StartError;
        if (!IsRunning) Starts++;
        IsRunning = true;
    }

    public void Send(string text, byte[]? imageJpeg, MessagePriority? priority = null)
    {
        _ = priority;
        Start();
        Sent.Add((text, imageJpeg));
    }

    public void Interrupt() => Interrupts++;

    public void Restart(ClaudeLaunchConfig? config = null)
    {
        _ = config;
        if (StartError is not null) throw StartError;
        Restarts++;
        IsRunning = true;
    }

    public void Shutdown() => IsRunning = false;

    public void Push(params ClaudeEvent[] events)
    {
        foreach (ClaudeEvent evt in events)
            EventHandler?.Invoke(evt);
    }

    /// <summary>A complete streamed reply: message_start, one delta per chunk, message_stop, assistant copy, result.</summary>
    public void Reply(params string[] chunks) => Reply(TestTurnResults.Ok, chunks);

    public void Reply(TurnResult result, params string[] chunks)
    {
        Push(new ClaudeEvent.MessageStart());
        foreach (string chunk in chunks)
            Push(new ClaudeEvent.TextDelta(chunk));
        Push(
            new ClaudeEvent.MessageStop(),
            new ClaudeEvent.Assistant(string.Concat(chunks), IsSynthetic: false),
            new ClaudeEvent.Result(result));
    }
}

public sealed class MockPerception : IPerceiving
{
    public int ElementCount { get; set; } = 20;
    public int MenuItems { get; set; }
    /// <summary>Labels by element id (default "Button N").</summary>
    public Dictionary<int, string> Labels { get; set; } = new();
    public bool AccessibilityAvailable { get; set; } = true;
    public bool ScreenRecordingAvailable { get; set; } = true;
    /// <summary><c>includeScreenshot</c> of every call.</summary>
    public List<bool> Calls { get; } = new();
    /// <summary>When true, the next ObserveAsync() suspends until <see cref="Release"/>.</summary>
    public bool HoldNext { get; set; }
    private TaskCompletionSource<bool>? _held;

    public bool IsHolding => _held is not null;

    public async Task<ScreenObservation> ObserveAsync(bool includeScreenshot, CancellationToken ct = default)
    {
        _ = ct;
        await Task.Yield();
        Calls.Add(includeScreenshot);
        int n = Calls.Count;
        if (HoldNext)
        {
            HoldNext = false;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _held = tcs;
            await tcs.Task;
        }

        var elements = new List<UIElementInfo>(MenuItems + ElementCount);
        for (int i = 0; i < MenuItems; i++)
        {
            elements.Add(new UIElementInfo(
                Id: 100 + i,
                Role: "AXMenuBarItem",
                Label: $"Menu{i}",
                Frame: new RectD(10 * i, 0, 10, 10),
                IsMenuBarItem: true));
        }
        for (int i = 0; i < ElementCount; i++)
        {
            int id = i + 1;
            string label = Labels.TryGetValue(id, out string? custom) ? custom : $"Button {id}";
            elements.Add(new UIElementInfo(
                Id: id,
                Role: "AXButton",
                Label: label,
                Frame: new RectD(20, 30 * i, 40, 20)));
        }

        return new ScreenObservation(
            appName: "TestApp",
            windowTitle: $"Window {n}",
            canvas: Canvas.Unknown,
            elements: elements,
            screenshotJpeg: includeScreenshot && ScreenRecordingAvailable ? new byte[] { 0xFF, 0xD8, 0xFF } : null,
            accessibilityAvailable: AccessibilityAvailable,
            screenRecordingAvailable: ScreenRecordingAvailable);
    }

    public void Release()
    {
        var tcs = _held;
        _held = null;
        tcs?.TrySetResult(true);
    }
}

public sealed class MockExecutor : IActionExecuting
{
    public IActionExecutorDelegate? Delegate { get; set; }
    public bool IsPaused { get; set; }
    /// <summary>Every action ever enqueued, in order.</summary>
    public List<AgentAction> Enqueued { get; } = new();
    /// <summary>Actions actually performed during DrainAsync().</summary>
    public List<AgentAction> Performed { get; } = new();
    public int CancelCount { get; private set; }
    private readonly Queue<AgentAction> _queue = new();
    public List<string> PendingFeedback { get; set; } = new();

    public void Enqueue(AgentAction action)
    {
        Enqueued.Add(action);
        _queue.Enqueue(action);
    }

    /// <summary>Runs the queue immediately (confirm asks the delegate; say reports to it).</summary>
    public async Task DrainAsync(CancellationToken ct = default)
    {
        _ = ct;
        while (_queue.Count > 0)
        {
            AgentAction action = _queue.Dequeue();
            Delegate?.ExecutorWillPerform(action, action.ShortDescription);
            switch (action)
            {
                case AgentAction.Confirm confirm:
                    bool approved = Delegate is not null && await Delegate.ExecutorNeedsConfirmationAsync(confirm.Question);
                    if (!approved)
                    {
                        _queue.Clear();
                        return;
                    }
                    break;
                case AgentAction.Say say:
                    Delegate?.ExecutorDidSay(say.Text);
                    break;
            }
            Performed.Add(action);
        }
    }

    public void CancelAll()
    {
        CancelCount++;
        _queue.Clear();
    }

    public IReadOnlyList<string> TakeFeedback()
    {
        var result = PendingFeedback.ToList();
        PendingFeedback.Clear();
        return result;
    }
}

public sealed class MockUI : IAgentUI
{
    public List<AgentPhase> Phases { get; } = new();
    public List<string?> Activities { get; } = new();
    public List<string> Said { get; } = new();
    public List<string> Errors { get; } = new();
    public List<TurnMetrics> Metrics { get; } = new();
    public List<string> Tasks { get; } = new();
    public List<string> Questions { get; } = new();
    public bool ConfirmAnswer { get; set; } = true;

    public void AgentPhaseChanged(AgentPhase phase) => Phases.Add(phase);
    public void AgentActivity(string? text) => Activities.Add(text);
    public void AgentSaid(string text) => Said.Add(text);
    public void AgentError(string text) => Errors.Add(text);

    public Task<bool> AgentConfirmAsync(string question)
    {
        Questions.Add(question);
        return Task.FromResult(ConfirmAnswer);
    }

    public void AgentMetrics(TurnMetrics metrics) => Metrics.Add(metrics);
    public void AgentTaskStarted(string instruction) => Tasks.Add(instruction);
}

public static class TestAsync
{
    /// <summary>
    /// Polls <paramref name="condition"/> while draining the active <see cref="SingleThreadSyncContext"/>
    /// (without returning an incomplete Task to <see cref="SingleThreadSyncContext.RunAsync"/>).
    /// </summary>
    public static Task WaitUntil(Func<bool> condition, string message = "condition", int timeoutMs = 5000) =>
        WaitUntilAsync(condition, message, timeoutMs);

    private static async Task WaitUntilAsync(Func<bool> condition, string message, int timeoutMs)
    {
        if (SynchronizationContext.Current is SingleThreadSyncContext syncCtx)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                syncCtx.DrainPending();
                if (condition())
                    return;
                if (sw.ElapsedMilliseconds > timeoutMs)
                {
                    AssertEx.Fail($"Timed out waiting for {message}");
                    return;
                }
                Thread.Sleep(2);
            }
        }

        var fallbackSw = Stopwatch.StartNew();
        while (!condition())
        {
            if (fallbackSw.ElapsedMilliseconds > timeoutMs)
            {
                AssertEx.Fail($"Timed out waiting for {message}");
                return;
            }
            await Task.Delay(2).ConfigureAwait(false);
        }
    }

    /// <summary>Lets queued sync-context work run (to check that something did *not* happen).</summary>
    public static async Task Settle(int milliseconds = 30)
    {
        if (SynchronizationContext.Current is SingleThreadSyncContext syncCtx)
        {
            syncCtx.DrainPending();
            if (milliseconds > 0)
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < milliseconds)
                {
                    Thread.Sleep(2);
                    syncCtx.DrainPending();
                }
            }
            return;
        }

        await Task.Delay(milliseconds).ConfigureAwait(false);
    }
}
