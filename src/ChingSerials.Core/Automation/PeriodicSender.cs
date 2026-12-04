using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Automation;

public sealed class PeriodicSender : IPeriodicSender
{
    public const int MinIntervalMs = 10;

    private readonly IChecksumRegistry _checksumRegistry;
    private readonly Lock _stateLock = new();

    private IPortSession? _session;
    private EventHandler<SessionStateChangedEventArgs>? _stateHandler;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private PeriodicSendStatus _status;
    private long _runGeneration;
    private bool _disposed;

    public PeriodicSender()
        : this(new ChecksumRegistry())
    {
    }

    public PeriodicSender(IChecksumRegistry checksumRegistry)
    {
        ArgumentNullException.ThrowIfNull(checksumRegistry);
        _checksumRegistry = checksumRegistry;
    }

    public PeriodicSendStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public event EventHandler<PeriodicSendStatus>? StatusChanged;

    public void Start(IPortSession session, PeriodicSendOptions options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Request);

        ValidateStartArguments(session, options);

        CancellationTokenSource? previousCts;
        IPortSession? previousSession;
        EventHandler<SessionStateChangedEventArgs>? previousHandler;
        CancellationTokenSource nextCts;
        EventHandler<SessionStateChangedEventArgs> nextHandler;
        long generation;
        PeriodicSendStatus initialStatus;

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            previousCts = _runCts;
            previousSession = _session;
            previousHandler = _stateHandler;

            nextCts = new CancellationTokenSource();
            generation = ++_runGeneration;
            var capturedGeneration = generation;
            nextHandler = (sender, args) => OnSessionStateChanged(sender, args, capturedGeneration);
            initialStatus = new PeriodicSendStatus(true, 0, options.IntervalMs, options.MaxCount);

