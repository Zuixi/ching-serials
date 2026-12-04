using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Automation;

public sealed partial class InteractiveSequenceRunner
{
    private const int MinLoopIntervalMs = 10;
    private const int MaxStepDelayMs = 60_000;

    public async Task StartAsync(IPortSession session, SequenceDefinition sequence)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sequence);
        ThrowIfDisposed();

        InteractiveSequenceStatus initialStatus;
        CancellationTokenSource runCts;
        EventHandler<SessionStateChangedEventArgs> handler;
        long generation;
        Task runTask;

        await _controlLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var prior = DetachCurrentRunLocked();
            Interlocked.Exchange(ref _activeGate, null);
            CancelSafely(prior.Cts);

            if (prior.Session is not null && prior.Handler is not null)
            {
                prior.Session.StateChanged -= prior.Handler;
            }

            if (prior.Task is not null && prior.Task.Id != Task.CurrentId)
            {
                try
                {
                    await prior.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected: the superseded run observed cancellation.
                }
            }

            // The run/step task's finally owns disposal of prior.Cts.

            lock (_stateLock)
            {
                generation = _runGeneration;
                runCts = new CancellationTokenSource();
                handler = (sender, e) => OnSessionStateChanged(sender, e, generation);

                _runCts = runCts;
                _session = session;
                _sessionHandler = handler;
                _resultMap.Clear();

                initialStatus = new InteractiveSequenceStatus(
                    Mode: SequenceRunMode.RunningAll,
                    IsStepInFlight: false,
                    ActiveSequenceId: sequence.Id,
                    CurrentStepIndex: -1,
                    TotalSteps: sequence.Steps.Count,
                    CurrentLoopIteration: 0,
                    TargetLoopCount: sequence.LoopCount,
                    PassedCount: 0,
                    FailedCount: 0,
                    StepResults: []);
                _status = initialStatus;
            }

            session.StateChanged += handler;
            runTask = Task.Run(() => RunSequenceAsync(session, sequence, generation, runCts, FrameOrigin.Automation));

            lock (_stateLock)
            {
                if (_runGeneration == generation)
                {
                    _runTask = runTask;
                }
            }
        }
        finally
        {
            _controlLock.Release();
        }

        StatusChanged?.Invoke(this, initialStatus);
    }

    public async Task<SequenceRunHandle> StartTrackedAsync(
        IPortSession session,
        SequenceDefinition sequence,
        FrameOrigin origin,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sequence);
        ThrowIfDisposed();

        InteractiveSequenceStatus initialStatus;
        CancellationTokenSource runCts;
        EventHandler<SessionStateChangedEventArgs> handler;
        TaskCompletionSource<SequenceRunCompletion> completion;
        long generation;
        Task runTask;

        await _controlLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var prior = DetachCurrentRunLocked();
            Interlocked.Exchange(ref _activeGate, null);
            CancelSafely(prior.Cts);

            if (prior.Session is not null && prior.Handler is not null)
            {
                prior.Session.StateChanged -= prior.Handler;
            }

            if (prior.Task is not null && prior.Task.Id != Task.CurrentId)
            {
                try
                {
                    await prior.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected: the superseded run observed cancellation.
                }
            }

            lock (_stateLock)
            {
                generation = _runGeneration;
                runCts = new CancellationTokenSource();
                handler = (sender, e) => OnSessionStateChanged(sender, e, generation);

                _runCts = runCts;
                _session = session;
                _sessionHandler = handler;
                _resultMap.Clear();

                completion = new TaskCompletionSource<SequenceRunCompletion>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _trackedGeneration = generation;
                _trackedCompletion = completion;
                _trackedStopped = false;
                _trackedDisconnected = false;

                initialStatus = new InteractiveSequenceStatus(
                    Mode: SequenceRunMode.RunningAll,
                    IsStepInFlight: false,
                    ActiveSequenceId: sequence.Id,
                    CurrentStepIndex: -1,
                    TotalSteps: sequence.Steps.Count,
                    CurrentLoopIteration: 0,
                    TargetLoopCount: sequence.LoopCount,
                    PassedCount: 0,
                    FailedCount: 0,
                    StepResults: []);
                _status = initialStatus;
            }

            session.StateChanged += handler;
            runTask = Task.Run(
                () => RunSequenceAsync(session, sequence, generation, runCts, origin),
                CancellationToken.None);

            lock (_stateLock)
            {
                if (_runGeneration == generation)
                {
                    _runTask = runTask;
                }
            }
        }
        finally
        {
            _controlLock.Release();
        }

        StatusChanged?.Invoke(this, initialStatus);
        return new SequenceRunHandle(generation, completion.Task);
    }

    public async Task StepNextAsync(IPortSession session, SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sequence);
        ThrowIfDisposed();

        if (session.State != SessionState.Connected)
        {
            throw new SerialTransportException(
                SerialErrorKind.PortNotFound,
                "Cannot step a sequence while the serial session is not connected.");
        }

        CancellationTokenSource? runCts = null;
        TaskCompletionSource? stepCompletion = null;
        EventHandler<SessionStateChangedEventArgs>? handler = null;
        CancellationTokenSource? pausedCts = null;
        IPortSession? pausedSession = null;
        EventHandler<SessionStateChangedEventArgs>? pausedHandler = null;
        InteractiveSequenceStatus initialStatus;
        long generation = 0;
        int index;

        await _controlLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            int continueFrom;
            lock (_stateLock)
            {
                if (_status.Mode == SequenceRunMode.RunningAll || _status.IsStepInFlight)
                {
                    throw new InvalidOperationException(
                        "Cannot step while the sequence is running or another step is in flight.");
                }

                continueFrom = _status.Mode == SequenceRunMode.PausedSingleStep
                    && string.Equals(_status.ActiveSequenceId, sequence.Id, StringComparison.Ordinal)
                        ? _status.CurrentStepIndex
                        : -1;

                if (continueFrom < 0)
                {
                    pausedCts = _runCts;
                    pausedSession = _session;
                    pausedHandler = _sessionHandler;
                    _runCts = null;
                    _session = null;
                    _sessionHandler = null;
                    _runGeneration++;
                }
            }

            index = FindNextEnabled(sequence, continueFrom);

            lock (_stateLock)
            {
                if (index < 0)
                {
                    initialStatus = _status with
                    {
                        Mode = SequenceRunMode.Idle,
                        IsStepInFlight = false,
                        ActiveSequenceId = sequence.Id,
                    };
                }
                else
                {
                    generation = _runGeneration;
                    runCts = new CancellationTokenSource();
                    stepCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    handler = (sender, e) => OnSessionStateChanged(sender, e, generation);

                    _runCts = runCts;
                    _runTask = stepCompletion.Task;
                    _session = session;
                    _sessionHandler = handler;

                    if (continueFrom < 0)
                    {
                        _resultMap.Clear();
                    }

                    initialStatus = _status with
                    {
                        Mode = SequenceRunMode.PausedSingleStep,
                        IsStepInFlight = true,
                        ActiveSequenceId = sequence.Id,
                        CurrentStepIndex = index,
                        TotalSteps = sequence.Steps.Count,
                        CurrentLoopIteration = continueFrom < 0 ? 1 : _status.CurrentLoopIteration,
                        TargetLoopCount = sequence.LoopCount,
                        PassedCount = continueFrom < 0 ? 0 : _status.PassedCount,
                        FailedCount = continueFrom < 0 ? 0 : _status.FailedCount,
                        StepResults = SnapshotResultsLocked(),
                    };
                }

                _status = initialStatus;
            }

            if (index >= 0)
            {
                session.StateChanged += handler!;
            }
        }
        finally
        {
            _controlLock.Release();
        }

        if (pausedCts is not null)
        {
            CancelSafely(pausedCts);
        }

        if (pausedSession is not null && pausedHandler is not null)
        {
            pausedSession.StateChanged -= pausedHandler;
        }

        if (index < 0 || runCts is null || stepCompletion is null)
        {
            StatusChanged?.Invoke(this, initialStatus);
            return;
        }

        try
        {
            StatusChanged?.Invoke(this, initialStatus);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runCts.Token);
            try
            {
                await ExecuteStepAsync(session, sequence.Steps[index], index, FrameOrigin.Automation, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Stopped or superseded by another run; finalization keeps the latest results visible.
            }
        }
        finally
        {
            try
            {
                FinalizeSingleStep(generation, sequence, index);
            }
            finally
            {
                runCts.Dispose();
                stepCompletion.TrySetResult();
            }
        }
    }

    public async Task<SequenceStepResult> ExecuteStepAsync(
        IPortSession session,
        SequenceStep sequenceStep,
        FrameOrigin origin,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sequenceStep);
        ThrowIfDisposed();

        long generation;
        CancellationTokenSource runCts;
        TaskCompletionSource stepCompletion;
        EventHandler<SessionStateChangedEventArgs> handler;
        InteractiveSequenceStatus running;

        await _controlLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            lock (_stateLock)
            {
                if (_status.Mode != SequenceRunMode.Idle || _status.IsStepInFlight)
                {
                    throw new InvalidOperationException(
                        "Cannot execute a single step while the sequence runner is busy.");
                }

                generation = _runGeneration;
                runCts = new CancellationTokenSource();
                stepCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                handler = (sender, e) => OnSessionStateChanged(sender, e, generation);

                _runCts = runCts;
                _runTask = stepCompletion.Task;
                _session = session;
                _sessionHandler = handler;

                running = _status with { Mode = SequenceRunMode.RunningAll, IsStepInFlight = true };
                _status = running;
            }

            session.StateChanged += handler;
        }
        finally
        {
            _controlLock.Release();
        }

        StatusChanged?.Invoke(this, running);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runCts.Token);
            return await ExecuteStepAsync(session, sequenceStep, 0, origin, linked.Token, publishResults: false)
                .ConfigureAwait(false);
        }
        finally
        {
            InteractiveSequenceStatus? idle = null;
            IPortSession? detachedSession = null;
            EventHandler<SessionStateChangedEventArgs>? detachedHandler = null;

            lock (_stateLock)
            {
                if (_runGeneration == generation)
                {
                    detachedSession = _session;
                    detachedHandler = _sessionHandler;
                    _runCts = null;
                    _runTask = null;
                    _session = null;
                    _sessionHandler = null;
                    _runGeneration++;

                    idle = _status with { Mode = SequenceRunMode.Idle, IsStepInFlight = false };
                    _status = idle;
                }
            }

            if (detachedSession is not null && detachedHandler is not null)
            {
                detachedSession.StateChanged -= detachedHandler;
            }

            runCts.Dispose();
            stepCompletion.TrySetResult();

            if (idle is not null)
            {
                StatusChanged?.Invoke(this, idle);
            }
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? runTask;
        IPortSession? session;
        EventHandler<SessionStateChangedEventArgs>? handler;
        InteractiveSequenceStatus? stopped = null;

        await _controlLock.WaitAsync().ConfigureAwait(false);
        try
        {
            (cts, runTask, session, handler) = DetachCurrentRunLocked();
            Interlocked.Exchange(ref _activeGate, null);

            lock (_stateLock)
            {
                stopped = _status with
                {
                    Mode = SequenceRunMode.Idle,
                    IsStepInFlight = false,
                };
                _status = stopped;
            }
        }
        finally
        {
            _controlLock.Release();
        }

        if (session is not null && handler is not null)
        {
            session.StateChanged -= handler;
        }

        CancelSafely(cts);

        if (runTask is not null && runTask.Id != Task.CurrentId)
        {
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on clean stop.
            }
        }

        // The run/step task's finally owns disposal of cts.
        if (stopped is not null)
        {
            StatusChanged?.Invoke(this, stopped);
        }
    }

    public void ResetResults()
    {
        InteractiveSequenceStatus next;
        lock (_stateLock)
        {
            _resultMap.Clear();
            next = _status with
            {
                PassedCount = 0,
                FailedCount = 0,
                StepResults = [],
            };
            _status = next;
        }

        StatusChanged?.Invoke(this, next);
    }

    private async Task RunSequenceAsync(
        IPortSession session,
        SequenceDefinition sequence,
        long generation,
        CancellationTokenSource runCts,
        FrameOrigin origin)
    {
        var ct = runCts.Token;
        var steps = sequence.Steps;

        try
        {
            if (steps.Count == 0 || !steps.Any(static step => step.IsEnabled))
            {
                return;
            }

            var loopCount = sequence.LoopCount <= 0 ? int.MaxValue : sequence.LoopCount;
            var intervalMs = Math.Max(MinLoopIntervalMs, sequence.LoopIntervalMs);

            for (var loop = 1; loop <= loopCount; loop++)
            {
                ct.ThrowIfCancellationRequested();
                if (session.State != SessionState.Connected)
                {
                    break;
                }

                UpdateStatus(status => status with
                {
                    Mode = SequenceRunMode.RunningAll,
                    ActiveSequenceId = sequence.Id,
                    CurrentLoopIteration = loop,
                    TargetLoopCount = sequence.LoopCount,
                    TotalSteps = steps.Count,
                });

                var abort = false;
                for (var i = 0; i < steps.Count; i++)
                {
                    var step = steps[i];
                    if (!step.IsEnabled)
                    {
                        continue;
                    }

                    ct.ThrowIfCancellationRequested();
                    if (session.State != SessionState.Connected)
                    {
                        abort = true;
                        break;
                    }

                    UpdateStatus(status => status with { CurrentStepIndex = i, IsStepInFlight = true });
                    var result = await ExecuteStepAsync(session, step, i, origin, ct).ConfigureAwait(false);
                    UpdateStatus(status => status with { IsStepInFlight = false });

                    if (IsFailedState(result.State) && step.OnFailure != SequenceFailurePolicy.Continue)
                    {
                        abort = true;
                        break;
                    }
                }

                if (abort || loop >= loopCount)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(intervalMs), _timeProvider, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop or disconnect cancellation.
        }
        catch (SerialTransportException)
        {
            // Transport failure: stop cleanly.
        }
        catch (ObjectDisposedException)
        {
            // Session disposed while running.
        }
        finally
        {
            try
            {
                CompleteRunIfCurrent(generation);
            }
            finally
            {
                // Single-owner disposal: StopAsync/StartAsync await this task before returning.
                runCts.Dispose();
            }
        }
    }

    private void FinalizeSingleStep(long generation, SequenceDefinition sequence, int index)
    {
        InteractiveSequenceStatus? next = null;
        IPortSession? session = null;
        EventHandler<SessionStateChangedEventArgs>? handler = null;

        lock (_stateLock)
        {
            if (_runGeneration == generation)
            {
                session = _session;
                handler = _sessionHandler;

                _runCts = null;
                _runTask = null;
                _session = null;
                _sessionHandler = null;
                _runGeneration++;

                var isLast = FindNextEnabled(sequence, index) < 0;
                next = _status with
                {
                    Mode = isLast ? SequenceRunMode.Idle : SequenceRunMode.PausedSingleStep,
                    IsStepInFlight = false,
                };
                _status = next;
            }
        }

        if (session is not null && handler is not null)
        {
            session.StateChanged -= handler;
        }

        if (next is not null)
        {
            StatusChanged?.Invoke(this, next);
        }
    }

    private void CompleteRunIfCurrent(long generation)
    {
        InteractiveSequenceStatus? next = null;
        IPortSession? session = null;
        EventHandler<SessionStateChangedEventArgs>? handler = null;

        lock (_stateLock)
        {
            if (_runGeneration == generation)
            {
                session = _session;
                handler = _sessionHandler;

                _runCts = null;
                _runTask = null;
                _session = null;
                _sessionHandler = null;
                _runGeneration++;

                next = _status with
                {
                    Mode = SequenceRunMode.Idle,
                    IsStepInFlight = false,
                };
                _status = next;
            }

            // The tracked handle is bound to this generation, so it completes exactly once even when
            // StopAsync already detached (and advanced) the runner generation.
            CompleteTrackedRunLocked(
                generation,
                next ?? _status with { Mode = SequenceRunMode.Idle, IsStepInFlight = false });
        }

        if (session is not null && handler is not null)
        {
            session.StateChanged -= handler;
        }

        if (next is not null)
        {
            StatusChanged?.Invoke(this, next);
        }
    }

    private (CancellationTokenSource? Cts, Task? Task, IPortSession? Session, EventHandler<SessionStateChangedEventArgs>? Handler)
        DetachCurrentRunLocked()
    {
        lock (_stateLock)
        {
            var generation = _runGeneration;
            var detached = (_runCts, _runTask, _session, _sessionHandler);
            _runCts = null;
            _runTask = null;
            _session = null;
            _sessionHandler = null;
            _runGeneration++;

            if (_trackedCompletion is not null && _trackedGeneration == generation)
            {
                _trackedStopped = true;
            }

            return detached;
        }
    }

    private long ElapsedMs(long startTimestamp) =>
        (long)Math.Round(_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds);

    private static int FindNextEnabled(SequenceDefinition sequence, int afterIndex)
    {
        for (var i = afterIndex + 1; i < sequence.Steps.Count; i++)
        {
            if (sequence.Steps[i].IsEnabled)
            {
                return i;
            }
        }

        return -1;
    }

    private static SequenceStepState MapState(GateOutcomeKind kind) => kind switch
    {
        GateOutcomeKind.Matched => SequenceStepState.Passed,
        GateOutcomeKind.FailedQueueOverflow => SequenceStepState.FailedQueueOverflow,
        _ => SequenceStepState.FailedTimeout,
    };
}
