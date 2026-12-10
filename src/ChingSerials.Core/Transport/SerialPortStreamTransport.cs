using System.Diagnostics;
using ChingSerials.Core.Discovery.Native;
using RJCP.IO.Ports;

namespace ChingSerials.Core.Transport;

public sealed class SerialPortStreamTransportFactory : ISerialTransportFactory
{
    public ISerialTransport Create() => new SerialPortStreamTransport();
}

public sealed class SerialPortStreamTransport : ISerialTransport
{
    private const int DefaultReadBufferSize = 65536;
    private const int DefaultWriteBufferSize = 16384;
    private static int _warmedUp;

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Func<string, SerialConfig, ISerialPortStreamHandle> _streamFactory;

    private ISerialPortStreamHandle? _stream;
    private CancellationTokenSource? _closeCts;
    private SerialConfig _activeConfig = new();
    private PinSignals _currentPins;
    private string? _portName;
    private bool _isClosing;
    private volatile bool _deviceRemoved;
    private volatile bool _disposed;

    public SerialPortStreamTransport()
        : this(static (port, config) => new SerialPortStreamHandle(CreateConfiguredStream(port, config)))
    {
    }

    internal SerialPortStreamTransport(Func<string, SerialConfig, ISerialPortStreamHandle> streamFactory)
    {
        ArgumentNullException.ThrowIfNull(streamFactory);
        _streamFactory = streamFactory;
    }

    public bool IsOpen
    {
        get
        {
            lock (_stateLock)
            {
                return _stream is { IsOpen: true } && !_isClosing && !_disposed;
            }
        }
    }

