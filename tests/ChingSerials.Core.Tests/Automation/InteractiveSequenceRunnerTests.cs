using System.Diagnostics;
using System.Text;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class InteractiveSequenceRunnerTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static DataFrame Rx(string text, long seq = 1) =>
        new(seq, DateTimeOffset.UtcNow, FrameDirection.Rx, Utf8(text));

    private static DataFrame Tx(string text, long seq = 1) =>
        new(seq, DateTimeOffset.UtcNow, FrameDirection.Tx, Utf8(text));

    private static DataFrame DataLossMarker(long seq = 1) =>
        new(seq, DateTimeOffset.UtcNow, FrameDirection.Marker, Utf8("marker:data_loss:128"));

    private static SequenceStep Step(
        string id,
        string payload = "AT",
        string? expect = null,
        int timeoutMs = 500,
        int delayAfterMs = 0,
        SequenceFailurePolicy onFailure = SequenceFailurePolicy.Stop,
        int maxRetries = 0,
        int retryDelayMs = 0,
        bool isEnabled = true,
        AutoReplyMatchMode matchMode = AutoReplyMatchMode.Contains,
        string? pattern = null) =>
        new(
            Id: id,
            Name: id,
            Payload: payload,
            Format: PayloadFormat.Text,
            LineEnding: LineEndingKind.None,
            Expectation: expect is null
                ? null
                : new SequenceStepExpectation(pattern ?? expect, matchMode, TimeoutMs: timeoutMs),
            DelayAfterMs: delayAfterMs,
            OnFailure: onFailure,
            MaxRetries: maxRetries,
            RetryDelayMs: retryDelayMs,
            IsEnabled: isEnabled);

    private static SequenceDefinition Sequence(
        string id,
        params SequenceStep[] steps) =>
        new(id, id, steps, LoopCount: 1, LoopIntervalMs: 10);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("Timed out waiting for condition.");
    }

    private static bool HasLiveState(InteractiveSequenceRunner runner, SequenceStepState state) =>
        runner.Status.StepResults.Any(result => result.State == state);

    [Fact]
    public async Task StepNext_SynchronousLoopbackEcho_Passes()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);
        session.SendHandler = _ =>
        {
            // Echo arrives inside SendAsync: the gate must already be armed.
            runner.OnFrame(Rx("OK"));
            return Task.CompletedTask;
        };

        await runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK")))
            .WaitAsync(TimeSpan.FromSeconds(5));

        var result = Assert.Single(runner.Status.StepResults);
        Assert.Equal(SequenceStepState.Passed, result.State);
        Assert.Equal(1, runner.Status.PassedCount);
        Assert.Equal(SequenceRunMode.Idle, runner.Status.Mode);
        Assert.Equal("AT", Assert.Single(session.Sent).RawInput);
    }

    [Fact]
    public async Task StepNext_SplitChunkResponse_MatchesRollingWindow()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);
        session.SendHandler = _ =>
        {
            runner.OnFrame(Rx("RE", 1));
            runner.OnFrame(Rx("ADY>", 2));
            return Task.CompletedTask;
        };

        await runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "READY>")))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SequenceStepState.Passed, Assert.Single(runner.Status.StepResults).State);
    }

    [Fact]
    public async Task StepNext_StaleGenerationFrames_AreDiscarded()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var secondDequeue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMatcher = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runner.MatcherTestHook = async _ =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                secondDequeue.TrySetResult();
                await releaseMatcher.Task;
            }
        };

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.SendHandler = _ =>
        {
            runner.OnFrame(Rx("OK", 1));
            runner.OnFrame(Rx("STALE-A", 2));
            runner.OnFrame(Rx("STALE-B", 3));
            sent.TrySetResult();
            return Task.CompletedTask;
        };

        var first = runner.StepNextAsync(session, Sequence("a", Step("s1", expect: "OK")));
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SequenceStepState.Passed, runner.Status.StepResults.Single(r => r.StepId == "s1").State);

        // The matcher is now parked on a generation-1 frame; step 2 must not echo.
        await secondDequeue.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.SendHandler = _ => Task.CompletedTask;

        var second = runner.StepNextAsync(session, Sequence("b", Step("s2", expect: "STALE-A")));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));
        releaseMatcher.TrySetResult();
        clock.Advance(TimeSpan.FromMilliseconds(600));
        await second.WaitAsync(TimeSpan.FromSeconds(5));

        var latest = runner.Status.StepResults.Single(result => result.StepId == "s2");
        Assert.Equal(SequenceStepState.FailedTimeout, latest.State);
        Assert.Equal(1, runner.Status.FailedCount);
    }

    [Fact]
    public async Task QueuedReply_PassesDespiteSubsequentOverflow()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var entered = BlockFirstMatcherItem(runner, out var release);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.SendHandler = _ =>
        {
            runner.OnFrame(Rx("OK", 1));
            for (var i = 2; i < 20_000; i++)
            {
                runner.OnFrame(Rx("NOISE", i));
            }

            sent.TrySetResult();
            return Task.CompletedTask;
        };

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK")));
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(step.IsCompleted);

        release.TrySetResult();
        await step.WaitAsync(TimeSpan.FromSeconds(5));

        var result = Assert.Single(runner.Status.StepResults);
        Assert.Equal(SequenceStepState.Passed, result.State);
        Assert.Equal(0, runner.Status.FailedCount);
    }

    [Fact]
    public async Task ReplyQueued_WhenTimeoutFiresDuringMatching_StillPasses()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var entered = BlockFirstMatcherItem(runner, out var release);
        session.SendHandler = _ =>
        {
            runner.OnFrame(Rx("OK"));
            return Task.CompletedTask;
        };

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK", timeoutMs: 100)));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));

        // The control thread only flags the timeout and enqueues a marker.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await Task.Delay(30);

        release.TrySetResult();
        await step.WaitAsync(TimeSpan.FromSeconds(5));

        var result = Assert.Single(runner.Status.StepResults);
        Assert.Equal(SequenceStepState.Passed, result.State);
    }

    [Fact]
    public async Task ReplyQueued_WhenTimeoutFiresDuringInFlightRegex_StillPasses()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        // A catastrophic first alternative keeps the matcher busy until the 100 ms regex timeout;
        // the second alternative still matches the queued reply.
        const string pattern = "^(a+)+$|OK";
        session.SendHandler = _ =>
        {
            runner.OnFrame(Rx("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaX", 1));
            runner.OnFrame(Rx("OK", 2));
            return Task.CompletedTask;
        };

        var step = runner.StepNextAsync(
            session,
            Sequence("seq", Step("s1", expect: "OK", pattern: pattern, matchMode: AutoReplyMatchMode.Regex, timeoutMs: 50)));

        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));
        clock.Advance(TimeSpan.FromMilliseconds(50));

        await step.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SequenceStepState.Passed, Assert.Single(runner.Status.StepResults).State);
    }

    [Fact]
    public async Task DrainedOverflow_ReportsFailedQueueOverflow_NotFailedTimeout()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var entered = BlockFirstMatcherItem(runner, out var release);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.SendHandler = _ =>
        {
            for (var i = 1; i <= 20_000; i++)
            {
                runner.OnFrame(Rx("NOISE", i));
            }

            sent.TrySetResult();
            return Task.CompletedTask;
        };

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK", timeoutMs: 100)));
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));

        clock.Advance(TimeSpan.FromMilliseconds(100));
        await Task.Delay(30);
        release.TrySetResult();

        await step.WaitAsync(TimeSpan.FromSeconds(10));
        var result = Assert.Single(runner.Status.StepResults);
        Assert.Equal(SequenceStepState.FailedQueueOverflow, result.State);
    }

    [Fact]
    public async Task DataLossMarker_WithoutMatch_ReportsFailedQueueOverflow()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var entered = BlockFirstMatcherItem(runner, out var release);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.SendHandler = _ =>
        {
            runner.OnFrame(DataLossMarker(1));
            sent.TrySetResult();
            return Task.CompletedTask;
        };

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK", timeoutMs: 5000)));
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));

        release.TrySetResult();
        await step.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SequenceStepState.FailedQueueOverflow, Assert.Single(runner.Status.StepResults).State);
    }

    [Fact]
    public async Task SilentExpectation_ReportsFailedTimeout()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK", timeoutMs: 100)));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));
        clock.Advance(TimeSpan.FromMilliseconds(100));

        await step.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SequenceStepState.FailedTimeout, Assert.Single(runner.Status.StepResults).State);
    }

    [Fact]
    public async Task ContinuousNonMatchingChatter_ReportsFailedTimeoutPromptly()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        session.SendHandler = _ =>
        {
            for (var i = 1; i <= 100; i++)
            {
                runner.OnFrame(Rx("NOISE", i));
            }

            return Task.CompletedTask;
        };

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK", timeoutMs: 100)));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));
        clock.Advance(TimeSpan.FromMilliseconds(100));

        // Post-deadline frames are not admitted; the matcher still drains and completes.
        for (var i = 101; i <= 1100; i++)
        {
            runner.OnFrame(Rx("NOISE", i));
        }

        await step.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SequenceStepState.FailedTimeout, Assert.Single(runner.Status.StepResults).State);
    }

    [Fact]
    public async Task OnFrame_WithBacktrackingRegex_ReturnsImmediately()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var step = runner.StepNextAsync(
            session,
            Sequence("seq", Step("s1", expect: "^(a+)+$", pattern: "^(a+)+$", matchMode: AutoReplyMatchMode.Regex, timeoutMs: 5000)));

        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));

        var payload = Rx("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaX", 1);
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            runner.OnFrame(payload);
        }

        stopwatch.Stop();
        Assert.True(stopwatch.ElapsedMilliseconds < 250, $"OnFrame took {stopwatch.ElapsedMilliseconds} ms.");

        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await step.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Assert.Fail("Step did not observe cancellation after StopAsync.");
        }
    }

    [Fact]
    public async Task OnFrame_IgnoresTxAndIdleRunner()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);
        session.SendHandler = _ =>
        {
            runner.OnFrame(Tx("OK", 1));
            return Task.CompletedTask;
        };

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK", timeoutMs: 100)));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await step.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SequenceStepState.FailedTimeout, Assert.Single(runner.Status.StepResults).State);
    }

    [Fact]
    public async Task FiniteLoop_RunsAllIterationsAndReturnsImmediately()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var sequence = new SequenceDefinition(
            "seq",
            "seq",
            [Step("s1"), Step("s2", payload: "AT+2")],
            LoopCount: 2,
            LoopIntervalMs: 10);

        await runner.StartAsync(session, sequence).WaitAsync(TimeSpan.FromSeconds(1));

        await WaitUntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(25));
            return runner.Status.Mode == SequenceRunMode.Idle && runner.Status.PassedCount == 4;
        });

        Assert.Equal(4, session.Sent.Length);
        Assert.Equal(0, runner.Status.FailedCount);
    }

    [Fact]
    public async Task InfiniteLoop_StartReturnsImmediately_AndStopHalts()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var sequence = new SequenceDefinition(
            "seq",
            "seq",
            [Step("s1")],
            LoopCount: 0,
            LoopIntervalMs: 10);

        await runner.StartAsync(session, sequence).WaitAsync(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(25));
            return runner.Status.PassedCount >= 2;
        });

        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var sentAtStop = session.Sent.Length;

        Assert.Equal(SequenceRunMode.Idle, runner.Status.Mode);
        Assert.False(runner.Status.IsStepInFlight);
        await Task.Delay(50);
        Assert.Equal(sentAtStop, session.Sent.Length);
    }

    [Fact]
    public async Task RetryThenStop_RetriesMaxAttemptsBeforeFailing()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var step = runner.StepNextAsync(
            session,
            Sequence("seq", Step("s1", expect: "OK", timeoutMs: 100, onFailure: SequenceFailurePolicy.RetryThenStop, maxRetries: 2)));

        for (var attempt = 1; attempt <= 3 && !step.IsCompleted; attempt++)
        {
            await WaitUntilAsync(() => session.Sent.Length >= attempt);
            await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));
            clock.Advance(TimeSpan.FromMilliseconds(150));
            await Task.Delay(20);
        }

        await step.WaitAsync(TimeSpan.FromSeconds(10));

        var result = Assert.Single(runner.Status.StepResults);
        Assert.Equal(SequenceStepState.FailedTimeout, result.State);
        Assert.Equal(3, result.AttemptsUsed);
        Assert.Equal(3, session.Sent.Length);
        Assert.Equal(1, runner.Status.FailedCount);
    }

    [Fact]
    public async Task SendFailure_ReportsFailedTransportAndStopsRun()
    {
        var session = new FakeSession
        {
            SendHandler = _ => throw new SerialTransportException(SerialErrorKind.WriteFailed, "write failed"),
        };
        await using var runner = new InteractiveSequenceRunner(new ManualTimeProvider());
        var sequence = new SequenceDefinition(
            "seq",
            "seq",
            [Step("s1", payload: "FIRST", expect: "OK"), Step("s2", payload: "SECOND")],
            LoopCount: 1,
            LoopIntervalMs: 10);

        await runner.StartAsync(session, sequence).WaitAsync(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => runner.Status.Mode == SequenceRunMode.Idle);

        var result = Assert.Single(runner.Status.StepResults);
        Assert.Equal(SequenceStepState.FailedTransport, result.State);
        Assert.Equal("s1", result.StepId);
        Assert.Equal(1, runner.Status.FailedCount);
        var sent = Assert.Single(session.Sent);
        Assert.Equal("FIRST", sent.RawInput);
    }
    [Fact]
    public async Task StepNext_ProgressesThroughEnabledStepsOnly()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);
        var sequence = Sequence(
            "seq",
            Step("s0", payload: "0"),
            Step("s1", payload: "1", isEnabled: false),
            Step("s2", payload: "2"));

        await runner.StepNextAsync(session, sequence).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, runner.Status.CurrentStepIndex);
        Assert.Equal(SequenceRunMode.PausedSingleStep, runner.Status.Mode);

        await runner.StepNextAsync(session, sequence).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, runner.Status.CurrentStepIndex);
        Assert.Equal(SequenceRunMode.Idle, runner.Status.Mode);
        Assert.Equal(2, runner.Status.StepResults.Count);
        Assert.DoesNotContain(runner.Status.StepResults, result => result.StepId == "s1");
        Assert.Equal(2, runner.Status.PassedCount);
    }

    [Fact]
    public async Task StepNext_RejectsCallsWhileRunningAll()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);
        var sequence = new SequenceDefinition("seq", "seq", [Step("s1")], LoopCount: 0, LoopIntervalMs: 10);

        await runner.StartAsync(session, sequence).WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.StepNextAsync(session, sequence));
        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Disconnect_AutoAbortsRunningSequence()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);
        var sequence = new SequenceDefinition(
            "seq",
            "seq",
            [Step("s1", expect: "OK", timeoutMs: 5000)],
            LoopCount: 1,
            LoopIntervalMs: 10);

        await runner.StartAsync(session, sequence).WaitAsync(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));

        session.SetState(SessionState.Disconnected);

        await WaitUntilAsync(() => runner.Status.Mode == SequenceRunMode.Idle);
        Assert.False(runner.Status.IsStepInFlight);
        Assert.Contains(runner.Status.StepResults, result => result.State == SequenceStepState.Cancelled);
    }

    [Fact]
    public async Task StartAsync_SupersededBySecondStart_StopsPriorRun()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var first = new SequenceDefinition("a", "a", [Step("s1")], LoopCount: 0, LoopIntervalMs: 10);
        var second = new SequenceDefinition("b", "b", [Step("s2")], LoopCount: 0, LoopIntervalMs: 10);

        await runner.StartAsync(session, first).WaitAsync(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(25));
            return runner.Status.PassedCount >= 1;
        });

        await runner.StartAsync(session, second).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("b", runner.Status.ActiveSequenceId);
        Assert.Equal(SequenceRunMode.RunningAll, runner.Status.Mode);

        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SequenceRunMode.Idle, runner.Status.Mode);
    }

    [Fact]
    public async Task StopAsync_AwaitsInFlightSingleStepAndReportsIdle()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);

        var step = runner.StepNextAsync(session, Sequence("seq", Step("s1", expect: "OK", timeoutMs: 5000)));
        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.WaitingExpect));
        Assert.True(runner.Status.IsStepInFlight);

        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(step.IsCompleted, "StopAsync must await the in-flight StepNextAsync before returning.");
        await step.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SequenceRunMode.Idle, runner.Status.Mode);
        Assert.False(runner.Status.IsStepInFlight);
    }

    [Fact]
    public async Task CancellationDuringDelayAfter_ReportsCancelledWithAttemptsUsed()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var runner = new InteractiveSequenceRunner(clock);
        session.SendHandler = _ =>
        {
            runner.OnFrame(Rx("OK"));
            return Task.CompletedTask;
        };

        // Retryable configuration so maxAttempts (3) differs from the attempts actually used (1).
        var step = runner.StepNextAsync(
            session,
            Sequence("seq", Step(
                "s1",
                expect: "OK",
                timeoutMs: 500,
                delayAfterMs: 1000,
                onFailure: SequenceFailurePolicy.RetryThenStop,
                maxRetries: 2)));

        await WaitUntilAsync(() => HasLiveState(runner, SequenceStepState.Delaying));
        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await step.WaitAsync(TimeSpan.FromSeconds(5));

        var result = Assert.Single(runner.Status.StepResults);
        Assert.Equal(SequenceStepState.Cancelled, result.State);
        Assert.Equal(1, result.AttemptsUsed);
    }

    private static TaskCompletionSource BlockFirstMatcherItem(
        InteractiveSequenceRunner runner,
        out TaskCompletionSource release)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = 0;
        runner.MatcherTestHook = async _ =>
        {
            if (Interlocked.Exchange(ref blocked, 1) == 0)
            {
                entered.TrySetResult();
                await gate.Task;
            }
        };

        release = gate;
        return entered;
    }

}
