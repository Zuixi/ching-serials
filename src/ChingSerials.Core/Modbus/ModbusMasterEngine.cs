using ChingSerials.Core.Session;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Active Modbus RTU master engine that composes <see cref="ModbusDecoderTap"/> for dedicated
/// raw-byte RTU t3.5 framing/decoding and adds serialized arm-before-send transactions plus
/// single-owner CTS background polling.
/// </summary>
public sealed partial class ModbusMasterEngine : IModbusMasterEngine
{
    public const int MinPollIntervalMs = 50;
    public const int MaxPollIntervalMs = 60_000;
    public const int MinTimeoutMs = 50;
    public const int MaxTimeoutMs = 10_000;
    public const string TapId = "modbus-master";

    private readonly ModbusDecoderTap _decoder = new();
    private readonly SemaphoreSlim _txLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private long _nextTransactionId;
    private PendingWaiter? _waiter;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private IPortSession? _polledSession;
    private ModbusMasterStatus _status;
    private bool _disposed;

    public ModbusMasterEngine()
    {
        _decoder.FrameDecoded += OnDecoderFrameDecoded;
        _decoder.Cleared += (_, _) => Cleared?.Invoke(this, EventArgs.Empty);
    }

    public string Id => TapId;

    public bool IsEnabled => _decoder.IsEnabled;

    public ModbusMasterStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public event EventHandler<ModbusDecodedFrame>? FrameDecoded;

    public event EventHandler? Cleared;

    public event EventHandler<ModbusMasterStatus>? StatusChanged;

    public IDisposable AcquireConsumer() => _decoder.AcquireConsumer();

    public void OnBytes(in RawByteChunk chunk) => _decoder.OnBytes(in chunk);

    public void Backfill(IReadOnlyList<DataFrame> frames, int baudRate = 115200) =>
        _decoder.Backfill(frames, baudRate);

    public IReadOnlyList<ModbusDecodedFrame> GetFrames() => _decoder.GetFrames();

    public void Clear() => _decoder.Clear();

    public void StartPolling(
        IPortSession session,
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        int intervalMs,
        int timeoutMs = 500)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Validate arguments eagerly (including slaveId != 0 and start + quantity <= 0x10000).
        _ = ModbusRtuCodec.BuildReadRequest(slaveId, functionCode, startAddress, quantity);
        var clampedInterval = Math.Clamp(intervalMs, MinPollIntervalMs, MaxPollIntervalMs);
        var clampedTimeout = Math.Clamp(timeoutMs, MinTimeoutMs, MaxTimeoutMs);

        CancellationTokenSource? oldCts;
        IPortSession? oldSession;
        var nextCts = new CancellationTokenSource();
        var ct = nextCts.Token;

        lock (_stateLock)
        {
            oldCts = _pollCts;
            oldSession = _polledSession;
            _pollCts = nextCts;
            _polledSession = session;
            _status = _status with { IsPolling = true };
        }

        if (oldSession is not null && !ReferenceEquals(oldSession, session))
        {
            oldSession.StateChanged -= OnPolledSessionStateChanged;
        }

        // Single-owner CTS rule: only cancel the previous CTS here; the previous loop's finally
        // block owns disposing it once it exits, preventing ObjectDisposedException races.
        CancelQuietly(oldCts);

        if (!ReferenceEquals(oldSession, session))
        {
            session.StateChanged += OnPolledSessionStateChanged;
        }

        RaiseStatusChanged();

        var pollTask = Task.Run(
            () => RunPollLoopAsync(session, slaveId, functionCode, startAddress, quantity, clampedInterval, clampedTimeout, nextCts, ct),
            CancellationToken.None);

        lock (_stateLock)
        {
            if (ReferenceEquals(_pollCts, nextCts))
            {
                _pollTask = pollTask;
            }
        }
    }

    public async Task StopPollingAsync()
    {
        CancellationTokenSource? cts;
        Task? pollTask;
        IPortSession? session;

        lock (_stateLock)
        {
            cts = _pollCts;
            pollTask = _pollTask;
            session = _polledSession;
            _pollCts = null;
            _pollTask = null;
            _polledSession = null;
            _status = _status with { IsPolling = false };
        }

        if (session is not null)
        {
            session.StateChanged -= OnPolledSessionStateChanged;
        }

        CancelQuietly(cts);

        if (pollTask is not null)
        {
            try
            {
                await pollTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        RaiseStatusChanged();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopPollingAsync().ConfigureAwait(false);

        PendingWaiter? waiter;
        lock (_stateLock)
        {
            waiter = _waiter;
            _waiter = null;
        }

        waiter?.Tcs.TrySetCanceled();

        // Drain any in-flight transaction before disposing _txLock and _decoder.
        await _txLock.WaitAsync().ConfigureAwait(false);
        _txLock.Release();

        _decoder.Dispose();
        _txLock.Dispose();
    }

    private async Task RunPollLoopAsync(
        IPortSession session,
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        int intervalMs,
        int timeoutMs,
        CancellationTokenSource ownerCts,
        CancellationToken ct)
    {
        using var consumerLease = _decoder.AcquireConsumer();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (session.State != SessionState.Connected)
                {
                    break;
                }

                await ReadOnceAsync(session, slaveId, functionCode, startAddress, quantity, timeoutMs, ct)
                    .ConfigureAwait(false);

                if (ct.IsCancellationRequested || session.State != SessionState.Connected)
                {
                    break;
                }

                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Normal cancellation or teardown.
        }
        finally
        {
            var shouldNotify = false;
            IPortSession? detachSession = null;
            lock (_stateLock)
            {
                if (ReferenceEquals(_pollCts, ownerCts))
                {
                    _pollCts = null;
                    _pollTask = null;
                    detachSession = _polledSession;
                    _polledSession = null;
                    if (_status.IsPolling)
                    {
                        _status = _status with { IsPolling = false };
                        shouldNotify = true;
                    }
                }
            }

            if (detachSession is not null)
            {
                detachSession.StateChanged -= OnPolledSessionStateChanged;
            }

            ownerCts.Dispose();

            if (shouldNotify)
            {
                RaiseStatusChanged();
            }
        }
    }

    private void OnPolledSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        if (e.NewState != SessionState.Connected)
        {
            CancellationTokenSource? cts;
            lock (_stateLock)
            {
                cts = _pollCts;
            }

            CancelQuietly(cts);
        }
    }

    private void RaiseStatusChanged() => StatusChanged?.Invoke(this, Status);

    private static void CancelQuietly(CancellationTokenSource? cts)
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
        }
    }
}
