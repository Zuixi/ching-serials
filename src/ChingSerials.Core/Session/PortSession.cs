using System.Text;
using System.Threading.Channels;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Session;

public sealed class PortSession : IPortSession
{
    public const int DefaultRawChannelCapacity = 256;
    private const int ReadBufferBytes = 4096;

    private readonly ISerialTransportFactory _transportFactory;
    private readonly IPortDiscoveryService _discovery;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly IRawFrameStore _frames;
    private readonly TrafficCounterTap _trafficCounter;
    private readonly ReconnectCoordinator _reconnectCoordinator;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    // Serializes transport writes and TX commit so wire order and TX SequenceId order always agree.
    // Held only across WriteAsync + CommitFrame; never across tap fan-out (Z4).
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _stateLock = new();
    private readonly Lock _emitLock = new();
    private readonly Lock _txByteTapLock = new();
    private readonly Queue<DataFrame> _tapDeliveryQueue = new();
    private readonly Queue<RawByteChunk> _txByteTapQueue = new();
    private readonly int _rawChannelCapacity;
    private readonly Func<CancellationToken, Task>? _beforePipelineReadHook;

    private ISerialTransport? _transport;
    private CancellationTokenSource? _activeConnectCts;
    private CancellationTokenSource? _readLoopCts;
    private CancellationTokenSource? _pipelineCts;
    private CancellationTokenSource? _framingWakeCts;
    private Channel<RawChunk>? _rawChannel;
    private Task? _readLoopTask;
    private Task? _pipelineTask;
    private bool _pipelineActive;
    private bool _isDeliveringTaps;
    private bool _isDeliveringTxByteTaps;

    private SessionState _state = SessionState.Disconnected;
    private PortDescriptor? _currentPort;
    private SerialConfig _currentConfig = new();
    private FramingOptions _framingOptions = new();
    private ReceiveViewMode _activeViewMode = ReceiveViewMode.Text;
    private int _framingVersion;
    private PinSignals _currentPins;
    private bool _autoReconnectEnabled = true;
    private Func<PortDescriptor, bool>? _reconnectPortClaimer;
    private long _sequenceId;
    private ISessionTap[] _taps = [];
    private ISessionByteTap[] _byteTaps = [];
    private volatile bool _disposed;

    public PortSession(
        ISerialTransportFactory transportFactory,
        IPortDiscoveryService discovery,
        IChecksumRegistry checksumRegistry)
        : this(
            transportFactory,
            discovery,
            checksumRegistry,
            new RawFrameStore(),
            DefaultRawChannelCapacity,
            reconnectSettleDelay: null,
            reconnectBackoffDelays: null,
            beforePipelineReadHook: null)
    {
    }

    internal PortSession(
        ISerialTransportFactory transportFactory,
        IPortDiscoveryService discovery,
        IChecksumRegistry checksumRegistry,
        IRawFrameStore frameStore,
        int rawChannelCapacity = DefaultRawChannelCapacity,
        TimeSpan? reconnectSettleDelay = null,
        TimeSpan[]? reconnectBackoffDelays = null,
        Func<CancellationToken, Task>? beforePipelineReadHook = null)
    {
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(checksumRegistry);
        ArgumentNullException.ThrowIfNull(frameStore);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rawChannelCapacity);

