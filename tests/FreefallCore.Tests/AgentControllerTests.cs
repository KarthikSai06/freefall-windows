using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

public sealed class AgentControllerTests
{
    private MockSession _session = null!;
    private MockPerception _perception = null!;
    private MockExecutor _executor = null!;
    private MockUI _ui = null!;
    private AgentSettings _settings = null!;
    private AgentController _controller = null!;
    private List<AgentPhase> _phaseChanges = null!;

    private void Setup()
    {
        _session = new MockSession();
        _perception = new MockPerception();
        _executor = new MockExecutor();
        _ui = new MockUI();
        _settings = new AgentSettings
        {
            ScreenshotPolicy = ScreenshotPolicy.Auto,
            SettleDelayMs = 0,
            SparseElementThreshold = 5,
        };
        _phaseChanges = new List<AgentPhase>();
        _controller = new AgentController(_session, _perception, _executor, _ui, () => _settings);
        _controller.OnPhaseChange = phase => _phaseChanges.Add(phase);
    }

    private static AgentAction Click(int id) =>
        new AgentAction.Click(new Target.Element(id), MouseButton.Left, 1, Array.Empty<KeyModifier>());

    private async Task StartTask(string text = "open safari")
    {
        _controller.Submit(text, InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 1, "first message");
    }

    [Fact]
    public async Task StopReadingCommandsAtTheEndOfABatch()
    {
        Setup();
        await StartTask();
        _session.Reply("click #1\nlook\n", "click #2\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        _session.Reply("done\nclick #3\n");
        await TestAsync.WaitUntil(() => !_controller.Phase.IsBusy);
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
    }

    [Fact]
    public async Task FailedInputCannotReportDone()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n"));
        _controller.ExecutorDidFail(Click(1), "target disappeared");
        _session.Push(new ClaudeEvent.TextDelta("done\n"), new ClaudeEvent.Result(TestTurnResults.Ok));
        await TestAsync.WaitUntil(() => !_controller.Phase.IsBusy);
        AssertEx.True(_controller.Phase is AgentPhase.Error);
        AssertEx.Contains("target disappeared", _ui.Errors.Single());
    }

    // MARK: The loop

    [Fact]
    public async Task TestTaskSendsObservationAndInstruction()
    {
        Setup();
        AssertEx.False(_session.IsRunning);
        _controller.Submit("  open safari \n", InputSource.Typed);
        AssertEx.Equal<AgentPhase>(AgentPhase.StartingInstance, _controller.Phase);
        AssertEx.SequenceEqual(new[] { "open safari" }, _ui.Tasks);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 1);

