using System.Threading.Channels;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Automation;

/// <summary>
/// Single-reader, non-lossy interactive sequence engine. <see cref="OnFrame"/> performs an
/// <c>O(1)</c> non-blocking <c>TryWrite</c>; only the dedicated matcher task ever reads the queue,
/// decodes text, accumulates the rolling window, or evaluates regexes.
/// </summary>
public sealed partial class InteractiveSequenceRunner : IInteractiveSequenceRunner
{
    public const string TapId = "interactive-sequence";

    private const int RxQueueCapacity = 4096;

    private static readonly byte[] _dataLossMarkerPrefix = "marker:data_loss:"u8.ToArray();

    private readonly TimeProvider _timeProvider;
    private readonly string _tapId;
    private readonly Channel<SequenceRxItem> _rxQueue;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _matcherTask;
    private readonly SemaphoreSlim _controlLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly Dictionary<int, SequenceStepResult> _resultMap = [];

    private InteractiveSequenceStatus _status = InteractiveSequenceStatus.Initial;
    private long _runGeneration;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private IPortSession? _session;
    private EventHandler<SessionStateChangedEventArgs>? _sessionHandler;
    private bool _isEnabled = true;
    private int _disposedFlag;

    private long _gateGeneration;
    private ExpectationGate? _activeGate;

    private long _trackedGeneration = -1;
    private TaskCompletionSource<SequenceRunCompletion>? _trackedCompletion;
    private bool _trackedStopped;
    private bool _trackedDisconnected;

    public InteractiveSequenceRunner()
        : this(TapId, TimeProvider.System)
    {
    }

    public InteractiveSequenceRunner(string tapId)
        : this(tapId, TimeProvider.System)
    {
    }

    internal InteractiveSequenceRunner(TimeProvider timeProvider)
        : this(TapId, timeProvider)
    {
    }

