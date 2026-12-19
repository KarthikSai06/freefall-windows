using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore;

/// <summary>
/// The agent loop: observe the screen -> send it to the model -> run each streamed command the moment
/// its line arrives -> observe again, until the model writes `done` (or answers, or the user stops it).
/// </summary>
public sealed class AgentController : IActionExecutorDelegate
{
    public static readonly TimeSpan StaleConversationInterval = TimeSpan.FromMinutes(15);
    public const int MaxConversationTurns = 20;
    public const int MaxConversationTokens = 50_000;
    public const int HardConversationTokens = 150_000;

    public const string TakeoverFeedback =
        "The user took over the mouse and keyboard: your commands that hadn't run yet were dropped, " +
        "and the screen may have changed. Check it before you continue.";

    private enum OutgoingKind { Task, Steer, Continuation, FormatReminder }

    private sealed record Outgoing(
        OutgoingKind Kind,
        IReadOnlyList<string>? ExtraFeedback = null,
        IReadOnlyList<string>? Problems = null);

    private sealed class TurnState
    {
        public long SentTimestamp;
        public int? PerceptionMs;
        public int? FirstTokenMs;
        public int? FirstActionMs;
        public bool DeltasInMessage;
        public bool SawDone;
        public bool SawLook;
        public bool WantScreenshot;
        public bool SawUIAction;
        public bool HadValidOutput;
        public string? ExecutionError;
        public List<string> Invalid = new();
        public string? SyntheticText;
        public bool ConfirmCoversNext;
        public string? OpenedApp;
    }

    private readonly IClaudeSessioning _session;
    private readonly IPerceiving _perception;
    private readonly IActionExecuting _executor;
    private readonly IAgentUI _ui;
    private readonly Func<AgentSettings> _settings;
    private readonly SynchronizationContext? _syncContext;

    private AgentPhase _phase = AgentPhase.IdleInstance;
    public AgentPhase Phase
    {
        get => _phase;
        private set
        {
            if (Equals(_phase, value)) return;
            _phase = value;
            _ui.AgentPhaseChanged(value);
            OnPhaseChange?.Invoke(value);
        }
    }

    public Action<AgentPhase>? OnPhaseChange { get; set; }
    public TurnMetrics? LastMetrics { get; private set; }

    public TimeSpan SteerResultTimeout { get; set; } = TimeSpan.FromMilliseconds(1500);
    public Func<AgentSettings, Task<bool>> LocateCliAsync { get; set; } = async s =>
        AntigravityCLI.IsAntigravityModel(s.Model) ? await AntigravityCLI.ResolveAsync(s.AntigravityPath) is not null :
        CodexCLI.IsCodexModel(s.Model) && await CodexCLI.ResolveAsync(s.CodexPath) is not null;

    // Task state
    private int _generation;
    private int _stepCount;
    private int _formatRetries;
    private string? _unsentTaskInstruction;
    private string? _pendingSteer;
    private bool _steerAwaitsInterruptedResult;
    private CancellationTokenSource? _steerTimeoutCts;
    private AgentPhase? _phaseBeforeConfirm;
    private bool _resolvingCli;
    private bool _taskAwaitsCli;
    private ScreenObservation? _screenForGate;

    // CLI turn bookkeeping
    private int _outstandingTurns;
    private int _ignoredTurns;
    private bool TurnInFlight => _outstandingTurns > _ignoredTurns;
    private bool AcceptingStream => _outstandingTurns > 0 && _ignoredTurns == 0;

    private readonly StreamingActionParser _parser = new();
    private TurnState _turn = new();

    // Conversation state
    private int _conversationTurns;
    private int _contextTokens;
    private bool _lastTaskHitStepLimit;
    private DateTimeOffset? _lastActivity;
    private bool _needsRestart;
    private AgentSettings? _launchSettings;

    public AgentController(
        IClaudeSessioning session,
        IPerceiving perception,
        IActionExecuting executor,
        IAgentUI ui,
        Func<AgentSettings> settings)
    {
        _session = session;
        _perception = perception;
        _executor = executor;
        _ui = ui;
        _settings = settings;
        _syncContext = SynchronizationContext.Current;

        _executor.Delegate = this;
        _session.EventHandler = evt => PostToActor(() => Handle(evt));
        _session.TerminationHandler = tail => PostToActor(() => SessionTerminated(tail));
    }