            _runCts = nextCts;
            _session = session;
            _stateHandler = nextHandler;
            _status = initialStatus;
        }

        if (previousSession is not null && previousHandler is not null)
        {
            previousSession.StateChanged -= previousHandler;
        }

        CancelSafely(previousCts);

        session.StateChanged += nextHandler;
        StatusChanged?.Invoke(this, initialStatus);

        var runTask = Task.Run(
            () => RunLoopAsync(session, nextHandler, options, generation, nextCts),
            CancellationToken.None);

        lock (_stateLock)
        {
            if (_runGeneration == generation)
            {
                _runTask = runTask;
            }
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        IPortSession? session;
        EventHandler<SessionStateChangedEventArgs>? handler;
        Task? runTask;
        PeriodicSendStatus? stoppedStatus = null;

        lock (_stateLock)
        {
            cts = _runCts;
            session = _session;
            handler = _stateHandler;
            runTask = _runTask;

            _runCts = null;
            _session = null;
            _stateHandler = null;
            _runTask = null;
            _runGeneration++;

            if (_status.IsRunning)
            {
                _status = _status with { IsRunning = false };
                stoppedStatus = _status;
            }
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
                await runTask;
            }
            catch (OperationCanceledException)
            {
                // Expected on clean stop.
            }
        }

        if (stoppedStatus is { } status)
        {
            StatusChanged?.Invoke(this, status);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await StopAsync();
    }

    private void ValidateStartArguments(IPortSession session, PeriodicSendOptions options)
    {
        if (options.IntervalMs < MinIntervalMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.IntervalMs,
                $"Periodic send interval must be at least {MinIntervalMs} ms.");
        }

        if (options.MaxCount is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxCount,
                "Periodic send max count must be positive when specified.");
        }

        if (session.State != SessionState.Connected)
        {
            throw new SerialTransportException(
                SerialErrorKind.PortNotFound,
                "Cannot start periodic send while serial session is not connected.");
        }

        if (options.Request.Format == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(options.Request.RawInput);
            if (!parsed.IsSuccess)
            {
                throw new SerialTransportException(
                    SerialErrorKind.InvalidConfig,
                    $"Invalid hex input ({parsed.ErrorCode}) at position {parsed.ErrorPosition}.");
            }
        }
        else if (options.Request.Format == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(options.Request.RawInput, options.Request.Encoding);
            if (!parsed.IsSuccess)
            {
                throw new SerialTransportException(
                    SerialErrorKind.InvalidConfig,
                    $"Invalid mixed payload ({parsed.ErrorCode}) at position {parsed.ErrorPosition}.");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.Request.ChecksumProviderId)
            && _checksumRegistry.FindById(options.Request.ChecksumProviderId) is null)
        {
            throw new SerialTransportException(
                SerialErrorKind.InvalidConfig,
                $"Unknown checksum provider '{options.Request.ChecksumProviderId}'.");
        }
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e, long generation)
    {
        if (e.NewState == SessionState.Connected)
        {
            return;
        }

        CancellationTokenSource? cts;
        IPortSession? session;
        EventHandler<SessionStateChangedEventArgs>? handler;
        PeriodicSendStatus? stoppedStatus = null;

        lock (_stateLock)
        {
            if (_runGeneration != generation || !ReferenceEquals(_session, sender))
            {
                return;
            }

            cts = _runCts;
            session = _session;
            handler = _stateHandler;
            _runCts = null;
            _session = null;
            _stateHandler = null;
            _runGeneration++;

            if (_status.IsRunning)
            {
                _status = _status with { IsRunning = false };
                stoppedStatus = _status;
            }
        }

        if (session is not null && handler is not null)
        {
            session.StateChanged -= handler;
        }

        CancelSafely(cts);

        if (stoppedStatus is { } status)
        {
            StatusChanged?.Invoke(this, status);
        }
    }

    private async Task RunLoopAsync(
        IPortSession session,
        EventHandler<SessionStateChangedEventArgs> stateHandler,
        PeriodicSendOptions options,
        long generation,
        CancellationTokenSource runCts)
    {
        var ct = runCts.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.IntervalMs));

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (ct.IsCancellationRequested || session.State != SessionState.Connected)
                {
                    break;
                }

                await session.SendAsync(options.Request with { Origin = FrameOrigin.Automation }, ct);

                PeriodicSendStatus updated;
                var reachedLimit = false;
                lock (_stateLock)
                {
                    if (_runGeneration != generation || !_status.IsRunning)
                    {
                        break;
                    }

                    var nextCount = _status.SentCount + 1;
                    reachedLimit = options.MaxCount is int limit && nextCount >= limit;
                    updated = _status with
                    {
                        SentCount = nextCount,
                        IsRunning = !reachedLimit,
                    };
                    _status = updated;

                    if (reachedLimit)
                    {
                        _runCts = null;
                        _session = null;
                        _stateHandler = null;
                    }
                }

                if (reachedLimit)
                {
                    session.StateChanged -= stateHandler;
                }

                StatusChanged?.Invoke(this, updated);

                if (reachedLimit)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop or disconnect cancellation.
        }
        catch (SerialTransportException)
        {
            // Session disconnected or transport error; stop periodic sending cleanly.
        }
        catch (ObjectDisposedException)
        {
            // Session disposed while periodic sender was active.
        }
        finally
        {
            CompleteRunIfCurrent(session, stateHandler, generation, runCts);
        }
    }

    private void CompleteRunIfCurrent(
        IPortSession session,
        EventHandler<SessionStateChangedEventArgs> stateHandler,
        long generation,
        CancellationTokenSource runCts)
    {
        PeriodicSendStatus? finalStatus = null;
        var shouldUnsubscribe = false;

        lock (_stateLock)
        {
            if (_runGeneration == generation)
            {
                shouldUnsubscribe = ReferenceEquals(_stateHandler, stateHandler);
                _runCts = null;
                _session = null;
                _stateHandler = null;
                _runTask = null;

                if (_status.IsRunning)
                {
                    _status = _status with { IsRunning = false };
                    finalStatus = _status;
                }
            }
        }

        if (shouldUnsubscribe)
        {
            session.StateChanged -= stateHandler;
        }

        runCts.Dispose();

        if (finalStatus is { } status)
        {
            StatusChanged?.Invoke(this, status);
        }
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
}
