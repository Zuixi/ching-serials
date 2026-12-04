using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Automation;

public sealed partial class InteractiveSequenceRunner
{
    private async Task<SequenceStepResult> ExecuteStepAsync(
        IPortSession session,
        SequenceStep step,
        int index,
        FrameOrigin origin,
        CancellationToken ct,
        bool publishResults = true)
    {
        var maxAttempts = step.Expectation is null
            ? 1
            : step.OnFailure == SequenceFailurePolicy.RetryThenStop
                ? Math.Clamp(step.MaxRetries, 0, 10) + 1
                : 1;

        var startTimestamp = _timeProvider.GetTimestamp();
        var result = new SequenceStepResult(step.Id, SequenceStepState.Idle, 0, 0, null);
        var attemptsUsed = 0;

        try
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                attemptsUsed = attempt;
                if (publishResults)
                {
                    PublishResult(
                        index,
                        new SequenceStepResult(step.Id, SequenceStepState.Sending, attempt, ElapsedMs(startTimestamp), null),
                        isFinal: false);
                }

                result = await ExecuteAttemptAsync(session, step, index, attempt, startTimestamp, origin, publishResults, ct).ConfigureAwait(false);
                if (result.State == SequenceStepState.Passed || attempt >= maxAttempts)
                {
                    break;
                }

                var retryDelay = Math.Clamp(step.RetryDelayMs, 0, MaxStepDelayMs);
                if (retryDelay > 0)
                {
                    if (publishResults)
                    {
                        PublishResult(
                            index,
                            result with { State = SequenceStepState.Delaying, ElapsedMs = ElapsedMs(startTimestamp) },
                            isFinal: false);
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(retryDelay), _timeProvider, ct).ConfigureAwait(false);
                }
            }

            if (result.State == SequenceStepState.Passed || step.OnFailure == SequenceFailurePolicy.Continue)
            {
                var delayMs = Math.Clamp(step.DelayAfterMs, 0, MaxStepDelayMs);
                if (delayMs > 0)
                {
                    if (publishResults)
                    {
                        PublishResult(
                            index,
                            result with { State = SequenceStepState.Delaying, ElapsedMs = ElapsedMs(startTimestamp) },
                            isFinal: false);
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _timeProvider, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A cancellation during the post-step delay must report Cancelled, not a stale Delaying.
            if (publishResults)
            {
                PublishResult(
                    index,
                    new SequenceStepResult(step.Id, SequenceStepState.Cancelled, attemptsUsed, ElapsedMs(startTimestamp), null),
                    isFinal: true);
            }

            throw;
        }

        if (publishResults)
        {
            PublishResult(index, result, isFinal: true);
        }

        return result;
    }

    private async Task<SequenceStepResult> ExecuteAttemptAsync(
        IPortSession session,
        SequenceStep step,
        int index,
        int attempt,
        long startTimestamp,
        FrameOrigin origin,
        bool publishResults,
        CancellationToken ct)
    {
        try
        {
            if (step.Expectation is null)
            {
                var tx = await session.SendWithResultAsync(step.ToSendRequest(origin), ct).ConfigureAwait(false);
                return new SequenceStepResult(
                    step.Id,
                    SequenceStepState.Passed,
                    attempt,
                    ElapsedMs(startTimestamp),
                    null,
                    TxSequenceIdOrNull(tx),
                    tx.BytesSent);
            }

            var (outcome, txOutcome) = await SendAndWaitAsync(
                session,
                step,
                index,
                attempt,
                startTimestamp,
                origin,
                publishResults,
                ct).ConfigureAwait(false);
            return new SequenceStepResult(
                step.Id,
                MapState(outcome.Kind),
                attempt,
                (long)Math.Round(outcome.ElapsedMs),
                outcome.MatchedPreview,
                TxSequenceIdOrNull(txOutcome),
                txOutcome.BytesSent);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SerialTransportException
            or InvalidOperationException
            or ObjectDisposedException
            or ArgumentException)
        {
            return new SequenceStepResult(
                step.Id,
                SequenceStepState.FailedTransport,
                attempt,
                ElapsedMs(startTimestamp),
                null);
        }
    }

    private static long? TxSequenceIdOrNull(SendOutcome outcome) =>
        outcome.SequenceId > 0 ? outcome.SequenceId : null;

    private async Task<(GateOutcome Outcome, SendOutcome Tx)> SendAndWaitAsync(
        IPortSession session,
        SequenceStep step,
        int index,
        int attempt,
        long startTimestamp,
        FrameOrigin origin,
        bool publishResults,
        CancellationToken ct)
    {
        var expectation = step.Expectation!;
        var rule = new AutoReplyRule(
            Id: step.Id,
            Name: step.Name,
            MatchPattern: expectation.MatchPattern,
            MatchMode: expectation.MatchMode,
            CaseSensitive: expectation.CaseSensitive,
            MatchEncoding: expectation.MatchEncoding);

        var gateGeneration = Interlocked.Increment(ref _gateGeneration);
        var gate = new ExpectationGate(
            gateGeneration,
            CompiledAutoReplyRule.Compile(rule),
            _timeProvider.GetTimestamp(),
            _timeProvider);

        // Arm BEFORE SendAsync so a sub-millisecond loopback echo is never missed.
        Volatile.Write(ref _activeGate, gate);

        try
        {
            var tx = await session.SendWithResultAsync(step.ToSendRequest(origin), ct).ConfigureAwait(false);

            if (publishResults)
            {
                PublishResult(
                    index,
                    new SequenceStepResult(step.Id, SequenceStepState.WaitingExpect, attempt, ElapsedMs(startTimestamp), null),
                    isFinal: false);
            }

            using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timeoutTask = RunTimeoutAsync(gate, expectation.TimeoutMs, timerCts.Token);
            try
            {
                await gate.Tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                CancelSafely(timerCts);
                await timeoutTask.ConfigureAwait(false);
            }

            return (await gate.Tcs.Task.ConfigureAwait(false), tx);
        }
        catch (OperationCanceledException)
        {
            Interlocked.CompareExchange(ref _activeGate, null, gate);
            throw;
        }
        catch (Exception ex) when (ex is SerialTransportException
            or InvalidOperationException
            or ObjectDisposedException
            or ArgumentException)
        {
            Interlocked.CompareExchange(ref _activeGate, null, gate);
            throw;
        }
    }

    private async Task RunTimeoutAsync(ExpectationGate gate, int timeoutMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(
                TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs)),
                _timeProvider,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        // Flag-only: the control thread must never clear _activeGate or complete the gate on timeout.
        gate.MarkTimedOut();
        _rxQueue.Writer.TryWrite(SequenceRxItem.Timeout(gate.Generation));
    }
}