        string first = _session.SentTexts[0];
        AssertEx.Contains("<screen", first);
        AssertEx.True(first.EndsWith("<user>open safari</user>", StringComparison.Ordinal));
        AssertEx.Null(_session.Sent[0].Image);
        AssertEx.SequenceEqual(new[] { false }, _perception.Calls);
        AssertEx.Equal<AgentPhase>(AgentPhase.ThinkingInstance, _controller.Phase);
        AssertEx.True(ReferenceEquals(_executor.Delegate, _controller));
        AssertEx.SequenceEqual(new AgentPhase[] { AgentPhase.StartingInstance, AgentPhase.ThinkingInstance }, _ui.Phases);
        AssertEx.SequenceEqual(_ui.Phases, _phaseChanges);
    }

    [Fact]
    public async Task TestEmptyInstructionIsIgnored()
    {
        Setup();
        _controller.Submit("   ", InputSource.Voice);
        await TestAsync.Settle();
        AssertEx.Equal(0, _session.Sent.Count);
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
    }

    [Fact]
    public async Task TestCommandsRunWhileStreamingThenContinuationThenDone()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #3\nlo"));
        AssertEx.SequenceEqual(new[] { Click(3) }, _executor.Enqueued, "the click runs before the turn ends");
        AssertEx.Equal<AgentPhase>(AgentPhase.ActingInstance, _controller.Phase);

        _session.Push(new ClaudeEvent.TextDelta("ok\n"));
        AssertEx.SequenceEqual(new[] { Click(3) }, _executor.Enqueued, "look is handled by the loop, not the executor");
        _session.Push(new ClaudeEvent.MessageStop(), new ClaudeEvent.Assistant("click #3\nlook\n", IsSynthetic: false));
        AssertEx.SequenceEqual(new[] { Click(3) }, _executor.Enqueued, "the assistant copy never runs again");

        _executor.PendingFeedback = new List<string> { "clicked #3 \"Safari\"" };
        _session.Push(new ClaudeEvent.Result(TestTurnResults.Ok));

        await TestAsync.WaitUntil(() => _session.Sent.Count == 2, "continuation");
        string continuation = _session.SentTexts[1];
        AssertEx.Contains("<screen", continuation);
        AssertEx.Contains("Window 2", continuation);
        AssertEx.Contains("- clicked #3 'Safari'", continuation);
        AssertEx.True(continuation.EndsWith("Continue the task. Reply with commands only.", StringComparison.Ordinal));
        AssertEx.Equal<AgentPhase>(AgentPhase.ThinkingInstance, _controller.Phase);
        AssertEx.SequenceEqual(new[] { Click(3) }, _executor.Performed);
        AssertEx.Equal(1, _ui.Metrics.Count);
        AssertEx.NotNull(_controller.LastMetrics?.FirstTokenMs);
        AssertEx.NotNull(_controller.LastMetrics?.FirstActionMs);
        AssertEx.NotNull(_controller.LastMetrics?.TurnMs);
        AssertEx.NotNull(_controller.LastMetrics?.PerceptionMs);

        _session.Reply("done");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance), "idle");
        AssertEx.Equal(2, _session.Sent.Count);
        AssertEx.True(_ui.Activities.Count > 0 && _ui.Activities[^1] is null);
        AssertEx.Equal(0, _ui.Errors.Count);
    }

    [Fact]
    public async Task TestFallbackToAssistantMessageWithoutPartialMessages()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.Assistant("click #1\ndone", IsSynthetic: false));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        _session.Push(new ClaudeEvent.Result(TestTurnResults.Ok));
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        AssertEx.Equal(1, _session.Sent.Count);
    }

    [Fact]
    public async Task TestFinalLineWithoutNewlineIsFlushedAtMessageStop()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\nclick #2"));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        _session.Push(new ClaudeEvent.MessageStop());
        AssertEx.SequenceEqual(new[] { Click(1), Click(2) }, _executor.Enqueued);
        _session.Push(new ClaudeEvent.Result(TestTurnResults.Ok));
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
    }

    [Fact]
    public async Task TestLineCutOffByTheOutputLimitDoesNotRun()
    {
        Setup();
        await StartTask();
        // An API model stopped at max_tokens mid-line: no messageStop, a result saying so.
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\nclick #1"));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        _session.Push(
            new ClaudeEvent.Assistant("click #1\nclick #1", IsSynthetic: false),
            new ClaudeEvent.Result(new TurnResult
            {
                IsError = false,
                Subtype = "success",
                Text = "click #1\nclick #1",
                TerminalReason = TurnResult.OutputLimitReason,
            }));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued, "the cut-off 'click #1' (of 'click #12') never runs");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2, "continuation");
        AssertEx.Contains("cut off at the output limit", _session.SentTexts[1]);
        AssertEx.Contains("'click #1' was not run", _session.SentTexts[1]);
    }

    [Fact]
    public async Task TestPartialLineOfAFailedTurnDoesNotRun()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("type \"hello wor"));
        _session.Push(new ClaudeEvent.Result(new TurnResult
        {
            IsError = true,
            Subtype = "error",
            Text = "The connection to MiniMax was lost. Try again.",
            TerminalReason = TurnResult.ModelAPIErrorReason,
        }));
        AssertEx.Equal(0, _executor.Enqueued.Count, "a half-received line never runs");
        AssertEx.SequenceEqual(new[] { "The connection to MiniMax was lost. Try again." }, _ui.Errors);
    }

    [Fact]
    public async Task TestAPIModelErrorsAreShownAsIsNotAsAClaudeSignInProblem()
    {
        Setup();
        await StartTask();
        const string message =
            "Groq rejected the request (400). Details: Please reduce the length of the messages: requested 140123 tokens; authorization header ok";
        _session.Push(
            new ClaudeEvent.Assistant(message, IsSynthetic: true),
            new ClaudeEvent.Result(new TurnResult
            {
                IsError = true,
                Subtype = "error",
                Text = message,
                TerminalReason = TurnResult.ModelAPIErrorReason,
            }));
        AssertEx.SequenceEqual(new[] { message }, _ui.Errors);
    }

    [Fact]
    public async Task TestProseOnlyReplyEndsTheTask()
    {
        Setup();
        await StartTask("where is the wifi menu?");
        _session.Reply("The Wi-Fi menu is at the top right of the screen.");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(
            new AgentAction[] { new AgentAction.Say("The Wi-Fi menu is at the top right of the screen.") },
            _executor.Enqueued);
        AssertEx.SequenceEqual(new[] { "The Wi-Fi menu is at the top right of the screen." }, _ui.Said);
        AssertEx.Equal(1, _session.Sent.Count);
    }

    [Fact]
    public async Task TestSayAndAnnotationsOnlyEndTheTask()
    {
        Setup();
        await StartTask("where is send?");
        _session.Reply("circle #4 \"Send\"\nsay \"It's here.\"\n");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.Equal(2, _executor.Enqueued.Count);
        AssertEx.Equal(1, _session.Sent.Count);
    }

    [Fact]
    public async Task TestInvalidOnlyReplyTriggersExactlyOneFormatReminder()
    {
        Setup();
        await StartTask();
        _session.Reply("click nowhere\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2, "format reminder");
        string reminder = _session.SentTexts[1];
        AssertEx.Contains("Your last reply could not be run", reminder);
        AssertEx.Contains("could not run 'click nowhere'", reminder);
        AssertEx.Contains("<screen", reminder);

        _session.Reply("click nowhere\n");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        await TestAsync.Settle();
        AssertEx.Equal(2, _session.Sent.Count);
        AssertEx.Equal("I couldn't turn the model's reply into commands, so I stopped.", _ui.Said.LastOrDefault());
    }

    [Fact]
    public async Task TestInvalidLinesAlongsideActionsGoToFeedback()
    {
        Setup();
        await StartTask();
        _session.Reply("click #2\nkey cmd+bogus\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.Contains("could not run 'key cmd+bogus'", _session.SentTexts[1]);
        AssertEx.Contains("Continue the task", _session.SentTexts[1]);
    }

    [Fact]
    public async Task TestMaxStepsPausesTheTask()
    {
        Setup();
        _settings = _settings with { MaxStepsPerTask = 2 };
        await StartTask();
        _session.Reply("click #1\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        _session.Reply("click #1\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 3);
        _session.Reply("click #1\n");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        await TestAsync.Settle();
        AssertEx.Equal(3, _session.Sent.Count);
        AssertEx.Equal("I paused after 2 steps. Say \"keep going\" to continue.", _ui.Said.LastOrDefault());

        // "keep going" is a new task in the same conversation.
        _controller.Submit("keep going", InputSource.Voice);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 4);
        AssertEx.True(_session.SentTexts[3].EndsWith("<user>keep going</user>", StringComparison.Ordinal));
        AssertEx.Equal(0, _session.Restarts);
    }

    [Fact]
    public async Task TestSettleDelayAfterUIActions()
    {
        Setup();
        _settings = _settings with { SettleDelayMs = 150 };
        await StartTask();
        _session.Reply("click #1\n");
        await TestAsync.Settle(40);
        AssertEx.Equal(1, _session.Sent.Count, "still settling");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
    }

    // MARK: Steering and stopping

    [Fact]
    public async Task TestSteeringMidTurn()
    {
        Setup();
        await StartTask("open safari");
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n"));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        int cancelsBefore = _executor.CancelCount;

        _controller.Submit("actually open notes", InputSource.Voice);
        AssertEx.Equal(1, _session.Interrupts);
        AssertEx.True(_executor.CancelCount > cancelsBefore);
        AssertEx.Equal<AgentPhase>(AgentPhase.ThinkingInstance, _controller.Phase);
        AssertEx.SequenceEqual(new[] { "open safari" }, _ui.Tasks, "a steer is not a new task");

        // Stale output of the interrupted turn is ignored.
        _session.Push(new ClaudeEvent.TextDelta("click #2\n"), new ClaudeEvent.MessageStop());
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        await TestAsync.Settle();
        AssertEx.Equal(1, _session.Sent.Count, "the steer waits for the interrupted turn's result");

        _session.Push(new ClaudeEvent.Result(TestTurnResults.Interrupted));
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2, "steer message");
        AssertEx.Contains("New instruction while you were working", _session.SentTexts[1]);
        AssertEx.True(_session.SentTexts[1].EndsWith("<user>actually open notes</user>", StringComparison.Ordinal));
        AssertEx.Contains("<screen", _session.SentTexts[1]);
        AssertEx.Equal(0, _ui.Errors.Count, "the interrupted result is not an error");

        _session.Reply("click #5\ndone");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { Click(1), Click(5) }, _executor.Enqueued);
    }

    [Fact]
    public async Task TestTwoSteersBeforeTheResultAreCombined()
    {
        Setup();
        await StartTask("a");
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n"));
        _controller.Submit("b", InputSource.Typed);
        _controller.Submit("c", InputSource.Typed);
        AssertEx.Equal(1, _session.Interrupts);
        _session.Push(new ClaudeEvent.Result(TestTurnResults.Interrupted));
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.True(_session.SentTexts[1].EndsWith("<user>b; c</user>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TestSteerTimeoutSendsWithoutResult()
    {
        Setup();
        _controller.SteerResultTimeout = TimeSpan.FromMilliseconds(80);
        await StartTask("a");
        _session.Push(new ClaudeEvent.MessageStart());
        _controller.Submit("b", InputSource.Typed);
        await TestAsync.Settle(20);
        AssertEx.Equal(1, _session.Sent.Count);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2, "steer after timeout");
        AssertEx.True(_session.SentTexts[1].EndsWith("<user>b</user>", StringComparison.Ordinal));

        // The late result of the interrupted turn is still consumed, then the steer turn is live.
        _session.Push(new ClaudeEvent.TextDelta("click #9\n"), new ClaudeEvent.Result(TestTurnResults.Interrupted));
        AssertEx.Equal(0, _executor.Enqueued.Count);
        _session.Reply("click #4\ndone");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { Click(4) }, _executor.Enqueued);
    }

    [Fact]
    public async Task TestSteerBetweenTurnsAbandonsContinuationAndSendsNow()
    {
        Setup();
        await StartTask("a");
        _perception.HoldNext = true;
        _session.Reply("click #1\n");
        await TestAsync.WaitUntil(() => _perception.IsHolding, "continuation observing");

        _controller.Submit("b", InputSource.Typed);
        AssertEx.Equal(0, _session.Interrupts, "no turn is running");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        _perception.Release();
        await TestAsync.Settle();
        AssertEx.Equal(2, _session.Sent.Count, "the abandoned continuation is never sent");
        AssertEx.Contains("New instruction while you were working", _session.SentTexts[1]);
        AssertEx.True(_session.SentTexts[1].EndsWith("<user>b</user>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TestSteerBeforeFirstMessageFoldsIntoTask()
    {
        Setup();
        _perception.HoldNext = true;
        _controller.Submit("open safari", InputSource.Typed);
        await TestAsync.WaitUntil(() => _perception.IsHolding);
        _controller.Submit("no, chrome", InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 1);
        _perception.Release();
        await TestAsync.Settle();
        AssertEx.Equal(1, _session.Sent.Count);
        AssertEx.True(_session.SentTexts[0].EndsWith("<user>open safari; no, chrome</user>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TestStopIgnoresTheRestOfTheTurn()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n"));
        _controller.Stop();
        AssertEx.Equal(1, _session.Interrupts);
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
        AssertEx.True(_ui.Activities.Count > 0 && _ui.Activities[^1] is null);

        _session.Push(
            new ClaudeEvent.TextDelta("click #2\n"),
            new ClaudeEvent.MessageStop(),
            new ClaudeEvent.Result(TestTurnResults.Interrupted));
        await TestAsync.Settle();
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        AssertEx.Equal(1, _session.Sent.Count);
        AssertEx.Equal(0, _ui.Errors.Count);

        _controller.Submit("next", InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        _session.Reply("click #3\ndone");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { Click(1), Click(3) }, _executor.Enqueued);
    }

    [Fact]
    public async Task TestNewTaskBeforeInterruptedResultArrives()
    {
        Setup();
        await StartTask("a");
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n"));
        _controller.Stop();
        _controller.Submit("b", InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);

        // The old turn is still finishing: its output must not leak into task b.
        _session.Push(new ClaudeEvent.TextDelta("click #9\n"), new ClaudeEvent.Result(TestTurnResults.Interrupted));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        _session.Reply("click #4\ndone");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { Click(1), Click(4) }, _executor.Enqueued);
    }

    [Fact]
    public void TestStopWhileIdleDoesNotInterrupt()
    {
        Setup();
        _controller.Stop();
        AssertEx.Equal(0, _session.Interrupts);
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
    }

    // MARK: Confirmation

    [Fact]
    public async Task TestConfirmDeclinedStopsTheTask()
    {
        Setup();
        _ui.ConfirmAnswer = false;
        await StartTask("email sam");
        _session.Reply("confirm \"Send the email to Sam?\"\nclick #9\n");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { "Send the email to Sam?" }, _ui.Questions);
        AssertEx.Equal("Okay, I stopped there.", _ui.Said.LastOrDefault());
        AssertEx.False(_executor.Performed.Contains(Click(9)));
        await TestAsync.Settle();
        AssertEx.Equal(1, _session.Sent.Count);
        AssertEx.True(_ui.Phases.Contains(AgentPhase.ConfirmingInstance));
    }

    [Fact]
    public async Task TestConfirmDeclinedWhileStreamingIgnoresLaterCommands()
    {
        Setup();
        _ui.ConfirmAnswer = false;
        await StartTask("email sam");
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("confirm \"Send?\"\n"));

        // Drive the executor as a real one would while the model is still writing.
        Task drainTask = _executor.DrainAsync();
        await TestAsync.WaitUntil(() => drainTask.IsCompleted, "executor drain");
        await drainTask;

        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
        AssertEx.Equal(1, _session.Interrupts);
        _session.Push(new ClaudeEvent.TextDelta("click #9\n"), new ClaudeEvent.Result(TestTurnResults.Interrupted));
        AssertEx.False(_executor.Enqueued.Contains(Click(9)));
        AssertEx.Equal(0, _ui.Errors.Count);
    }

    [Fact]
    public async Task TestConfirmApprovedContinues()
    {
        Setup();
        _ui.ConfirmAnswer = true;
        await StartTask("email sam");
        _session.Reply("confirm \"Send?\"\nclick #9\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.True(_executor.Performed.Contains(Click(9)));
        AssertEx.Equal<AgentPhase>(AgentPhase.ThinkingInstance, _controller.Phase);
    }

    [Fact]
    public async Task TestRiskyClickWithoutConfirmAsksFirst()
    {
        Setup();
        _perception.Labels = new Dictionary<int, string> { [9] = "Send" };
        _ui.ConfirmAnswer = false;
        await StartTask("email sam");
        _session.Reply("click #9\n");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(
            new AgentAction[] { new AgentAction.Confirm("Click “Send” in TestApp?"), Click(9) },
            _executor.Enqueued);
        AssertEx.SequenceEqual(new[] { "Click “Send” in TestApp?" }, _ui.Questions);
        AssertEx.False(_executor.Performed.Contains(Click(9)));
        AssertEx.Equal("Okay, I stopped there.", _ui.Said.LastOrDefault());
    }

    [Fact]
    public async Task TestModelsOwnConfirmIsNotAskedTwice()
    {
        Setup();
        _perception.Labels = new Dictionary<int, string> { [9] = "Send" };
        await StartTask("email sam");
        _session.Reply("confirm \"Send the email to Sam?\"\nsay \"Sending\"\nclick #9\nclick #9\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.SequenceEqual(
            new[] { "Send the email to Sam?", "Click “Send” in TestApp?" },
            _ui.Questions,
            "a confirm covers the next risky command only");
        AssertEx.Equal(2, _executor.Performed.Count(a => Equals(a, Click(9))));
    }

    // MARK: Errors

    [Fact]
    public async Task TestAuthErrorFromRealCLIOutput()
    {
        Setup();
        await StartTask();
        foreach (string line in new[] { ClaudeStreamDecoderTests.SyntheticLine, ClaudeStreamDecoderTests.AuthErrorResultLine })
        {
            _session.Push(AssertEx.NotNull(ClaudeStreamDecoder.Decode(line)));
        }
        AssertEx.SequenceEqual(
            new[] { "Codex CLI rejected its sign-in. Open a terminal, run codex, and sign in again." },
            _ui.Errors);
        var err = AssertEx.NotNull(_controller.Phase as AgentPhase.Error, "expected .error");
        AssertEx.Contains("sign in again", err.Message);
        AssertEx.Equal(0, _executor.Enqueued.Count, "synthetic messages are never executed");
    }

    [Fact]
    public async Task TestGenericErrorResult()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.Result(new TurnResult
        {
            IsError = true,
            Subtype = "error_during_execution",
            Text = "Overloaded",
        }));
        AssertEx.SequenceEqual(new[] { "Overloaded" }, _ui.Errors);
        AssertEx.Equal<AgentPhase>(new AgentPhase.Error("Overloaded"), _controller.Phase);

        // The next submit is a fresh task.
        _controller.Submit("again", InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.SequenceEqual(new[] { "open safari", "again" }, _ui.Tasks);
    }

    [Fact]
    public async Task TestCLINoticeWithoutModelOutputIsAnError()
    {
        Setup();
        await StartTask();
        _session.Push(
            new ClaudeEvent.Assistant("API Error: 529 overloaded", IsSynthetic: true),
            new ClaudeEvent.Result(TestTurnResults.Ok));
        AssertEx.SequenceEqual(new[] { "API Error: 529 overloaded" }, _ui.Errors);
        AssertEx.Equal<AgentPhase>(new AgentPhase.Error("API Error: 529 overloaded"), _controller.Phase);
    }

    [Fact]
    public void TestExecutorFailureShowsActivity()
    {
        Setup();
        _controller.ExecutorDidFail(Click(4), "element not found");
        AssertEx.Equal("Couldn't click #4: element not found", _ui.Activities.LastOrDefault());
        _controller.ExecutorWillPerform(Click(4), "Click #4");
        AssertEx.Equal("Click #4", _ui.Activities.LastOrDefault());
    }

    [Fact]
    public async Task TestLongConversationRestartsBeforeTheNextTask()
    {
        Setup();
        for (int i = 0; i <= AgentController.MaxConversationTurns; i++)
        {
            _controller.Submit($"question {i}", InputSource.Typed);
            await TestAsync.WaitUntil(() => _session.Sent.Count == i + 1);
            _session.Reply("say \"answer\"");
            await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        }
        AssertEx.Equal(0, _session.Restarts);
        _controller.Submit("one more", InputSource.Typed);
        AssertEx.Equal(1, _session.Restarts);
        await TestAsync.WaitUntil(() => _session.Sent.Count == AgentController.MaxConversationTurns + 2);
    }

    [Fact]
    public async Task TestLargeConversationStartsFreshBeforeTheNextTask()
    {
        Setup();
        await StartTask();
        var usage = new TurnResult
        {
            IsError = false,
            Subtype = "success",
            InputTokens = 40,
            OutputTokens = 200,
            CacheReadTokens = 45_000,
            CacheCreationTokens = 6_000,
        };
        _session.Reply(usage, "say \"hi\"");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.Equal(0, _session.Restarts);

        _controller.Submit("next", InputSource.Typed);
        AssertEx.Equal(1, _session.Restarts, "over the token budget after a single turn");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
    }

    [Fact]
    public async Task TestKeepGoingAfterTheStepLimitKeepsTheConversation()
    {
        Setup();
        _settings = _settings with { MaxStepsPerTask = 0 };
        var big = new TurnResult { IsError = false, Subtype = "success", CacheReadTokens = 80_000 };
        await StartTask();
        _session.Reply(big, "click #1\n");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.Equal("I paused after 0 steps. Say \"keep going\" to continue.", _ui.Said.LastOrDefault());

        _controller.Submit("keep going", InputSource.Typed);
        AssertEx.Equal(0, _session.Restarts, "keep going needs the history");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);

        _session.Reply(big, "say \"ok\"");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        _controller.Submit("something else", InputSource.Typed);
        AssertEx.Equal(1, _session.Restarts);
    }

    [Fact]
    public async Task TestCLINotFound()
    {
        Setup();
        _session.StartError = ClaudeSessionException.CliNotFound();
        int lookups = 0;
        _controller.LocateCliAsync = async _ =>
        {
            await Task.Delay(10);
            lookups++;
            return false;
        };

        _controller.Submit("open safari", InputSource.Typed);
        AssertEx.Equal<AgentPhase>(AgentPhase.StartingInstance, _controller.Phase, "a lookup runs in the background first");
        AssertEx.Equal(0, _ui.Errors.Count);

        const string expected = "Codex CLI (codex) not found. Choose a provider in Settings.";
        await TestAsync.WaitUntil(() => _ui.Errors.Count > 0);
        AssertEx.SequenceEqual(new[] { expected }, _ui.Errors);
        AssertEx.Equal<AgentPhase>(new AgentPhase.Error(expected), _controller.Phase);
        AssertEx.Equal(1, lookups);
        await TestAsync.Settle();
        AssertEx.Equal(0, _session.Sent.Count);
    }

    [Fact]
    public async Task TestCLIFoundByTheBackgroundLookupStartsTheTask()
    {
        Setup();
        _session.StartError = ClaudeSessionException.CliNotFound();
        _controller.LocateCliAsync = async _ =>
        {
            await Task.Delay(30);
            _session.StartError = null; // The lookup filled the cache: the next launch works.
            return true;
        };

        _controller.Submit("open safari", InputSource.Typed);
        _controller.Submit("in a private window", InputSource.Typed); // Folds into the waiting first message.
        AssertEx.Equal<AgentPhase>(AgentPhase.StartingInstance, _controller.Phase);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 1);
        AssertEx.True(_session.SentTexts[0].EndsWith("<user>open safari; in a private window</user>", StringComparison.Ordinal));
        AssertEx.Equal(1, _session.Starts);
        await TestAsync.Settle();
        AssertEx.Equal(1, _session.Sent.Count);
        AssertEx.Equal(0, _ui.Errors.Count);
    }

    [Fact]
    public async Task TestPrewarmLooksForTheCLIInTheBackground()
    {
        Setup();
        _session.StartError = ClaudeSessionException.CliNotFound();
        int lookups = 0;
        _controller.LocateCliAsync = async _ =>
        {
            await Task.Delay(10);
            lookups++;
            _session.StartError = null;
            return true;
        };

        _controller.Prewarm();
        _controller.Prewarm(); // One lookup at a time.
        AssertEx.False(_session.IsRunning);
        await TestAsync.WaitUntil(() => _session.IsRunning);
        AssertEx.Equal(1, lookups);
        AssertEx.Equal(1, _session.Starts);
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
    }

    [Fact]
    public async Task TestSessionTerminationWhileBusy()
    {
        Setup();
        await StartTask();
        _session.IsRunning = false;
        _session.TerminationHandler?.Invoke("Error: boom");
        var err = AssertEx.NotNull(_controller.Phase as AgentPhase.Error, "expected .error");
        AssertEx.True(err.Message.StartsWith("Codex CLI stopped unexpectedly.", StringComparison.Ordinal));
        AssertEx.Contains("Error: boom", err.Message);
        AssertEx.Equal(1, _ui.Errors.Count);

        _controller.Submit("retry", InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.Equal(2, _session.Starts, "the next submit relaunches the CLI");
    }

    [Fact]
    public void TestSessionTerminationWhileIdleIsSilent()
    {
        Setup();
        _session.TerminationHandler?.Invoke("bye");
        AssertEx.Equal(0, _ui.Errors.Count);
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
    }

    // MARK: Takeover

    [Fact]
    public async Task TestUserTakeOverDropsStaleCommandsAndResumesFromAFreshLook()
    {
        Setup();
        await StartTask();
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n"));
        AssertEx.Equal<AgentPhase>(AgentPhase.ActingInstance, _controller.Phase);
        int cancelsBefore = _executor.CancelCount;

        _controller.UserTookOver();
        AssertEx.True(_executor.IsPaused);
        AssertEx.Equal<AgentPhase>(AgentPhase.PausedInstance, _controller.Phase);
        AssertEx.True(_executor.CancelCount > cancelsBefore, "queued commands were planned for the old screen");
        AssertEx.Equal(1, _session.Interrupts);

        // The rest of the interrupted turn is ignored.
        _session.Push(
            new ClaudeEvent.TextDelta("type \"Hi Sam\\n\"\n"),
            new ClaudeEvent.MessageStop(),
            new ClaudeEvent.Result(TestTurnResults.Interrupted));
        AssertEx.SequenceEqual(new[] { Click(1) }, _executor.Enqueued);
        AssertEx.Equal<AgentPhase>(AgentPhase.PausedInstance, _controller.Phase);
        await TestAsync.Settle();
        AssertEx.Equal(1, _session.Sent.Count, "nothing is sent while the user is in control");

        _controller.UserResumed();
        AssertEx.False(_executor.IsPaused);
        AssertEx.Equal<AgentPhase>(AgentPhase.ThinkingInstance, _controller.Phase);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2, "continuation after resume");
        string resumed = _session.SentTexts[1];
        AssertEx.Contains("Window 2", resumed);
        AssertEx.Contains("The user took over the mouse and keyboard", resumed);
        AssertEx.True(resumed.EndsWith("Continue the task. Reply with commands only.", StringComparison.Ordinal));

        _session.Reply("click #3\ndone");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { Click(1), Click(3) }, _executor.Enqueued);
    }

    [Fact]
    public async Task TestTakeoverBetweenTurnsAbandonsTheContinuation()
    {
        Setup();
        await StartTask();
        _perception.HoldNext = true;
        _session.Reply("click #1\n");
        await TestAsync.WaitUntil(() => _perception.IsHolding, "continuation observing");
        _controller.UserTookOver();
        _perception.Release();
        await TestAsync.Settle();
        AssertEx.Equal(1, _session.Sent.Count, "the continuation planned before the takeover is dropped");

        _controller.UserResumed();
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.Contains("The user took over the mouse and keyboard", _session.SentTexts[1]);
    }

    [Fact]
    public async Task TestTakeoverBeforeTheFirstMessageSendsTheTaskOnResume()
    {
        Setup();
        _perception.HoldNext = true;
        _controller.Submit("open safari", InputSource.Typed);
        await TestAsync.WaitUntil(() => _perception.IsHolding);
        _controller.UserTookOver();
        _perception.Release();
        await TestAsync.Settle();
        AssertEx.Equal(0, _session.Sent.Count);

        _controller.UserResumed();
        await TestAsync.WaitUntil(() => _session.Sent.Count == 1);
        AssertEx.True(_session.SentTexts[0].EndsWith("<user>open safari</user>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TestSteerWhilePausedEndsThePause()
    {
        Setup();
        await StartTask("a");
        _session.Push(new ClaudeEvent.MessageStart(), new ClaudeEvent.TextDelta("click #1\n"));
        _controller.UserTookOver();
        _session.Push(new ClaudeEvent.Result(TestTurnResults.Interrupted));
        _controller.Submit("b", InputSource.Typed);
        AssertEx.False(_executor.IsPaused);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.True(_session.SentTexts[1].EndsWith("<user>b</user>", StringComparison.Ordinal));

        _controller.UserResumed(); // Late idle notification: nothing more to do.
        await TestAsync.Settle();
        AssertEx.Equal(2, _session.Sent.Count);
    }

    [Fact]
    public void TestTakeoverIgnoredWhenIdle()
    {
        Setup();
        _controller.UserTookOver();
        AssertEx.False(_executor.IsPaused);
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
        _controller.UserResumed();
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);
    }

    // MARK: Screenshots

    [Fact]
    public async Task AntigravityAutoSendsFreshImagesForVisualRequestsAndRetests()
    {
        Setup();
        _settings = _settings with { Model = "agy/model" };
        await StartTask("What is in this picture?");
        AssertEx.NotNull(_session.Sent[0].Image);
        AssertEx.Contains("Current screenshot attached", _session.SentTexts[0]);
        _session.Reply("look\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.Null(_session.Sent[1].Image);
        AssertEx.Contains("available on request", _session.SentTexts[1]);
        _session.Reply("look screenshot\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 3);
        AssertEx.NotNull(_session.Sent[2].Image);
        AssertEx.SequenceEqual(new[] { true, false, true }, _perception.Calls);
        _session.Reply("done\n");
        await TestAsync.WaitUntil(() => !_controller.Phase.IsBusy);
        _controller.Submit("What do you see on my screen?", InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 4);
        AssertEx.NotNull(_session.Sent[3].Image);
    }

    [Fact]
    public async Task GeminiIncludesAPictureForAnExplicitRequestWithManyVisibleControls()
    {
        Setup();
        _settings = _settings with { Model = "gemini/gemini-flash-latest" };
        await StartTask("Read the digits in this image. Do not click anything.");
        AssertEx.SequenceEqual(new[] { true }, _perception.Calls);
        AssertEx.NotNull(_session.Sent[0].Image);
    }

    [Fact]
    public async Task AntigravityNeverWinsEvenWhenBothUserAndModelAsk()
    {
        Setup();
        _settings = _settings with { Model = "agy", ScreenshotPolicy = ScreenshotPolicy.Never };
        await StartTask("Take a screenshot");
        _session.Reply("look screenshot\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.True(_session.Sent.All(t => t.Image is null));
        AssertEx.True(_session.SentTexts.All(t => t.Contains("Screenshots disabled")));
        AssertEx.False(AgentController.RequestsVisualContext("Do not take a screenshot"));
        AssertEx.False(AgentController.RequestsVisualContext("Open the Pictures folder"));
    }

    [Fact]
    public async Task AntigravityDisablingCaptureDuringObservationDropsTheImage()
    {
        Setup();
        _settings = _settings with { Model = "agy" };
        _perception.HoldNext = true;
        _controller.Submit("Take a screenshot", InputSource.Typed);
        await TestAsync.WaitUntil(() => _perception.IsHolding);
        _settings = _settings with { ScreenshotPolicy = ScreenshotPolicy.Never };
        _perception.Release();
        await TestAsync.WaitUntil(() => _session.Sent.Count == 1);
        AssertEx.Null(_session.Sent[0].Image);
        AssertEx.Contains("Screenshots disabled", _session.SentTexts[0]);
    }

    [Fact]
    public async Task AntigravityReportsFailedCaptureWithoutReusingAnOldFrame()
    {
        Setup();
        _settings = _settings with { Model = "agy" };
        _perception.ScreenRecordingAvailable = false;
        await StartTask("Take a screen shot");
        AssertEx.SequenceEqual(new[] { true, true }, _perception.Calls);
        AssertEx.Null(_session.Sent[0].Image);
        AssertEx.Contains("Windows capture failed", _session.SentTexts[0]);
    }

    [Fact]
    public async Task TestScreenshotPolicyAlways()
    {
        Setup();
        _settings = _settings with { ScreenshotPolicy = ScreenshotPolicy.Always };
        await StartTask();
        AssertEx.SequenceEqual(new[] { true }, _perception.Calls);
        AssertEx.NotNull(_session.Sent[0].Image);
    }

    [Fact]
    public async Task TestScreenshotPolicyNever()
    {
        Setup();
        _settings = _settings with { ScreenshotPolicy = ScreenshotPolicy.Never };
        _perception.ElementCount = 0;
        await StartTask();
        AssertEx.SequenceEqual(new[] { false }, _perception.Calls);
        AssertEx.Null(_session.Sent[0].Image);

        _session.Reply("look screenshot\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.SequenceEqual(new[] { false, false }, _perception.Calls);
        AssertEx.Null(_session.Sent[1].Image);
    }

    [Fact]
    public async Task TestAutoAddsScreenshotForSparseElementLists()
    {
        Setup();
        _perception.ElementCount = 2;
        _perception.MenuItems = 8; // Menu bar items don't count.
        await StartTask();
        AssertEx.SequenceEqual(new[] { false, true }, _perception.Calls);
        AssertEx.NotNull(_session.Sent[0].Image);
        AssertEx.Contains("screenshot: attached", _session.SentTexts[0]);
    }

    [Fact]
    public async Task TestAutoAddsScreenshotWithoutAccessibility()
    {
        Setup();
        _perception.AccessibilityAvailable = false;
        await StartTask();
        AssertEx.SequenceEqual(new[] { false, true }, _perception.Calls);
        AssertEx.NotNull(_session.Sent[0].Image);
    }

    [Fact]
    public async Task TestAutoSkipsScreenshotWithoutScreenRecording()
    {
        Setup();
        _perception.ElementCount = 0;
        _perception.ScreenRecordingAvailable = false;
        await StartTask();
        AssertEx.SequenceEqual(new[] { false }, _perception.Calls, "no point asking for a screenshot that can't be taken");
    }

    [Fact]
    public async Task TestAutoTakesScreenshotWhenTheModelAsks()
    {
        Setup();
        await StartTask();
        AssertEx.SequenceEqual(new[] { false }, _perception.Calls);
        AssertEx.Null(_session.Sent[0].Image);

        _session.Reply("look screenshot\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        AssertEx.SequenceEqual(new[] { false, true }, _perception.Calls, "asked up front, no second observation");
        AssertEx.NotNull(_session.Sent[1].Image);

        _session.Reply("look\n");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 3);
        AssertEx.Null(_session.Sent[2].Image);
    }

    [Fact]
    public async Task TestPerceptionCanDecideOnTheScreenshotInOnePass()
    {
        Setup();
        var onePass = new OnePassPerception();
        var session = new MockSession();
        var controller = new AgentController(session, onePass, new MockExecutor(), new MockUI(), () => _settings);
        controller.Submit("play", InputSource.Typed);
        await TestAsync.WaitUntil(() => session.Sent.Count == 1);
        AssertEx.Equal(1, onePass.OnePassCalls);
        AssertEx.Equal(0, onePass.PlainCalls, "no second observation");
        AssertEx.NotNull(session.Sent[0].Image);
        GC.KeepAlive(controller);
    }

    [Fact]
    public void TestScreenshotDecisionTable()
    {
        var richElements = Enumerable.Range(0, 10)
            .Select(i => new UIElementInfo(i, "AXButton", Label: "", Frame: RectD.Empty))
            .ToList();
        var rich = new ScreenObservation("A", canvas: Canvas.Unknown, elements: richElements);
        var sparse = new ScreenObservation("A", canvas: Canvas.Unknown);
        var noAX = new ScreenObservation("A", canvas: Canvas.Unknown, elements: richElements, accessibilityAvailable: false);

        static bool Decide(ScreenshotPolicy policy, bool asked, ScreenObservation obs) =>
            AgentController.NeedsScreenshot(policy, modelAsked: asked, observation: obs, sparseThreshold: 5);

        AssertEx.True(Decide(ScreenshotPolicy.Always, false, rich));
        AssertEx.False(Decide(ScreenshotPolicy.Never, true, sparse));
        AssertEx.False(Decide(ScreenshotPolicy.Auto, false, rich));
        AssertEx.True(Decide(ScreenshotPolicy.Auto, true, rich));
        AssertEx.True(Decide(ScreenshotPolicy.Auto, false, sparse));
        AssertEx.True(Decide(ScreenshotPolicy.Auto, false, noAX));
        AssertEx.True(AgentController.ScreenshotUpFront(ScreenshotPolicy.Auto, modelAsked: true));
        AssertEx.False(AgentController.ScreenshotUpFront(ScreenshotPolicy.Auto, modelAsked: false));
    }

    // MARK: Session lifecycle

    [Fact]
    public void TestPrewarmStartsTheSession()
    {
        Setup();
        _controller.Prewarm();
        AssertEx.True(_session.IsRunning);
        AssertEx.Equal(1, _session.Starts);
        _controller.Prewarm();
        AssertEx.Equal(1, _session.Starts);
    }

    [Fact]
    public async Task TestNewConversationRestarts()
    {
        Setup();
        await StartTask();
        _controller.NewConversation();
        AssertEx.Equal(1, _session.Restarts);
        AssertEx.Equal(1, _session.Interrupts);
        AssertEx.Equal<AgentPhase>(AgentPhase.IdleInstance, _controller.Phase);

        // Counters were reset: the next turn's output is accepted right away.
        _controller.Submit("next", InputSource.Typed);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
        _session.Reply("click #2\ndone");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.SequenceEqual(new[] { Click(2) }, _executor.Enqueued);
    }

    [Fact]
    public void TestSettingsChangedRestartsOnlyForLaunchSettings()
    {
        Setup();
        _controller.Prewarm();
        _settings = _settings with { ScreenshotPolicy = ScreenshotPolicy.Always };
        _controller.SettingsChanged();
        AssertEx.Equal(0, _session.Restarts, "screenshot policy doesn't need a new process");

        _settings = _settings with { Model = "sonnet" };
        _controller.SettingsChanged();
        AssertEx.Equal(1, _session.Restarts);
    }

    [Fact]
    public async Task TestModelPickedJustBeforeSubmittingIsUsed()
    {
        Setup();
        _controller.Prewarm();
        _settings = _settings with { Model = "opus" }; // The debounced SettingsChanged() hasn't arrived yet.
        _controller.Submit("open safari", InputSource.Typed);
        AssertEx.Equal(1, _session.Restarts, "the prewarmed process runs the old model");
        await TestAsync.WaitUntil(() => _session.Sent.Count == 1);
        _controller.SettingsChanged(); // The late notification has nothing left to do.
        AssertEx.Equal(1, _session.Restarts);
    }

    [Fact]
    public async Task TestSettingsChangedWhileBusyRestartsBeforeNextTask()
    {
        Setup();
        await StartTask();
        _settings = _settings with { Model = "opus" };
        _controller.SettingsChanged();
        AssertEx.Equal(0, _session.Restarts);
        _session.Reply("done");
        await TestAsync.WaitUntil(() => Equals(_controller.Phase, AgentPhase.IdleInstance));
        AssertEx.Equal(0, _session.Restarts);

        _controller.Submit("next", InputSource.Typed);
        AssertEx.Equal(1, _session.Restarts);
        await TestAsync.WaitUntil(() => _session.Sent.Count == 2);
    }

    /// <summary>A perception layer that decides on the screenshot within one observation.</summary>
    private sealed class OnePassPerception : IPerceiving
    {
        public int OnePassCalls { get; private set; }
        public int PlainCalls { get; private set; }

        public Task<ScreenObservation> ObserveAsync(bool includeScreenshot, CancellationToken ct = default)
        {
            _ = ct;
            PlainCalls++;
            return Task.FromResult(new ScreenObservation(
                appName: "Game",
                canvas: Canvas.Unknown,
                screenshotJpeg: includeScreenshot ? new byte[] { 0xFF } : null));
        }

        public Task<ScreenObservation> ObserveAsync(Func<ScreenObservation, bool> needsScreenshot, CancellationToken ct = default)
        {
            _ = ct;
            OnePassCalls++;
            var observation = new ScreenObservation(appName: "Game", canvas: Canvas.Unknown);
            if (needsScreenshot(observation))
                observation.ScreenshotJpeg = new byte[] { 0xFF, 0xD8 };
            return Task.FromResult(observation);
        }
    }
}