    internal InteractiveSequenceRunner(string tapId, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tapId);
        _tapId = tapId;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        _rxQueue = Channel.CreateBounded<SequenceRxItem>(new BoundedChannelOptions(RxQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        _matcherTask = Task.Run(() => RunMatcherAsync(_disposeCts.Token));
    }

    public string Id => _tapId;

    public bool IsEnabled
    {
        get => Volatile.Read(ref _isEnabled);
        set => Volatile.Write(ref _isEnabled, value);
    }

    public InteractiveSequenceStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public event EventHandler<InteractiveSequenceStatus>? StatusChanged;

    /// <summary>Optional deterministic test seam invoked by the matcher after dequeueing a live item.</summary>
    internal Func<CancellationToken, ValueTask>? MatcherTestHook { get; set; }

    /// <summary>
    /// Hot-path handoff. Never blocks, never completes the gate, and stops admitting new frames
    /// once the active gate has timed out or overflowed so the matcher can drain in bounded time.
    /// </summary>
    public void OnFrame(in DataFrame frame)
    {
        if (!IsEnabled || Volatile.Read(ref _disposedFlag) != 0)
        {
            return;
        }

        var gate = Volatile.Read(ref _activeGate);
        if (gate is null || frame.Direction == FrameDirection.Tx || gate.HasTimedOut || gate.HasOverflow)
        {
            return;
        }

        if (frame.Direction == FrameDirection.Marker)
        {
            if (IsDataLossMarker(frame.Payload.Span))
            {
                gate.MarkOverflow();
                _rxQueue.Writer.TryWrite(SequenceRxItem.Overflow(gate.Generation));
            }

            return;
        }

        if (frame.Direction != FrameDirection.Rx)
        {
            return;
        }

        if (!_rxQueue.Writer.TryWrite(SequenceRxItem.ForRx(gate.Generation, in frame)))
        {
            // Full queue: flag overflow only. NEVER clear the gate or complete its TCS here,
            // because the expected reply may already be inside the 4,096 queued frames.
            gate.MarkOverflow();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);

        MatcherTestHook = null;
        _rxQueue.Writer.TryComplete();
        CancelSafely(_disposeCts);

        try
        {
            await _matcherTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose.
        }

        _disposeCts.Dispose();
        _controlLock.Dispose();
    }

    private static bool IsDataLossMarker(ReadOnlySpan<byte> payload) =>
        payload.StartsWith(_dataLossMarkerPrefix);

    private async Task RunMatcherAsync(CancellationToken ct)
    {
        try
        {
            while (await _rxQueue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_rxQueue.Reader.TryRead(out var item))
                {
                    if (MatcherTestHook is { } hook)
                    {
                        await hook(ct).ConfigureAwait(false);
                    }

                    var gate = Volatile.Read(ref _activeGate);
                    if (gate is null || item.Generation != gate.Generation)
                    {
                        // Stale frames from a previous step or retry are never evaluated.
                        continue;
                    }

                    switch (item.Kind)
                    {
                        case SequenceRxItemKind.TimeoutMarker:
                            // Every feed queued ahead of the marker was already evaluated without
                            // matching, so the deadline is exact: complete immediately.
                            CompleteGate(gate, gate.HasOverflow
                                ? GateOutcomeKind.FailedQueueOverflow
                                : GateOutcomeKind.FailedTimeout);
                            break;

                        case SequenceRxItemKind.OverflowMarker:
                            TryCompleteDrainedTerminal(gate);
                            break;

                        default:
                            var match = gate.TryMatch(item.Frame.Payload.Span);
                            if (match is { } outcome)
                            {
                                CompleteGate(gate, outcome);
                            }
                            else
                            {
                                TryCompleteDrainedTerminal(gate);
                            }

                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (ChannelClosedException)
        {
            // Normal shutdown.
        }
    }

    private void CompleteGate(ExpectationGate gate, GateOutcome outcome)
    {
        Interlocked.CompareExchange(ref _activeGate, null, gate);
        gate.TryComplete(outcome);
    }

    private void CompleteGate(ExpectationGate gate, GateOutcomeKind kind)
    {
        Interlocked.CompareExchange(ref _activeGate, null, gate);
        gate.TryComplete(new GateOutcome(kind, gate.ElapsedMs(), MatchedPreview: null));
    }

    private void TryCompleteDrainedTerminal(ExpectationGate gate)
    {
        if (!gate.HasOverflow && !gate.HasTimedOut)
        {
            return;
        }

        // OnFrame admits no new items once HasTimedOut/HasOverflow is set, so an empty queue (or
        // the next item belonging to another generation) is a stable, finite drain boundary.
        if (_rxQueue.Reader.TryPeek(out var next) && next.Generation == gate.Generation)
        {
            return;
        }

        CompleteGate(gate, gate.HasOverflow
            ? GateOutcomeKind.FailedQueueOverflow
            : GateOutcomeKind.FailedTimeout);
    }

    private InteractiveSequenceStatus UpdateStatus(Func<InteractiveSequenceStatus, InteractiveSequenceStatus> mutate)
    {
        InteractiveSequenceStatus next;
        lock (_stateLock)
        {
            next = mutate(_status);
            _status = next;
        }

        StatusChanged?.Invoke(this, next);
        return next;
    }

    private void PublishResult(int index, SequenceStepResult result, bool isFinal)
    {
        InteractiveSequenceStatus next;
        lock (_stateLock)
        {
            _resultMap[index] = result;

            var passed = _status.PassedCount;
            var failed = _status.FailedCount;
            if (isFinal)
            {
                if (result.State == SequenceStepState.Passed)
                {
                    passed++;
                }
                else if (IsFailedState(result.State))
                {
                    failed++;
                }
            }

            next = _status with
            {
                PassedCount = passed,
                FailedCount = failed,
                StepResults = SnapshotResultsLocked(),
            };
            _status = next;
        }

        StatusChanged?.Invoke(this, next);
    }

    private SequenceStepResult[] SnapshotResultsLocked() =>
        _resultMap
            .OrderBy(static pair => pair.Key)
            .Select(static pair => pair.Value)
            .ToArray();

    private static bool IsFailedState(SequenceStepState state) =>
        state is SequenceStepState.FailedTimeout
            or SequenceStepState.FailedQueueOverflow
            or SequenceStepState.FailedTransport;

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e, long generation)
    {
        if (e.NewState == SessionState.Connected)
        {
            return;
        }

        CancellationTokenSource? cts = null;
        lock (_stateLock)
        {
            if (_runGeneration == generation && ReferenceEquals(_session, sender))
            {
                cts = _runCts;
                if (_trackedCompletion is not null && _trackedGeneration == generation)
                {
                    _trackedDisconnected = true;
                }
            }
        }

        CancelSafely(cts);
    }

    /// <summary>
    /// Completes the tracked handle for <paramref name="generation"/> exactly once. Callers must hold
    /// <see cref="_stateLock"/>.
    /// </summary>
    private void CompleteTrackedRunLocked(long generation, InteractiveSequenceStatus status)
    {
        if (_trackedCompletion is null || _trackedGeneration != generation)
        {
            return;
        }

        var completion = _trackedCompletion;
        _trackedCompletion = null;
        _trackedGeneration = -1;
        var stopped = _trackedStopped;
        var disconnected = _trackedDisconnected;
        _trackedStopped = false;
        _trackedDisconnected = false;

        completion.TrySetResult(new SequenceRunCompletion(status, stopped, disconnected));
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed concurrently.
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposedFlag) != 0, this);
}