    private void PostToActor(Action action)
    {
        if (_syncContext is not null && SynchronizationContext.Current != _syncContext)
        {
            _syncContext.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }

    public void Prewarm()
    {
        if (_session.IsRunning) return;
        try
        {
            StartPrewarmed();
        }
        catch (ClaudeSessionException ex) when (ex.Kind == ClaudeSessionErrorKind.CliNotFound)
        {
            ResolveCliInBackground();
        }
        catch
        {
            // Prewarm failure is non-fatal
        }
    }

    private void StartPrewarmed()
    {
        _session.Start();
        ResetConversation();
        _launchSettings = _settings();
        _needsRestart = false;
    }

    public void Submit(string instruction, InputSource source)
    {
        _ = source;
        string text = instruction.Trim();
        if (text.Length == 0) return;
        if (Phase.IsBusy)
            Steer(text);
        else
            StartTask(text);
    }

    public void Stop()
    {
        _generation++;
        _executor.CancelAll();
        _executor.IsPaused = false;
        ClearSteer();
        _unsentTaskInstruction = null;
        _taskAwaitsCli = false;
        _phaseBeforeConfirm = null;
        if (TurnInFlight)
        {
            _ignoredTurns++;
            _session.Interrupt();
        }
        Phase = AgentPhase.IdleInstance;
        _ui.AgentActivity(null);
    }

    public void NewConversation()
    {
        Stop();
        try
        {
            _session.Restart(config: null);
            _launchSettings = _settings();
        }
        catch
        {
            _session.Shutdown();
            _launchSettings = null;
        }
        ResetConversation();
        _needsRestart = false;
    }

    public void UserTookOver()
    {
        if (!Phase.IsBusy || Phase is AgentPhase.Paused or AgentPhase.Confirming)
            return;
        _generation++;
        _executor.CancelAll();
        _executor.IsPaused = true;
        if (TurnInFlight)
        {
            _ignoredTurns++;
            _session.Interrupt();
        }
        _steerAwaitsInterruptedResult = false;
        _steerTimeoutCts?.Cancel();
        _steerTimeoutCts?.Dispose();
        _steerTimeoutCts = null;
        Phase = AgentPhase.PausedInstance;
    }

    public void UserResumed()
    {
        if (Phase is not AgentPhase.Paused) return;
        _executor.IsPaused = false;
        if (_taskAwaitsCli)
        {
            Phase = AgentPhase.StartingInstance;
            return;
        }
        int gen = _generation;
        Outgoing outgoing;
        if (_unsentTaskInstruction is not null)
            outgoing = new Outgoing(OutgoingKind.Task);
        else if (_pendingSteer is not null)
            outgoing = new Outgoing(OutgoingKind.Steer);
        else
            outgoing = new Outgoing(OutgoingKind.Continuation, ExtraFeedback: new[] { TakeoverFeedback });

        Phase = _session.IsRunning ? AgentPhase.ThinkingInstance : AgentPhase.StartingInstance;
        _ = ObserveAndSendAsync(outgoing, wantScreenshot: false, generation: gen);
    }

    public void SettingsChanged()
    {
        var current = _settings();
        if (_launchSettings is not null && SameLaunchSettings(_launchSettings, current))
        {
            _needsRestart = false;
            return;
        }
        if (Phase.IsBusy)
        {
            _needsRestart = true;
            return;
        }
        _needsRestart = false;
        if (!_session.IsRunning) return;
        try
        {
            _session.Restart(config: null);
            _launchSettings = current;
        }
        catch
        {
            _session.Shutdown();
            _launchSettings = null;
        }
        ResetConversation();
    }

    // IActionExecutorDelegate
    public void ExecutorWillPerform(AgentAction action, string description) => _ui.AgentActivity(description);

    public void ExecutorDidFail(AgentAction action, string error)
    {
        string what = action.ShortDescription;
        string lowerFirst = what.Length > 0 ? char.ToLowerInvariant(what[0]) + what[1..] : what;
        _turn.ExecutionError = $"Couldn't {lowerFirst}: {error}";
        _ui.AgentActivity(_turn.ExecutionError);
    }

    public async Task<bool> ExecutorNeedsConfirmationAsync(string message)
    {
        int gen = _generation;
        if (Phase is not AgentPhase.Confirming) _phaseBeforeConfirm = Phase;
        Phase = AgentPhase.ConfirmingInstance;
        bool approved = await _ui.AgentConfirmAsync(message);
        if (gen != _generation) return false;
        var restored = _phaseBeforeConfirm ?? AgentPhase.ActingInstance;
        _phaseBeforeConfirm = null;
        if (!approved)
        {
            Stop();
            _ui.AgentSaid("Okay, I stopped there.");
            return false;
        }
        Phase = restored;
        return true;
    }

    public void ExecutorDidSay(string text) => _ui.AgentSaid(text);

    private void StartTask(string instruction)
    {
        _generation++;
        int gen = _generation;
        _stepCount = 0;
        _formatRetries = 0;
        ClearSteer();
        _phaseBeforeConfirm = null;
        _taskAwaitsCli = false;
        _executor.IsPaused = false;
        _unsentTaskInstruction = instruction;
        _ui.AgentTaskStarted(instruction);

        Phase = _session.IsRunning ? AgentPhase.ThinkingInstance : AgentPhase.StartingInstance;
        try
        {
            LaunchForTask(_settings());
        }
        catch (ClaudeSessionException ex) when (ex.Kind == ClaudeSessionErrorKind.CliNotFound)
        {
            _taskAwaitsCli = true;
            ResolveCliInBackground();
            return;
        }
        catch (Exception ex)
        {
            EndTaskWithError(ex.Message);
            return;
        }

        if (TurnInFlight)
        {
            _ignoredTurns = _outstandingTurns;
            _session.Interrupt();
        }
        _ = ObserveAndSendAsync(new Outgoing(OutgoingKind.Task), wantScreenshot: false, generation: gen);
    }

    private void LaunchForTask(AgentSettings current)
    {
        bool wasRunning = _session.IsRunning;
        bool stale = _lastActivity.HasValue && (DateTimeOffset.UtcNow - _lastActivity.Value) > StaleConversationInterval;
        bool launchedDifferently = _launchSettings is not null && !SameLaunchSettings(_launchSettings, current);
        if (wasRunning && (_needsRestart || stale || launchedDifferently || ConversationIsTooLong))
        {
            _session.Restart(config: null);
            ResetConversation();
        }
        else
        {
            if (!wasRunning) ResetConversation();
            _session.Start();
        }
        _needsRestart = false;
        _launchSettings = current;
        _lastTaskHitStepLimit = false;
    }

    private bool ConversationIsTooLong =>
        _lastTaskHitStepLimit
            ? _contextTokens > HardConversationTokens
            : (_conversationTurns > MaxConversationTurns || _contextTokens > MaxConversationTokens);

    private async void ResolveCliInBackground()
    {
        if (_resolvingCli) return;
        _resolvingCli = true;
        var current = _settings();
        bool found = false;
        try
        {
            found = await LocateCliAsync(current);
        }
        catch
        {
            found = false;
        }
        _resolvingCli = false;
        CliResolved(found);
    }

    private void CliResolved(bool found)
    {
        if (!_taskAwaitsCli)
        {
            if (!found || Phase.IsBusy || _session.IsRunning) return;
            try { StartPrewarmed(); } catch { }
            return;
        }

        _taskAwaitsCli = false;
        if (!Phase.IsBusy || _unsentTaskInstruction is null) return;
        try
        {
            if (!found) throw ClaudeSessionException.CliNotFound(AntigravityCLI.IsAntigravityModel(_settings().Model)
                ? "Antigravity CLI (agy) not found. Check its path in Settings."
                : "Codex CLI (codex) not found. Choose a provider in Settings.");
            LaunchForTask(_settings());
        }
        catch (Exception ex)
        {
            EndTaskWithError(ex.Message);
            return;
        }

        if (Phase is AgentPhase.Paused) return;
        int gen = _generation;
        _ = ObserveAndSendAsync(new Outgoing(OutgoingKind.Task), wantScreenshot: false, generation: gen);
    }

    private void Steer(string instruction)
    {
        _executor.CancelAll();
        if (Phase is AgentPhase.Paused) _executor.IsPaused = false;
        _phaseBeforeConfirm = null;
        _generation++;
        int gen = _generation;
        _stepCount = 0;
        _formatRetries = 0;

        if (_unsentTaskInstruction is not null)
        {
            _unsentTaskInstruction = $"{_unsentTaskInstruction}; {instruction}";
            if (_taskAwaitsCli)
            {
                Phase = AgentPhase.StartingInstance;
            }
            else
            {
                Phase = AgentPhase.ThinkingInstance;
                _ = ObserveAndSendAsync(new Outgoing(OutgoingKind.Task), wantScreenshot: false, generation: gen);
            }
            return;
        }

        Phase = AgentPhase.ThinkingInstance;
        _pendingSteer = _pendingSteer is not null ? $"{_pendingSteer}; {instruction}" : instruction;
        if (TurnInFlight)
        {
            _ignoredTurns++;
            _session.Interrupt();
            _steerAwaitsInterruptedResult = true;
            ScheduleSteerTimeout();
        }
        else if (!_steerAwaitsInterruptedResult)
        {
            _ = ObserveAndSendAsync(new Outgoing(OutgoingKind.Steer), wantScreenshot: false, generation: gen);
        }
    }

    private async void ScheduleSteerTimeout()
    {
        if (_steerTimeoutCts is not null) return;
        var cts = new CancellationTokenSource();
        _steerTimeoutCts = cts;
        try
        {
            await Task.Delay(SteerResultTimeout, cts.Token);
            if (cts.IsCancellationRequested) return;
            _steerTimeoutCts = null;
            cts.Dispose();
            if (_steerAwaitsInterruptedResult)
            {
                SendPendingSteer();
            }
        }
        catch (OperationCanceledException)
        {
            cts.Dispose();
        }
    }

    private void SendPendingSteer()
    {
        _steerAwaitsInterruptedResult = false;
        _steerTimeoutCts?.Cancel();
        _steerTimeoutCts?.Dispose();
        _steerTimeoutCts = null;
        if (_pendingSteer is null) return;
        int gen = _generation;
        _ = ObserveAndSendAsync(new Outgoing(OutgoingKind.Steer), wantScreenshot: false, generation: gen);
    }

    private void ClearSteer()
    {
        _pendingSteer = null;
        _steerAwaitsInterruptedResult = false;
        _steerTimeoutCts?.Cancel();
        _steerTimeoutCts?.Dispose();
        _steerTimeoutCts = null;
    }

    private async Task ObserveAndSendAsync(Outgoing outgoing, bool wantScreenshot, int generation)
    {
        try
        {
            var current = _settings();
            long started = Stopwatch.GetTimestamp();
            bool reportVision = AntigravityCLI.IsAntigravityModel(current.Model)
                || current.Model.StartsWith("gemini/", StringComparison.Ordinal);
            string? instruction = outgoing.Kind switch
            {
                OutgoingKind.Task => _unsentTaskInstruction,
                OutgoingKind.Steer => _pendingSteer,
                _ => null
            };
            if (reportVision && current.ScreenshotPolicy == ScreenshotPolicy.Auto && RequestsVisualContext(instruction))
                wantScreenshot = true;
            bool upFront = ScreenshotUpFront(current.ScreenshotPolicy, wantScreenshot);
            ScreenObservation observation;
            if (upFront || current.ScreenshotPolicy == ScreenshotPolicy.Never)
            {
                observation = await _perception.ObserveAsync(upFront);
            }
            else
            {
                var policy = current.ScreenshotPolicy;
                int threshold = current.SparseElementThreshold;
                observation = await _perception.ObserveAsync(candidate =>
                    NeedsScreenshot(policy, modelAsked: false, candidate, threshold));
            }
            if (generation != _generation) return;
            // A monitor switch can invalidate the frame during capture. Retry a requested frame
            // once, with fresh control coordinates, while this turn is still active and allowed.
            if (reportVision && upFront && observation.ScreenshotJpeg is not { Length: > 0 })
            {
                await Task.Delay(100);
                if (generation != _generation) return;
                if (_settings().ScreenshotPolicy != ScreenshotPolicy.Never)
                    observation = await _perception.ObserveAsync(true);
                if (generation != _generation) return;
            }
            // Never also applies if the user disabled screenshots while capture was running.
            bool disabled = current.ScreenshotPolicy == ScreenshotPolicy.Never || _settings().ScreenshotPolicy == ScreenshotPolicy.Never;
            if (disabled) observation.ScreenshotJpeg = null;

            string vision = "";
            if (reportVision)
            {
                vision = disabled ? "Screenshots disabled in Freefall Settings. Use screen text only."
                    : observation.ScreenshotJpeg is { Length: > 0 } ? "Current screenshot attached. Use this image only."
                    : upFront || !observation.ScreenRecordingAvailable ? "Windows capture failed. Use screen text only for this turn."
                    : "Screenshot available on request. If you need to see the display, reply with only `look screenshot`.";
            }
            int perceptionMs = ElapsedMsSince(started);
            Send(outgoing, observation, perceptionMs, vision);
        }
        catch (Exception ex)
        {
            if (generation == _generation)
                EndTaskWithError($"Could not read the desktop. {ex.Message}");
        }
    }

    // Only match the user's current instruction. Screen text and previous turns cannot trigger capture.
    internal static bool RequestsVisualContext(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return false;
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        if (Regex.IsMatch(instruction,
            @"\b(text[ -]only|(no|never|without|don['’]?t|do not|disable|stop|avoid) ([\w-]+ ){0,4}(screen[ -]?(shots?|captures?)|images?|pictures?|photos?))\b", flags))
            return false;
        return Regex.IsMatch(instruction,
            @"\b(screen[ -]?(shots?|captures?)|what (can |do )you see|what('?s| is) on (my |the |this )?screen|" +
            @"(what does|what is|see|look at|show|describe|inspect|read|check|analy[sz]e|identify|explain|in|on) (this |that |the |my |your |current |a )*(image|picture|photo|screen|display|diagram|chart)s?)\b", flags);
    }

    private void Send(Outgoing outgoing, ScreenObservation observation, int perceptionMs, string vision)
    {
        string text;
        switch (outgoing.Kind)
        {
            case OutgoingKind.Task:
            {
                if (_unsentTaskInstruction is null) return;
                string screen = ObservationFormatter.Format(observation, _executor.TakeFeedback());
                text = TurnMessage.Task(_unsentTaskInstruction, screen);
                break;
            }
            case OutgoingKind.Steer:
            {
                if (_pendingSteer is null) return;
                string screen = ObservationFormatter.Format(observation, _executor.TakeFeedback());
                text = TurnMessage.Steer(_pendingSteer, screen);
                break;
            }
            case OutgoingKind.Continuation:
            {
                var fb = new List<string>(_executor.TakeFeedback());
                if (outgoing.ExtraFeedback is not null) fb.AddRange(outgoing.ExtraFeedback);
                string screen = ObservationFormatter.Format(observation, fb);
                text = TurnMessage.Continuation(screen);
                break;
            }
            case OutgoingKind.FormatReminder:
            {
                string screen = ObservationFormatter.Format(observation, _executor.TakeFeedback());
                text = TurnMessage.FormatReminder(screen, outgoing.Problems ?? Array.Empty<string>());
                break;
            }
            default:
                return;
        }

        try
        {
            if (vision.Length != 0) text = $"[Freefall vision] {vision}\n" + text;
            _session.Send(text, observation.ScreenshotJpeg, priority: null);
        }
        catch (Exception ex)
        {
            EndTaskWithError(ex.Message);
            return;
        }

        _screenForGate = observation.CloneWithoutScreenshot();

        if (outgoing.Kind == OutgoingKind.Task) _unsentTaskInstruction = null;
        else if (outgoing.Kind == OutgoingKind.Steer) _pendingSteer = null;

        _parser.Reset();
        _turn = new TurnState
        {
            SentTimestamp = Stopwatch.GetTimestamp(),
            PerceptionMs = perceptionMs
        };
        _outstandingTurns++;
        _conversationTurns++;
        _lastActivity = DateTimeOffset.UtcNow;
        SetWorkingPhase(AgentPhase.ThinkingInstance);
    }

    public static bool ScreenshotUpFront(ScreenshotPolicy policy, bool modelAsked) => policy switch
    {
        ScreenshotPolicy.Always => true,
        ScreenshotPolicy.Never => false,
        ScreenshotPolicy.Auto => modelAsked,
        _ => false
    };

    public static bool NeedsScreenshot(ScreenshotPolicy policy, bool modelAsked, ScreenObservation observation, int sparseThreshold) => policy switch
    {
        ScreenshotPolicy.Always => true,
        ScreenshotPolicy.Never => false,
        ScreenshotPolicy.Auto => modelAsked || !observation.AccessibilityAvailable ||
                                 NonMenuBarCount(observation) < sparseThreshold,
        _ => false
    };

    private static int NonMenuBarCount(ScreenObservation observation)
    {
        int count = 0;
        foreach (var el in observation.Elements)
        {
            if (!el.IsMenuBarItem) count++;
        }
        return count;
    }

    private void Handle(ClaudeEvent evt)
    {
        switch (evt)
        {
            case ClaudeEvent.MessageStart:
                if (!AcceptingStream) return;
                _parser.Reset();
                _turn.DeltasInMessage = false;
                break;

            case ClaudeEvent.TextDelta td:
                if (!AcceptingStream) return;
                _turn.DeltasInMessage = true;
                NoteFirstToken();
                Process(_parser.Feed(td.Text));
                break;

            case ClaudeEvent.MessageStop:
                if (!AcceptingStream) return;
                Process(_parser.Finish());
                break;

            case ClaudeEvent.Assistant a:
                if (!AcceptingStream) return;
                if (a.IsSynthetic)
                {
                    _turn.SyntheticText = a.Text;
                }
                else if (!_turn.DeltasInMessage && !string.IsNullOrEmpty(a.Text))
                {
                    NoteFirstToken();
                    Process(_parser.Feed(a.Text));
                    Process(_parser.Finish());
                }
                break;

            case ClaudeEvent.Result r:
                HandleResult(r.TurnResult);
                break;
        }
    }

    private void NoteFirstToken()
    {
        _turn.FirstTokenMs ??= ElapsedMsSince(_turn.SentTimestamp);
    }

    private void Process(IReadOnlyList<ParseResult> results)
    {
        foreach (var result in results)
        {
            if (!AcceptingStream || _turn.SawDone || _turn.SawLook) return;
            switch (result)
            {
                case ParseResult.Action { Value: AgentAction.Done }:
                    _turn.HadValidOutput = true;
                    _turn.SawDone = true;
                    break;

                case ParseResult.Action { Value: AgentAction.Look look }:
                    _turn.HadValidOutput = true;
                    _turn.SawLook = true;
                    _turn.WantScreenshot = _turn.WantScreenshot || look.Screenshot;
                    break;

                case ParseResult.Action a:
                    Enqueue(a.Value);
                    break;

                case ParseResult.Prose p:
                    Enqueue(new AgentAction.Say(p.Text));
                    break;

                case ParseResult.Invalid inv:
                    _turn.Invalid.Add($"could not run '{inv.Line}': {inv.Reason}");
                    break;
            }
        }
    }

    private void Enqueue(AgentAction action)
    {
        _turn.HadValidOutput = true;
        if (action.TouchesUI) _turn.SawUIAction = true;
        _turn.FirstActionMs ??= ElapsedMsSince(_turn.SentTimestamp);

        if (!_turn.ConfirmCoversNext &&
            RiskGate.Question(action, _screenForGate, _turn.OpenedApp) is { } question)
        {
            _executor.Enqueue(new AgentAction.Confirm(question));
        }

        switch (action)
        {
            case AgentAction.Confirm:
                _turn.ConfirmCoversNext = true;
                break;
            case AgentAction.Open o:
                _turn.OpenedApp = o.Target;
                _turn.ConfirmCoversNext = false;
                break;
            default:
                if (action.TouchesUI) _turn.ConfirmCoversNext = false;
                break;
        }

        _executor.Enqueue(action);
        SetWorkingPhase(AgentPhase.ActingInstance);
    }

    private async void HandleResult(TurnResult result)
    {
        if (_outstandingTurns <= 0) return;
        _lastActivity = DateTimeOffset.UtcNow;
        if (result.ConversationTokens is > 0 and int tokens)
            _contextTokens = tokens;

        if (_ignoredTurns > 0)
        {
            _outstandingTurns--;
            _ignoredTurns--;
            if (_ignoredTurns == 0 && _steerAwaitsInterruptedResult)
                SendPendingSteer();
            return;
        }

        if (result.TerminalReason == TurnResult.OutputLimitReason)
        {
            string cutOff = _parser.Pending.Trim();
            _parser.Reset();
            if (cutOff.Length > 0)
                _turn.Invalid.Add($"your reply was cut off at the output limit, so its last line '{cutOff}' was not run; keep replies short");
        }
        else if (result.IsError)
        {
            _parser.Reset();
        }
        else
        {
            Process(_parser.Finish());
        }

        _outstandingTurns--;
        var finished = _turn;
        int gen = _generation;

        bool onlyCliNotice = !string.IsNullOrWhiteSpace(finished.SyntheticText) &&
                             !finished.HadValidOutput &&
                             finished.Invalid.Count == 0;
        if (result.IsError || onlyCliNotice)
        {
            FailTurn(result, finished.SyntheticText);
            return;
        }

        var metrics = new TurnMetrics(
            FirstTokenMs: finished.FirstTokenMs,
            FirstActionMs: finished.FirstActionMs,
            TurnMs: ElapsedMsSince(finished.SentTimestamp),
            PerceptionMs: finished.PerceptionMs);
        LastMetrics = metrics;
        _ui.AgentMetrics(metrics);

        try { await _executor.DrainAsync(); }
        catch (Exception ex)
        {
            if (gen == _generation) EndTaskWithError(ex.Message);
            return;
        }
        TurnDrained(finished, gen);
    }

    private async void TurnDrained(TurnState finished, int gen)
    {
        if (gen != _generation) return;
        if (finished.ExecutionError is { } failure)
        {
            EndTaskWithError(failure);
            return;
        }
        if (finished.SawDone)
        {
            FinishTask();
            return;
        }

        bool onlyInvalid = finished.Invalid.Count > 0 && !finished.HadValidOutput;
        if (!(finished.SawUIAction || finished.SawLook || (onlyInvalid && _formatRetries < 1)))
        {
            if (onlyInvalid)
                _ui.AgentSaid("I couldn't turn the model's reply into commands, so I stopped.");
            FinishTask();
            return;
        }

        var current = _settings();
        if (_stepCount >= current.MaxStepsPerTask)
        {
            _ui.AgentSaid($"I paused after {_stepCount} steps. Say \"keep going\" to continue.");
            _lastTaskHitStepLimit = true;
            FinishTask();
            return;
        }

        _stepCount++;
        Outgoing outgoing;
        if (onlyInvalid)
        {
            _formatRetries++;
            outgoing = new Outgoing(OutgoingKind.FormatReminder, Problems: finished.Invalid);
        }
        else
        {
            outgoing = new Outgoing(OutgoingKind.Continuation, ExtraFeedback: finished.Invalid);
        }

        int settleMs = finished.SawUIAction ? Math.Max(0, current.SettleDelayMs) : 0;
        if (settleMs > 0)
        {
            await Task.Delay(settleMs);
            if (gen != _generation) return;
        }
        await ObserveAndSendAsync(outgoing, finished.WantScreenshot, gen);
    }

    private void FinishTask()
    {
        _executor.IsPaused = false;
        Phase = AgentPhase.IdleInstance;
        _ui.AgentActivity(null);
    }

    private void FailTurn(TurnResult result, string? syntheticText)
    {
        string synthetic = (syntheticText ?? "").Trim();
        if (result.TerminalReason == TurnResult.ModelAPIErrorReason)
        {
            string text = (result.Text ?? "").Trim();
            string msg = text.Length > 0 ? text : (synthetic.Length > 0 ? synthetic : "The model returned an error");
            EndTaskWithError(msg);
            return;
        }

        string lowered = synthetic.ToLowerInvariant();
        bool isAuth = result.LooksLikeAuthError ||
                      lowered.Contains("login", StringComparison.Ordinal) ||
                      lowered.Contains("log in", StringComparison.Ordinal) ||
                      lowered.Contains("auth", StringComparison.Ordinal);

        string? apiKeyText = null;
        if ((result.Text ?? "").Contains("api key", StringComparison.OrdinalIgnoreCase))
            apiKeyText = result.Text;
        else if (synthetic.Contains("api key", StringComparison.OrdinalIgnoreCase))
            apiKeyText = synthetic;

        var model = (_launchSettings ?? _settings()).Model;
        bool isAgy = AntigravityCLI.IsAntigravityModel(model);
        bool isCodex = CodexCLI.IsCodexModel(model);
        string cliDisplayName = isAgy ? "Antigravity CLI" : isCodex ? "Codex CLI" : "The model";

        string message;
        if (isAuth && !string.IsNullOrWhiteSpace(apiKeyText))
        {
            message = apiKeyText.Trim();
        }
        else if (isAuth)
        {
            message = isAgy ? "Run agy login in a terminal, then re-check Antigravity in Settings." : isCodex
                ? "Codex CLI rejected its sign-in. Open a terminal, run codex, and sign in again."
                : "The provider rejected authentication. Check your API key in Settings.";
        }
        else if (!string.IsNullOrWhiteSpace(result.Text))
        {
            message = result.Text.Trim();
        }
        else if (synthetic.Length > 0)
        {
            message = synthetic;
        }
        else
        {
            message = $"{cliDisplayName} returned an error";
        }

        EndTaskWithError(message);
    }

    private void EndTaskWithError(string message)
    {
        _generation++;
        _executor.CancelAll();
        _executor.IsPaused = false;
        ClearSteer();
        _unsentTaskInstruction = null;
        _taskAwaitsCli = false;
        _phaseBeforeConfirm = null;
        _ui.AgentError(message);
        Phase = new AgentPhase.Error(message);
        _ui.AgentActivity(null);
    }

    private void SessionTerminated(string? stderrTail)
    {
        ResetConversation();
        _launchSettings = null;
        if (!Phase.IsBusy) return;
        var model = (_launchSettings ?? _settings()).Model;
        bool isAgy = AntigravityCLI.IsAntigravityModel(model);
        bool isCodex = CodexCLI.IsCodexModel(model);
        string message = isAgy ? "Antigravity CLI stopped unexpectedly." : isCodex ? "Codex CLI stopped unexpectedly." : "The model session stopped unexpectedly.";
        string tail = (stderrTail ?? "").Trim();
        if (tail.Length > 0)
        {
            if (tail.Length > 400) tail = tail[^400..];
            message += " " + tail;
        }
        EndTaskWithError(message);
    }

    private void ResetConversation()
    {
        _conversationTurns = 0;
        _contextTokens = 0;
        _lastTaskHitStepLimit = false;
        _lastActivity = null;
        _outstandingTurns = 0;
        _ignoredTurns = 0;
    }

    private void SetWorkingPhase(AgentPhase newPhase)
    {
        if (Phase is AgentPhase.Paused) return;
        if (Phase is AgentPhase.Confirming)
        {
            _phaseBeforeConfirm = newPhase;
            return;
        }
        Phase = newPhase;
    }

    public static bool SameLaunchSettings(AgentSettings a, AgentSettings b) =>
        a.Model == b.Model &&
        a.Effort == b.Effort &&
        a.CustomInstructions == b.CustomInstructions &&
        a.ClaudePath == b.ClaudePath &&
        a.AntigravityPath == b.AntigravityPath &&
        a.CodexPath == b.CodexPath;

    private static int ElapsedMsSince(long startTimestamp)
    {
        if (startTimestamp == 0) return 0;
        return (int)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
    }
}