    public string? PortName
    {
        get
        {
            lock (_stateLock)
            {
                return _portName;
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

    public event EventHandler<PinSignals>? PinChanged;

    /// <summary>
    /// Pre-loads the RJCP.SerialPortStream assembly graph and runs its static/type initialization
    /// on a background thread without opening any COM port or toggling DTR/RTS lines.
    /// </summary>
    public static void WarmUp()
    {
        if (Interlocked.Exchange(ref _warmedUp, 1) != 0)
        {
            return;
        }

        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            using var stream = new SerialPortStream();
            _ = stream.IsOpen;
            var elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            Trace.TraceInformation($"[ChingSerials.Core.Transport] SerialPortStream warmup completed in {elapsedMs:F1} ms.");
        }
        catch (Exception ex)
        {
            // Never allow background warmup to fault the process; first real OpenAsync will surface any real error.
            Trace.TraceWarning($"[ChingSerials.Core.Transport] SerialPortStream warmup skipped: {ex.Message}");
        }
    }

    public async Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(config);

        ValidateOpenArguments(portName, config);
        var normalizedPort = NormalizePortName(portName);

        await CloseAsync(ct);

        ISerialPortStreamHandle? candidate = null;
        CancellationTokenSource? closeCts = null;

        var openStartedAt = Stopwatch.GetTimestamp();
        try
        {
            ct.ThrowIfCancellationRequested();

            var createStartedAt = Stopwatch.GetTimestamp();
            candidate = _streamFactory(normalizedPort, config);
            var createMs = Stopwatch.GetElapsedTime(createStartedAt).TotalMilliseconds;
            closeCts = new CancellationTokenSource();

            var streamToOpen = candidate;
            // Ownership of streamToOpen transfers to the cancellation-safe opener until it completes.
            candidate = null;
            var osOpenStartedAt = Stopwatch.GetTimestamp();
            await OpenWithDeferredCleanupAsync(
                streamToOpen,
                static s => s.Open(),
                DisposeStreamSafely,
                ct);
            var osOpenMs = Stopwatch.GetElapsedTime(osOpenStartedAt).TotalMilliseconds;
            candidate = streamToOpen;

            var pinsStartedAt = Stopwatch.GetTimestamp();
            PinSignals initialPins;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    DisposeStreamSafely(candidate);
                    candidate = null;
                    closeCts.Dispose();
                    closeCts = null;
                    throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial transport was disposed during open.");
                }

                _stream = candidate;
                _closeCts = closeCts;
                _activeConfig = config;
                _portName = normalizedPort;
                _isClosing = false;
                _deviceRemoved = false;

                initialPins = ReadPinsSnapshot(candidate, config);
                _currentPins = initialPins;
                candidate.PinChanged += OnStreamPinChanged;
                candidate = null;
                closeCts = null;
            }

            var pinsMs = Stopwatch.GetElapsedTime(pinsStartedAt).TotalMilliseconds;
            var totalMs = Stopwatch.GetElapsedTime(openStartedAt).TotalMilliseconds;
            Trace.TraceInformation(
                $"[ChingSerials.Core.Transport] Opened {normalizedPort}@{config.BaudRate} in {totalMs:F1} ms (create={createMs:F1} ms, osOpen={osOpenMs:F1} ms, pins={pinsMs:F1} ms).");

            PinChanged?.Invoke(this, initialPins);
        }
        catch (OperationCanceledException)
        {
            DisposeStreamSafely(candidate);
            closeCts?.Dispose();
            throw;
        }
        catch (SerialTransportException)
        {
            DisposeStreamSafely(candidate);
            closeCts?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            DisposeStreamSafely(candidate);
            closeCts?.Dispose();

            var exists = CheckPortExists(normalizedPort);
            var kind = SerialErrorClassifier.Classify(ex, duringActiveIo: false, isWrite: false, portStillExists: exists);
            throw new SerialTransportException(kind, $"Failed to open serial port {normalizedPort}: {ex.Message}", ex);
        }
    }

    public Task CloseAsync(CancellationToken ct = default)
    {
        ISerialPortStreamHandle? streamToClose;
        CancellationTokenSource? ctsToCancel;

        lock (_stateLock)
        {
            if (_stream is null && _closeCts is null)
            {
                return Task.CompletedTask;
            }

            _isClosing = true;
            streamToClose = _stream;
            _stream = null;
            ctsToCancel = _closeCts;
            _closeCts = null;
            _portName = null;
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed during teardown race.
            }

            ctsToCancel.Dispose();
        }

        if (streamToClose is not null)
        {
            streamToClose.PinChanged -= OnStreamPinChanged;
            DisposeStreamSafely(streamToClose);
        }

        return Task.CompletedTask;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        ISerialPortStreamHandle? stream;
        CancellationTokenSource? linkedCts;
        CancellationToken closeToken;

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            stream = _stream;
            if (stream is null || !stream.IsOpen || _isClosing || _closeCts is null)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port is not open.");
            }

            closeToken = _closeCts.Token;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, closeToken);
        }

        using (linkedCts)
        {
            try
            {
                var bytesRead = await stream.ReadAsync(buffer, linkedCts.Token);
                if (bytesRead == 0)
                {
                    ct.ThrowIfCancellationRequested();

                    if (_deviceRemoved)
                    {
                        throw new SerialTransportException(
                            SerialErrorKind.DeviceRemoved,
                            "Serial device was removed.");
                    }

                    closeToken.ThrowIfCancellationRequested();

                    _deviceRemoved = true;
                    await CloseAsync(CancellationToken.None);
                    throw new SerialTransportException(
                        SerialErrorKind.DeviceRemoved,
                        "Serial stream ended unexpectedly (0 bytes read); device may have been unplugged.");
                }

                return bytesRead;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (_deviceRemoved)
            {
                throw new SerialTransportException(
                    SerialErrorKind.DeviceRemoved,
                    "Serial device was removed.",
                    ex);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SerialTransportException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Serial read canceled.", ex, ct);
                }

                if (_deviceRemoved)
                {
                    throw new SerialTransportException(
                        SerialErrorKind.DeviceRemoved,
                        $"Serial device was removed: {ex.Message}",
                        ex);
                }

                if (closeToken.IsCancellationRequested || _isClosing)
                {
                    throw new OperationCanceledException("Serial read canceled during close.", ex, ct);
                }

                var kind = SerialErrorClassifier.Classify(ex, duringActiveIo: true, isWrite: false);
                if (kind == SerialErrorKind.DeviceRemoved)
                {
                    _deviceRemoved = true;
                }

                // Immediately close and release handle on unplug/read errors so Windows can reclaim the COM port name.
                await CloseAsync(CancellationToken.None);
                throw new SerialTransportException(kind, $"Serial read failed: {ex.Message}", ex);
            }
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (data.IsEmpty)
        {
            return;
        }

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            if (_disposed || _stream is null || !_stream.IsOpen || _isClosing || _closeCts is null)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port is not open.");
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _closeCts.Token);
        }

        using (linkedCts)
        {
            try
            {
                await _writeLock.WaitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port was closed.", ex);
            }

            try
            {
                ISerialPortStreamHandle? stream;
                lock (_stateLock)
                {
                    stream = _stream;
                    if (_disposed || stream is null || !stream.IsOpen || _isClosing)
                    {
                        throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port is not open.");
                    }
                }

                await stream.WriteAsync(data, linkedCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port was closed during write.", ex);
            }
            catch (ObjectDisposedException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port was closed during write.", ex);
            }
            catch (SerialTransportException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var kind = SerialErrorClassifier.Classify(ex, duringActiveIo: true, isWrite: true);
                if (kind == SerialErrorKind.DeviceRemoved)
                {
                    // Flag removal before CloseAsync cancels _closeCts so ReadAsync reports DeviceRemoved
                    // instead of mistaking close cancellation for a normal disconnect.
                    _deviceRemoved = true;
                    await CloseAsync(CancellationToken.None);
                }

                throw new SerialTransportException(kind, $"Serial write failed: {ex.Message}", ex);
            }
            finally
            {
                _writeLock.Release();
            }
        }
    }

    public void SetDtr(bool enabled)
    {
        PinSignals updated;
        lock (_stateLock)
        {
            if (_stream is null || !_stream.IsOpen || _isClosing)
            {
                return;
            }

            _stream.DtrEnable = enabled;
            updated = ReadPinsSnapshot(_stream, _activeConfig);
            _currentPins = updated;
        }

        PinChanged?.Invoke(this, updated);
    }

    public void SetRts(bool enabled)
    {
        PinSignals updated;
        lock (_stateLock)
        {
            if (_stream is null || !_stream.IsOpen || _isClosing)
            {
                return;
            }

            // Hardware flow control owns the RTS line; do not fight the UART driver.
            if (IsHardwareRtsFlowControl(_activeConfig.FlowControl))
            {
                return;
            }

            _stream.RtsEnable = enabled;
            updated = ReadPinsSnapshot(_stream, _activeConfig);
            _currentPins = updated;
        }

        PinChanged?.Invoke(this, updated);
    }

    public async Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMs);

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            if (_disposed || _stream is null || !_stream.IsOpen || _isClosing || _closeCts is null)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port is not open.");
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _closeCts.Token);
        }

        using (linkedCts)
        {
            try
            {
                await _writeLock.WaitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port was closed.", ex);
            }

            try
            {
                ISerialPortStreamHandle? stream;
                lock (_stateLock)
                {
                    stream = _stream;
                    if (_disposed || stream is null || !stream.IsOpen || _isClosing)
                    {
                        throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port is not open.");
                    }
                }

                stream.BreakState = true;
                try
                {
                    await Task.Delay(durationMs, linkedCts.Token);
                }
                finally
                {
                    try
                    {
                        if (stream.IsOpen)
                        {
                            stream.BreakState = false;
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // Stream closed concurrently during break.
                    }
                    catch (IOException)
                    {
                        // Device disconnected during break.
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port was closed during break.", ex);
            }
            catch (ObjectDisposedException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Serial port was closed during break.", ex);
            }
            finally
            {
                _writeLock.Release();
            }
        }
    }

    public void FlushBuffers()
    {
        lock (_stateLock)
        {
            if (_stream is null || !_stream.IsOpen || _isClosing)
            {
                return;
            }

            try
            {
                _stream.DiscardInBuffer();
                _stream.DiscardOutBuffer();
            }
            catch (IOException)
            {
                // Driver buffer discard may fail if device was just unplugged.
            }
            catch (ObjectDisposedException)
            {
                // Ignore if disposed concurrently.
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

        await CloseAsync();
        // Do not dispose _writeLock: SemaphoreSlim allocates no unmanaged WaitHandle unless
        // AvailableWaitHandle is accessed, and disposing it while async waiters cancel can
        // orphan the head waiter or leak raw ObjectDisposedException to racing senders.
    }

    private void OnStreamPinChanged(object? sender, EventArgs e)
    {
        PinSignals snapshot;
        lock (_stateLock)
        {
            if (_stream is null || !_stream.IsOpen || _isClosing)
            {
                return;
            }

            snapshot = ReadPinsSnapshot(_stream, _activeConfig);
            _currentPins = snapshot;
        }

        PinChanged?.Invoke(this, snapshot);
    }

    private static SerialPortStream CreateConfiguredStream(string portName, SerialConfig config)
    {
        var stream = new SerialPortStream
        {
            PortName = portName,
            BaudRate = config.BaudRate,
            DataBits = config.DataBits,
            Parity = MapParity(config.Parity),
            StopBits = MapStopBits(config.StopBits),
            Handshake = MapHandshake(config.FlowControl),
            ReadBufferSize = DefaultReadBufferSize,
            WriteBufferSize = DefaultWriteBufferSize,
            ReadTimeout = Timeout.Infinite,
            DiscardNull = false,
            DtrEnable = config.InitialDtr,
        };

        if (!IsHardwareRtsFlowControl(config.FlowControl))
        {
            stream.RtsEnable = config.InitialRts;
        }

        return stream;
    }

    private static void ValidateOpenArguments(string portName, SerialConfig config)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new SerialTransportException(SerialErrorKind.InvalidConfig, "Port name must not be empty.");
        }

        if (config.BaudRate <= 0)
        {
            throw new SerialTransportException(
                SerialErrorKind.InvalidConfig,
                $"Invalid baud rate {config.BaudRate}; baud rate must be greater than zero.");
        }

        if (config.DataBits is < 5 or > 8)
        {
            throw new SerialTransportException(
                SerialErrorKind.InvalidConfig,
                $"Invalid data bits {config.DataBits}; expected 5, 6, 7, or 8.");
        }
    }

    private static string NormalizePortName(string portName)
    {
        var trimmed = portName.Trim();
        if (trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            trimmed = trimmed[4..];
        }

        return trimmed.ToUpperInvariant();
    }

    private static bool IsHardwareRtsFlowControl(SerialFlowControl flowControl) =>
        flowControl is SerialFlowControl.RtsCts or SerialFlowControl.RtsCtsXonXoff;

    private static Parity MapParity(SerialParity parity) =>
        parity switch
        {
            SerialParity.None => Parity.None,
            SerialParity.Odd => Parity.Odd,
            SerialParity.Even => Parity.Even,
            SerialParity.Mark => Parity.Mark,
            SerialParity.Space => Parity.Space,
            _ => throw new SerialTransportException(SerialErrorKind.InvalidConfig, $"Unsupported parity: {parity}."),
        };

    private static StopBits MapStopBits(SerialStopBits stopBits) =>
        stopBits switch
        {
            SerialStopBits.One => StopBits.One,
            SerialStopBits.OnePointFive => StopBits.One5,
            SerialStopBits.Two => StopBits.Two,
            _ => throw new SerialTransportException(SerialErrorKind.InvalidConfig, $"Unsupported stop bits: {stopBits}."),
        };

    private static Handshake MapHandshake(SerialFlowControl flowControl) =>
        flowControl switch
        {
            SerialFlowControl.None => Handshake.None,
            SerialFlowControl.RtsCts => Handshake.Rts,
            SerialFlowControl.XonXoff => Handshake.XOn,
            SerialFlowControl.RtsCtsXonXoff => Handshake.RtsXOn,
            _ => throw new SerialTransportException(SerialErrorKind.InvalidConfig, $"Unsupported flow control: {flowControl}."),
        };

    private static PinSignals ReadPinsSnapshot(ISerialPortStreamHandle stream, SerialConfig config)
    {
        var rts = !IsHardwareRtsFlowControl(config.FlowControl) && stream.RtsEnable;
        return new PinSignals(
            Dtr: stream.DtrEnable,
            Rts: rts,
            Cts: stream.CtsHolding,
            Dsr: stream.DsrHolding,
            Cd: stream.CDHolding,
            Ri: stream.RingHolding);
    }

    private static bool? CheckPortExists(string normalizedPort)
    {
        try
        {
            var ports = CfgMgr32PortEnumerator.EnumeratePorts();
            return ports.Any(port => port.PortName.Equals(normalizedPort, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            // Unable to determine existence; leave classification fallback to HResult.
            return null;
        }
    }

    internal static async Task OpenWithDeferredCleanupAsync<TResource>(
        TResource resource,
        Action<TResource> openAction,
        Action<TResource> disposeAction,
        CancellationToken ct)
        where TResource : class
    {
        ct.ThrowIfCancellationRequested();

        var openTask = Task.Run(() => openAction(resource), CancellationToken.None);
        try
        {
            await openTask.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Never dispose concurrently while openAction is still running on a background thread
            // (e.g., a Bluetooth SPP CreateFile blocking for 5-15s). Dispose strictly after completion.
            _ = openTask.ContinueWith(
                static (completedTask, state) =>
                {
                    _ = completedTask.Exception;
                    var (res, dispose) = ((TResource, Action<TResource>))state!;
                    dispose(res);
                },
                (resource, disposeAction),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
        catch
        {
            // openTask itself has already completed (faulted), so synchronous cleanup is safe.
            disposeAction(resource);
            throw;
        }
    }

    private static void DisposeStreamSafely(ISerialPortStreamHandle? stream)
    {
        if (stream is null)
        {
            return;
        }

        try
        {
            if (stream.IsOpen)
            {
                stream.Close();
            }
        }
        catch (IOException)
        {
            // Expected when closing a stream whose USB device was already removed.
        }
        catch (UnauthorizedAccessException)
        {
            // Expected on certain USB-UART drivers after abrupt disconnect.
        }
        catch (ObjectDisposedException)
        {
            // Already closed.
        }
        finally
        {
            stream.Dispose();
        }
    }

    internal interface ISerialPortStreamHandle : IDisposable
    {
        bool IsOpen { get; }

        bool DtrEnable { get; set; }

        bool RtsEnable { get; set; }

        bool CtsHolding { get; }

        bool DsrHolding { get; }

        bool CDHolding { get; }

        bool RingHolding { get; }

        bool BreakState { get; set; }

        event EventHandler? PinChanged;

        void Open();

        void Close();

        ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);

        ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

        void DiscardInBuffer();

        void DiscardOutBuffer();
    }

    private sealed class SerialPortStreamHandle : ISerialPortStreamHandle
    {
        private readonly SerialPortStream _inner;

        public SerialPortStreamHandle(SerialPortStream inner)
        {
            _inner = inner;
            _inner.PinChanged += OnInnerPinChanged;
        }

        public bool IsOpen => _inner.IsOpen;

        public bool DtrEnable
        {
            get => _inner.DtrEnable;
            set => _inner.DtrEnable = value;
        }

        public bool RtsEnable
        {
            get => _inner.RtsEnable;
            set => _inner.RtsEnable = value;
        }

        public bool CtsHolding => _inner.CtsHolding;

        public bool DsrHolding => _inner.DsrHolding;

        public bool CDHolding => _inner.CDHolding;

        public bool RingHolding => _inner.RingHolding;

        public bool BreakState
        {
            get => _inner.BreakState;
            set => _inner.BreakState = value;
        }

        public event EventHandler? PinChanged;

        public void Open() => _inner.Open();

        public void Close() => _inner.Close();

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => _inner.ReadAsync(buffer, ct);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => _inner.WriteAsync(data, ct);

        public void DiscardInBuffer() => _inner.DiscardInBuffer();

        public void DiscardOutBuffer() => _inner.DiscardOutBuffer();

        public void Dispose()
        {
            _inner.PinChanged -= OnInnerPinChanged;
            _inner.Dispose();
        }

        private void OnInnerPinChanged(object? sender, SerialPinChangedEventArgs e) =>
            PinChanged?.Invoke(this, EventArgs.Empty);
    }
}