        _transportFactory = transportFactory;
        _discovery = discovery;
        _checksumRegistry = checksumRegistry;
        _frames = frameStore;
        _trafficCounter = new TrafficCounterTap();
        _rawChannelCapacity = rawChannelCapacity;
        _beforePipelineReadHook = beforePipelineReadHook;
        _reconnectCoordinator = new ReconnectCoordinator(
            discovery,
            TryReconnectMatchedPortAsync,
            reconnectSettleDelay,
            reconnectBackoffDelays);
    }

    public SessionState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public PortDescriptor? CurrentPort
    {
        get
        {
            lock (_stateLock)
            {
                return _currentPort;
            }
        }
    }

    public SerialConfig CurrentConfig
    {
        get
        {
            lock (_stateLock)
            {
                return _currentConfig;
            }
        }
    }

    public FramingOptions FramingOptions
    {
        get
        {
            lock (_stateLock)
            {
                return _framingOptions;
            }
        }
    }

    public PinSignals CurrentPins
    {
        get
        {
            lock (_stateLock)
            {
                return _currentPins;
            }
        }
    }

    internal bool HasActiveFramingWakeCts
    {
        get
        {
            lock (_stateLock)
            {
                return _framingWakeCts is not null;
            }
        }
    }

    public IRawFrameStore Frames => _frames;

    public TrafficSnapshot Traffic => _trafficCounter.GetSnapshot();

    public bool AutoReconnectEnabled
    {
        get
        {
            lock (_stateLock)
            {
                return _autoReconnectEnabled;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _autoReconnectEnabled = value;
            }
        }
    }

    public Func<PortDescriptor, bool>? ReconnectPortClaimer
    {
        get
        {
            lock (_stateLock)
            {
                return _reconnectPortClaimer;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _reconnectPortClaimer = value;
            }
        }
    }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public event EventHandler<PinSignals>? PinChanged;

    public async Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(config);

        // Abort any prior slow OpenAsync (e.g., Bluetooth SPP) immediately when switching ports.
        CancelActiveConnect();

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _lifecycleLock.WaitAsync(waitCts.Token);

        CancellationTokenSource? connectCts = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _reconnectCoordinator.Stop();
            await StopPipelineAndTransportLockedAsync();

            connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            lock (_stateLock)
            {
                _currentPort = port;
                _currentConfig = config;
                _activeConnectCts = connectCts;
            }

            TransitionState(SessionState.Connecting, port);
            await OpenTransportAndStartLoopsLockedAsync(port, config, restorePins: null, connectCts.Token);

            TransitionState(SessionState.Connected, port);
            EmitMarker($"marker:connected:{port.PortName}");
        }
        catch (OperationCanceledException)
        {
            await StopPipelineAndTransportLockedAsync();
            TransitionState(SessionState.Disconnected, port);
            throw;
        }
        catch (SerialTransportException ex)
        {
            await StopPipelineAndTransportLockedAsync();
            TransitionState(SessionState.Disconnected, port);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(ex.Kind, ex.Message));
            throw;
        }
        catch (Exception ex)
        {
            await StopPipelineAndTransportLockedAsync();
            TransitionState(SessionState.Disconnected, port);
            var kind = SerialErrorClassifier.Classify(ex);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(kind, ex.Message));
            throw new SerialTransportException(kind, ex.Message, ex);
        }
        finally
        {
            if (connectCts is not null)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeConnectCts, connectCts))
                    {
                        _activeConnectCts = null;
                    }
                }

                connectCts.Dispose();
            }

            _lifecycleLock.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        // Cancel any in-flight OpenAsync before waiting on _lifecycleLock so Disconnect never blocks behind a slow open.
        CancelActiveConnect();

        await _lifecycleLock.WaitAsync(ct);

        try
        {
            if (_disposed)
            {
                return;
            }

            _reconnectCoordinator.Stop();

            var wasConnectedOrReconnecting = State != SessionState.Disconnected;
            var port = CurrentPort;

            await StopPipelineAndTransportLockedAsync();
            TransitionState(SessionState.Disconnected, port);

            if (wasConnectedOrReconnecting)
            {
                EmitMarker("marker:disconnected");
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public Task SendAsync(SendRequest request, CancellationToken ct = default) =>
        SendWithResultAsync(request, ct);

    public async Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_disposed)
        {
            throw new SerialTransportException(
                SerialErrorKind.PortNotFound,
                "Cannot send data while serial session is not connected.");
        }

        byte[] basePayload;
        if (request.Format == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(request.RawInput);
            if (!parsed.IsSuccess)
            {
                var detail = $"Invalid hex input ({parsed.ErrorCode}) at position {parsed.ErrorPosition}.";
                ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(SerialErrorKind.InvalidConfig, detail));
                throw new SerialTransportException(SerialErrorKind.InvalidConfig, detail);
            }

            basePayload = parsed.Bytes;
        }
        else if (request.Format == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(request.RawInput, request.Encoding);
            if (!parsed.IsSuccess)
            {
                var detail = $"Invalid mixed payload ({parsed.ErrorCode}) at position {parsed.ErrorPosition}.";
                ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(SerialErrorKind.InvalidConfig, detail));
                throw new SerialTransportException(SerialErrorKind.InvalidConfig, detail);
            }

            basePayload = parsed.Bytes;
        }
        else
        {
            var encoding = EncodingRegistry.GetEncoding(request.Encoding);
            basePayload = encoding.GetBytes(request.RawInput ?? string.Empty);
        }

        var withLineEnding = LineEndingHelper.Append(basePayload, request.LineEnding);
        byte[] finalPayload = withLineEnding;

        if (!string.IsNullOrWhiteSpace(request.ChecksumProviderId))
        {
            var provider = _checksumRegistry.FindById(request.ChecksumProviderId);
            if (provider is null)
            {
                var detail = $"Unknown checksum provider '{request.ChecksumProviderId}'.";
                ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(SerialErrorKind.InvalidConfig, detail));
                throw new SerialTransportException(SerialErrorKind.InvalidConfig, detail);
            }

            var checksum = provider.Compute(withLineEnding);
            if (!checksum.IsEmpty)
            {
                finalPayload = new byte[withLineEnding.Length + checksum.Length];
                Buffer.BlockCopy(withLineEnding, 0, finalPayload, 0, withLineEnding.Length);
                checksum.Span.CopyTo(finalPayload.AsSpan(withLineEnding.Length));
            }
        }

        return await SendRawWithResultAsync(finalPayload, request.Origin, ct).ConfigureAwait(false);
    }

    public Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default) =>
        SendRawWithResultAsync(payload, FrameOrigin.User, ct);

    public async Task<SendOutcome> SendRawWithResultAsync(
        ReadOnlyMemory<byte> payload,
        FrameOrigin origin = FrameOrigin.User,
        CancellationToken ct = default)
    {
        ISerialTransport? transport;
        lock (_stateLock)
        {
            if (_disposed || _state != SessionState.Connected || _transport is null || !_transport.IsOpen)
            {
                throw new SerialTransportException(
                    SerialErrorKind.PortNotFound,
                    "Cannot send data while serial session is not connected.");
            }

            transport = _transport;
        }

        ct.ThrowIfCancellationRequested();

        if (payload.IsEmpty)
        {
            return new SendOutcome(0, 0);
        }

        var ownedBytes = payload.ToArray();
        var shouldDrain = false;
        var shouldDrainTxByteTaps = false;
        var abortMarker = false;
        long sequenceId = 0;
        var txTimestamp = DateTimeOffset.Now;
        var txBaudRate = CurrentConfig.BaudRate;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var writeStarted = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                writeStarted = true;
                await transport.WriteAsync(ownedBytes, ct).ConfigureAwait(false);

                // Commit and enqueue while _writeLock still orders this write against concurrent
                // writers; all tap & byte-tap fan-out executes strictly after _writeLock is released (Z4).
                txTimestamp = DateTimeOffset.Now;
                shouldDrain = CommitFrame(
                    FrameDirection.Tx,
                    ownedBytes,
                    txTimestamp,
                    origin,
                    out sequenceId);

                shouldDrainTxByteTaps = EnqueueTxByteTap(
                    new RawByteChunk(txTimestamp, FrameDirection.Tx, ownedBytes, txBaudRate));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                abortMarker = writeStarted && origin == FrameOrigin.Mcp;
                throw;
            }
            catch (OperationCanceledException ex)
            {
                abortMarker = writeStarted && origin == FrameOrigin.Mcp;
                throw new SerialTransportException(
                    SerialErrorKind.PortNotFound,
                    "Serial port was closed while sending data.",
                    ex);
            }
            catch (ObjectDisposedException ex)
            {
                abortMarker = writeStarted && origin == FrameOrigin.Mcp;
                throw new SerialTransportException(
                    SerialErrorKind.PortNotFound,
                    "Serial port was closed while sending data.",
                    ex);
            }
            catch (SerialTransportException ex)
            {
                abortMarker = writeStarted && origin == FrameOrigin.Mcp;
                ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(ex.Kind, ex.Message));
                throw;
            }
        }
        finally
        {
            var shouldDrainAbort = false;
            if (abortMarker)
            {
                // Commit marker:tx_aborted BEFORE releasing _writeLock so a waiting writer cannot
                // overtake it and invert sequence order in RawFrameStore / taps.
                var markerBytes = Encoding.UTF8.GetBytes($"marker:tx_aborted:{ownedBytes.Length}");
                shouldDrainAbort = CommitFrame(FrameDirection.Marker, markerBytes, DateTimeOffset.Now, FrameOrigin.Mcp, out _);
            }

            _writeLock.Release();

            if (shouldDrainAbort)
            {
                DrainTaps();
            }
        }

        if (shouldDrain)
        {
            DrainTaps();
        }

        if (shouldDrainTxByteTaps)
        {
            DrainTxByteTaps();
        }

        return new SendOutcome(sequenceId, ownedBytes.Length);
    }

    public void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown)
    {
        var payload = Encoding.UTF8.GetBytes(markerText ?? string.Empty);
        if (CommitFrame(FrameDirection.Marker, payload, DateTimeOffset.Now, origin, out _))
        {
            DrainTaps();
        }
    }

    public void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode)
    {
        ArgumentNullException.ThrowIfNull(options);

        CancellationTokenSource? wakeToCancel;
        lock (_stateLock)
        {
            _framingOptions = options;
            _activeViewMode = activeViewMode;
            _framingVersion++;
            wakeToCancel = _framingWakeCts;
        }

        try
        {
            wakeToCancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Pipeline stopped concurrently.
        }
    }

    public void SetDtr(bool enabled)
    {
        ISerialTransport? transport;
        lock (_stateLock)
        {
            transport = _transport;
        }

        transport?.SetDtr(enabled);
    }

    public void SetRts(bool enabled)
    {
        ISerialTransport? transport;
        lock (_stateLock)
        {
            transport = _transport;
        }

        transport?.SetRts(enabled);
    }

    public async Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default)
    {
        ISerialTransport? transport;
        lock (_stateLock)
        {
            if (_disposed || _state != SessionState.Connected || _transport is null || !_transport.IsOpen)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial session is not connected.");
            }

            transport = _transport;
        }

        try
        {
            await transport.SendBreakAsync(durationMs, ct);
        }
        catch (ObjectDisposedException ex)
        {
            throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port was closed during break.", ex);
        }
    }

    public void ClearFrames() => _frames.Clear();

    public void ResetCounters() => _trafficCounter.Reset();

    public void AttachTap(ISessionTap tap)
    {
        ArgumentNullException.ThrowIfNull(tap);

        lock (_stateLock)
        {
            var current = _taps;
            var updated = new List<ISessionTap>(current.Length + 1);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tap.Id, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            updated.Add(tap);
            Volatile.Write(ref _taps, [.. updated]);
        }
    }

    public void DetachTap(string tapId)
    {
        if (string.IsNullOrWhiteSpace(tapId))
        {
            return;
        }

        lock (_stateLock)
        {
            var current = _taps;
            if (current.Length == 0)
            {
                return;
            }

            var updated = new List<ISessionTap>(current.Length);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tapId, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            Volatile.Write(ref _taps, [.. updated]);
        }
    }

    public void AttachByteTap(ISessionByteTap tap)
    {
        ArgumentNullException.ThrowIfNull(tap);

        lock (_stateLock)
        {
            var current = _byteTaps;
            var updated = new List<ISessionByteTap>(current.Length + 1);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tap.Id, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            updated.Add(tap);
            Volatile.Write(ref _byteTaps, [.. updated]);
        }
    }

    public void DetachByteTap(string tapId)
    {
        if (string.IsNullOrWhiteSpace(tapId))
        {
            return;
        }

        lock (_stateLock)
        {
            var current = _byteTaps;
            if (current.Length == 0)
            {
                return;
            }

            var updated = new List<ISessionByteTap>(current.Length);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tapId, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            Volatile.Write(ref _byteTaps, [.. updated]);
        }
    }

    private bool EnqueueTxByteTap(in RawByteChunk chunk)
    {
        if (chunk.Bytes.IsEmpty)
        {
            return false;
        }

        lock (_txByteTapLock)
        {
            if (!_isDeliveringTxByteTaps && Volatile.Read(ref _byteTaps).Length == 0)
            {
                return false;
            }

            _txByteTapQueue.Enqueue(chunk);
            if (_isDeliveringTxByteTaps)
            {
                return false;
            }

            _isDeliveringTxByteTaps = true;
            return true;
        }
    }

    /// <summary>Single-drainer trampoline for TX byte taps: preserves wire-write order outside _writeLock (Z4).</summary>
    private void DrainTxByteTaps()
    {
        var drainedToEmpty = false;
        try
        {
            while (true)
            {
                RawByteChunk next;
                lock (_txByteTapLock)
                {
                    if (!_txByteTapQueue.TryDequeue(out next))
                    {
                        _isDeliveringTxByteTaps = false;
                        drainedToEmpty = true;
                        break;
                    }
                }

                DeliverByteTaps(in next);
            }
        }
        finally
        {
            if (!drainedToEmpty)
            {
                lock (_txByteTapLock)
                {
                    _isDeliveringTxByteTaps = false;
                }
            }
        }
    }

    private void DeliverByteTaps(in RawByteChunk chunk)
    {
        var taps = Volatile.Read(ref _byteTaps);
        if (taps.Length == 0 || chunk.Bytes.IsEmpty)
        {
            return;
        }

        foreach (var tap in taps)
        {
            if (!tap.IsEnabled)
            {
                continue;
            }

            try
            {
                tap.OnBytes(in chunk);
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(
                    this,
                    new SessionErrorEventArgs(
                        SerialErrorKind.Unknown,
                        $"Byte tap '{tap.Id}' failed: {ex.Message}"));
            }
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

        // Cancel any in-flight ConnectAsync/OpenAsync before awaiting _lifecycleLock so app shutdown never hangs.
        CancelSafely(_disposeCts);
        CancelActiveConnect();
        _reconnectCoordinator.Dispose();

        await _lifecycleLock.WaitAsync();
        try
        {
            await StopPipelineAndTransportLockedAsync();
            lock (_stateLock)
            {
                _state = SessionState.Disconnected;
            }

            Volatile.Write(ref _taps, []);
        }
        finally
        {
            _lifecycleLock.Release();
            // Do not dispose _lifecycleLock or _disposeCts: neither allocates an unmanaged WaitHandle,
            // and leaving them undisposed prevents concurrent teardown/connect races from hitting ODE
            // or orphaning SemaphoreSlim async waiters.
        }
    }

    private async Task OpenTransportAndStartLoopsLockedAsync(
        PortDescriptor port,
        SerialConfig config,
        (bool Dtr, bool Rts)? restorePins,
        CancellationToken ct)
    {
        var transport = _transportFactory.Create();
        try
        {
            var effectiveConfig = restorePins is { } pins
                ? config with { InitialDtr = pins.Dtr, InitialRts = pins.Rts }
                : config;

            await transport.OpenAsync(port.PortName, effectiveConfig, ct);

            transport.PinChanged += OnTransportPinChanged;
            var initialPins = transport.CurrentPins;

            var rawChannel = Channel.CreateBounded<RawChunk>(new BoundedChannelOptions(_rawChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            });

            var readLoopCts = new CancellationTokenSource();
            var pipelineCts = new CancellationTokenSource();
            var framingWakeCts = new CancellationTokenSource();

            lock (_stateLock)
            {
                _transport = transport;
                _currentPort = port;
                _currentConfig = effectiveConfig;
                _currentPins = initialPins;
                _rawChannel = rawChannel;
                _readLoopCts = readLoopCts;
                _pipelineCts = pipelineCts;
                _framingWakeCts = framingWakeCts;
                _pipelineActive = true;
            }

            PinChanged?.Invoke(this, initialPins);

            _pipelineTask = Task.Run(
                () => RunSessionPipelineAsync(rawChannel.Reader, pipelineCts.Token),
                CancellationToken.None);
            _readLoopTask = Task.Run(
                () => RunSerialReadLoopAsync(transport, rawChannel.Writer, readLoopCts.Token),
                CancellationToken.None);
        }
        catch
        {
            transport.PinChanged -= OnTransportPinChanged;
            await transport.DisposeAsync();
            throw;
        }
    }

    private async Task RunSerialReadLoopAsync(
        ISerialTransport transport,
        ChannelWriter<RawChunk> writer,
        CancellationToken ct)
    {
        var readBuffer = new byte[ReadBufferBytes];
        long chunkSeq = 0;
        long endByteOffset = 0;
        var lastTimestamp = DateTimeOffset.MinValue;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var bytesRead = await transport.ReadAsync(readBuffer, ct);
                if (bytesRead <= 0)
                {
                    continue;
                }

                var timestamp = DateTimeOffset.Now;
                if (timestamp < lastTimestamp)
                {
                    timestamp = lastTimestamp;
                }
                else
                {
                    lastTimestamp = timestamp;
                }

                var owned = new byte[bytesRead];
                Buffer.BlockCopy(readBuffer, 0, owned, 0, bytesRead);

                chunkSeq++;
                endByteOffset += bytesRead;

                // DropOldest channel: TryWrite never blocks the read loop.
                writer.TryWrite(new RawChunk(chunkSeq, endByteOffset, owned, timestamp));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown path.
        }
        catch (SerialTransportException ex)
        {
            if (!ct.IsCancellationRequested && !_disposed)
            {
                await HandleUnexpectedDisconnectAsync(transport, ex, ct);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && !_disposed)
            {
                var kind = SerialErrorClassifier.Classify(ex, duringActiveIo: true, isWrite: false);
                await HandleUnexpectedDisconnectAsync(
                    transport,
                    new SerialTransportException(kind, ex.Message, ex),
                    ct);
            }
        }
    }

    private async Task RunSessionPipelineAsync(ChannelReader<RawChunk> reader, CancellationToken ct)
    {
        var (framer, version) = CreateFramerSnapshot();
        long lastChunkSeq = 0;
        long lastEndByteOffset = 0;

        void EmitRx(ReadOnlyMemory<byte> payload, DateTimeOffset ts) =>
            EmitFrame(FrameDirection.Rx, payload, ts);

        void ProcessChunk(in RawChunk chunk)
        {
            if (chunk.ChunkSeq > lastChunkSeq + 1)
            {
                var droppedBytes = chunk.EndByteOffset - chunk.Bytes.Length - lastEndByteOffset;
                if (framer.HasPendingData)
                {
                    framer.Flush(EmitRx);
                }

                if (droppedBytes > 0)
                {
                    EmitMarker($"marker:data_loss:{droppedBytes}");
                }
            }

            lastChunkSeq = chunk.ChunkSeq;
            lastEndByteOffset = chunk.EndByteOffset;

            DeliverByteTaps(new RawByteChunk(chunk.Timestamp, FrameDirection.Rx, chunk.Bytes, CurrentConfig.BaudRate));
            framer.Feed(chunk.Bytes, chunk.Timestamp, EmitRx);
        }

        try
        {
            while (true)
            {
                if (_beforePipelineReadHook is not null)
                {
                    await _beforePipelineReadHook(ct);
                }

                CheckAndSwapFramerIfNeeded(ref framer, ref version, EmitRx);

                if (reader.TryRead(out var chunk))
                {
                    ProcessChunk(in chunk);
                    continue;
                }

                if (reader.Completion.IsCompleted)
                {
                    break;
                }

                var wakeToken = RefreshWakeToken(ct);
                var delay = framer.NextFlushDelay;

                if (framer.HasPendingData && delay is { } flushDelay)
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, wakeToken);
                    timeoutCts.CancelAfter(flushDelay);

                    try
                    {
                        var hasData = await reader.WaitToReadAsync(timeoutCts.Token);
                        if (!hasData)
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (wakeToken.IsCancellationRequested)
                        {
                            CheckAndSwapFramerIfNeeded(ref framer, ref version, EmitRx);
                        }
                        else
                        {
                            framer.Flush(EmitRx);
                        }
                    }
                }
                else
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, wakeToken);
                    try
                    {
                        var hasData = await reader.WaitToReadAsync(waitCts.Token);
                        if (!hasData)
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && wakeToken.IsCancellationRequested)
                    {
                        CheckAndSwapFramerIfNeeded(ref framer, ref version, EmitRx);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path.
        }
        finally
        {
            // Drain any chunks already buffered before shutdown cancellation took effect
            // (without re-invoking _beforePipelineReadHook), then flush any trailing partial frame.
            while (reader.TryRead(out var remainingChunk))
            {
                ProcessChunk(in remainingChunk);
            }

            if (framer.HasPendingData)
            {
                framer.Flush(EmitRx);
            }
        }
    }

    private async Task HandleUnexpectedDisconnectAsync(
        ISerialTransport failedTransport,
        SerialTransportException ex,
        CancellationToken readLoopCt)
    {
        if (_disposed || readLoopCt.IsCancellationRequested)
        {
            return;
        }

        // Wait using the read loop's own token so StopPipelineAndTransportLockedAsync (which cancels
        // readLoopCts while holding _lifecycleLock and awaiting readLoopTask) can never deadlock.
        try
        {
            await _lifecycleLock.WaitAsync(readLoopCt);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_disposed || readLoopCt.IsCancellationRequested || !ReferenceEquals(_transport, failedTransport))
            {
                return;
            }

            var port = CurrentPort;
            var config = CurrentConfig;
            var pins = CurrentPins;
            var shouldReconnect = AutoReconnectEnabled
                && ex.Kind == SerialErrorKind.DeviceRemoved
                && port is not null;

            await StopPipelineAndTransportLockedAsync(skipAwaitingReadLoop: true);

            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(ex.Kind, ex.Message));

            if (shouldReconnect && port is not null)
            {
                EmitMarker($"marker:device_removed:{port.PortName}");
                // Subscribe to discovery BEFORE transitioning to Reconnecting so rapid arrival events are never missed.
                _reconnectCoordinator.Start(new ReconnectContext(port, config, pins.Dtr, pins.Rts));
                TransitionState(SessionState.Reconnecting, port);
            }
            else
            {
                EmitMarker("marker:disconnected");
                TransitionState(SessionState.Disconnected, port);
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task<bool> TryReconnectMatchedPortAsync(
        PortDescriptor matchedPort,
        ReconnectContext context,
        int attempt,
        CancellationToken ct)
    {
        if (_disposed)
        {
            return false;
        }

        using var linkedCt = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _lifecycleLock.WaitAsync(linkedCt.Token);

        try
        {
            if (_disposed || State != SessionState.Reconnecting)
            {
                return false;
            }

            // Lock ordering: _lifecycleLock -> _stateLock (never reversed; _stateLock is never held across awaits).
            var claimer = ReconnectPortClaimer;
            if (claimer is not null)
            {
                bool claimed;
                try
                {
                    claimed = claimer(matchedPort);
                }
                catch (Exception ex)
                {
                    _reconnectCoordinator.Stop();
                    ErrorOccurred?.Invoke(
                        this,
                        new SessionErrorEventArgs(
                            SerialErrorKind.Unknown,
                            $"Reconnect port claimer failed for '{matchedPort.PortName}': {ex.Message}"));
                    EmitMarker("marker:disconnected");
                    TransitionState(SessionState.Disconnected, context.TargetPort);
                    return false;
                }

                if (!claimed)
                {
                    _reconnectCoordinator.Stop();
                    EmitMarker("marker:disconnected");
                    TransitionState(SessionState.Disconnected, context.TargetPort);
                    return false;
                }
            }

            TransitionState(SessionState.Connecting, matchedPort, attempt);
            try
            {
                await OpenTransportAndStartLoopsLockedAsync(
                    matchedPort,
                    context.Config,
                    restorePins: (context.ActiveDtr, context.ActiveRts),
                    linkedCt.Token);

                TransitionState(SessionState.Connected, matchedPort, attempt);
                EmitMarker($"marker:reconnected:{matchedPort.PortName}");
                return true;
            }
            catch (OperationCanceledException)
            {
                await StopPipelineAndTransportLockedAsync();
                throw;
            }
            catch (Exception ex)
            {
                await StopPipelineAndTransportLockedAsync();
                var kind = SerialErrorClassifier.Classify(ex);
                ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(kind, ex.Message));
                TransitionState(SessionState.Reconnecting, context.TargetPort, attempt);
                return false;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopPipelineAndTransportLockedAsync(bool skipAwaitingReadLoop = false)
    {
        ISerialTransport? transport;
        CancellationTokenSource? readLoopCts;
        CancellationTokenSource? pipelineCts;
        CancellationTokenSource? wakeCts;
        Channel<RawChunk>? rawChannel;
        Task? readLoopTask;
        Task? pipelineTask;

        lock (_stateLock)
        {
            _pipelineActive = false;
            transport = _transport;
            _transport = null;
            readLoopCts = _readLoopCts;
            _readLoopCts = null;
            pipelineCts = _pipelineCts;
            _pipelineCts = null;
            wakeCts = _framingWakeCts;
            _framingWakeCts = null;
            rawChannel = _rawChannel;
            _rawChannel = null;
            readLoopTask = _readLoopTask;
            _readLoopTask = null;
            pipelineTask = _pipelineTask;
            _pipelineTask = null;
        }

        // Strict shutdown order (Spec 04):
        // 1. Cancel and await Serial Read Loop exit.
        CancelSafely(readLoopCts);
        if (!skipAwaitingReadLoop && readLoopTask is not null)
        {
            try
            {
                await readLoopTask;
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        // 2. Complete channel, cancel pipeline/wake tokens (so hooks or waits unblock), and drain/stop Session Pipeline task.
        rawChannel?.Writer.TryComplete();
        CancelSafely(pipelineCts);
        CancelSafely(wakeCts);
        if (pipelineTask is not null)
        {
            try
            {
                await pipelineTask;
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        // 3. Close and dispose ISerialTransport only after no read is racing.
        if (transport is not null)
        {
            transport.PinChanged -= OnTransportPinChanged;
            await transport.CloseAsync(CancellationToken.None);
            await transport.DisposeAsync();
        }

        readLoopCts?.Dispose();
        pipelineCts?.Dispose();
        wakeCts?.Dispose();
    }

    private (IPacketFramer Framer, int Version) CreateFramerSnapshot()
    {
        lock (_stateLock)
        {
            return (PacketFramerFactory.Create(_framingOptions, _activeViewMode), _framingVersion);
        }
    }

    private void CheckAndSwapFramerIfNeeded(
        ref IPacketFramer currentFramer,
        ref int currentVersion,
        Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        FramingOptions options;
        ReceiveViewMode viewMode;
        int latestVersion;

        lock (_stateLock)
        {
            latestVersion = _framingVersion;
            if (latestVersion == currentVersion)
            {
                return;
            }

            options = _framingOptions;
            viewMode = _activeViewMode;
        }

        if (currentFramer.HasPendingData)
        {
            currentFramer.Flush(emit);
        }

        currentFramer = PacketFramerFactory.Create(options, viewMode);
        currentVersion = latestVersion;
    }

    private CancellationToken RefreshWakeToken(CancellationToken pipelineToken)
    {
        lock (_stateLock)
        {
            if (!_pipelineActive || _disposed || pipelineToken.IsCancellationRequested)
            {
                return CancellationToken.None;
            }

            if (_framingWakeCts is null || _framingWakeCts.IsCancellationRequested)
            {
                _framingWakeCts?.Dispose();
                _framingWakeCts = new CancellationTokenSource();
            }

            return _framingWakeCts.Token;
        }
    }

    private void EmitMarker(string markerText) =>
        EmitFrame(FrameDirection.Marker, Encoding.UTF8.GetBytes(markerText), DateTimeOffset.Now);

    private void EmitFrame(FrameDirection direction, ReadOnlyMemory<byte> payload, DateTimeOffset timestamp)
    {
        if (CommitFrame(direction, payload, timestamp, FrameOrigin.Unknown, out _))
        {
            DrainTaps();
        }
    }

    /// <summary>
    /// Phase 1 of emission: assigns the SequenceId, appends to the store, updates counters, and
    /// enqueues for tap fan-out atomically under <see cref="_emitLock"/>. Returns <see langword="true"/>
    /// when the caller claimed the single-drainer role and must call <see cref="DrainTaps"/> outside
    /// every lock.
    /// </summary>
    private bool CommitFrame(
        FrameDirection direction,
        ReadOnlyMemory<byte> payload,
        DateTimeOffset timestamp,
        FrameOrigin origin,
        out long sequenceId)
    {
        // Commit SequenceId, RawFrameStore.Append, and TrafficCounter atomically before any external
        // tap runs, then serialize tap fan-out through a single-drainer trampoline outside _emitLock:
        // - Concurrent RX/TX/Marker writers and synchronous re-entrant taps (e.g. AutoReplyTap calling
        //   SendRawAsync inside OnFrame) can never insert frames out of order into RawFrameStore.
        // - Downstream taps (e.g. FileRecorderTap) always receive frames in strict SequenceId order
        //   without holding _emitLock across external callbacks.
        lock (_emitLock)
        {
            sequenceId = ++_sequenceId;
            var frame = new DataFrame(
                sequenceId,
                timestamp,
                direction,
                payload,
                BusChannelIds.Default,
                origin);

            _frames.Append(in frame);
            _trafficCounter.OnFrame(in frame);

            if (!_isDeliveringTaps && Volatile.Read(ref _taps).Length == 0)
            {
                return false;
            }

            _tapDeliveryQueue.Enqueue(frame);
            if (_isDeliveringTaps)
            {
                return false;
            }

            _isDeliveringTaps = true;
            return true;
        }
    }

    /// <summary>Phase 2: trampoline tap fan-out, executed outside every lock.</summary>
    private void DrainTaps()
    {
        var drainedToEmpty = false;
        try
        {
            while (true)
            {
                DataFrame next;
                ISessionTap[] taps;
                lock (_emitLock)
                {
                    if (!_tapDeliveryQueue.TryDequeue(out next))
                    {
                        _isDeliveringTaps = false;
                        drainedToEmpty = true;
                        break;
                    }

                    taps = Volatile.Read(ref _taps);
                }

                for (var i = 0; i < taps.Length; i++)
                {
                    var tap = taps[i];
                    try
                    {
                        if (!tap.IsEnabled)
                        {
                            continue;
                        }

                        tap.OnFrame(in next);
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            ErrorOccurred?.Invoke(
                                this,
                                new SessionErrorEventArgs(SerialErrorKind.Unknown, $"Tap '{tap.Id}' failed: {ex.Message}"));
                        }
                        catch (Exception handlerEx)
                        {
                            System.Diagnostics.Trace.TraceError(
                                $"[ChingSerials.Core.Session] ErrorOccurred handler threw for tap '{tap.Id}': {handlerEx.Message}");
                        }
                    }
                }
            }
        }
        finally
        {
            if (!drainedToEmpty)
            {
                lock (_emitLock)
                {
                    _isDeliveringTaps = false;
                }
            }
        }
    }

    private void CancelActiveConnect()
    {
        CancellationTokenSource? connectCts;
        lock (_stateLock)
        {
            connectCts = _activeConnectCts;
        }

        CancelSafely(connectCts);
    }

    private void TransitionState(SessionState newState, PortDescriptor? port, int reconnectAttempt = 0)
    {
        SessionState oldState;
        lock (_stateLock)
        {
            oldState = _state;
            if (oldState == newState && reconnectAttempt == 0)
            {
                return;
            }

            _state = newState;
            if (port is not null)
            {
                _currentPort = port;
            }
        }

        StateChanged?.Invoke(this, new SessionStateChangedEventArgs(oldState, newState, port, reconnectAttempt));
    }

    private void OnTransportPinChanged(object? sender, PinSignals pins)
    {
        lock (_stateLock)
        {
            _currentPins = pins;
        }

        PinChanged?.Invoke(this, pins);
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
            // Ignore concurrent disposal.
        }
    }

    private readonly record struct RawChunk(
        long ChunkSeq,
        long EndByteOffset,
        byte[] Bytes,
        DateTimeOffset Timestamp);
}
