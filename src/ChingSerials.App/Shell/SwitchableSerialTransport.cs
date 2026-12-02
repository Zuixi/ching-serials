using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Transport;

namespace ChingSerials.App.Shell;

public sealed class SwitchableSerialTransport : ISerialTransport
{
    private readonly SwitchableSerialTransportFactory _owner;
    private readonly Lock _lock = new();

    private ISerialTransport? _inner;
    private string? _registeredLoopbackKey;
    private bool _disposed;

    internal SwitchableSerialTransport(SwitchableSerialTransportFactory owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    public bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return !_disposed && _inner is { IsOpen: true };
            }
        }
    }

    public string? PortName
    {
        get
        {
            lock (_lock)
            {
                return _inner?.PortName;
            }
        }
    }

    public PinSignals CurrentPins
    {
        get
        {
            lock (_lock)
            {
                return _inner?.CurrentPins ?? default;
            }
        }
    }

    public event EventHandler<PinSignals>? PinChanged;

    public async Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new SerialTransportException(SerialErrorKind.InvalidConfig, "Port name must not be empty.");
        }

        var normalizedPort = DeviceIdentityParser.NormalizePortName(portName);
        ISerialTransport? candidate = null;
        ISerialTransport? previous = null;
        string? previousLoopbackKey = null;

        try
        {
            candidate = CreateInnerTransport(normalizedPort);
            await candidate.OpenAsync(portName, config, ct);

            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                previous = _inner;
                previousLoopbackKey = _registeredLoopbackKey;

                _inner = candidate;
                candidate.PinChanged += OnInnerPinChanged;

                if (candidate is LoopbackSerialTransport loopback)
                {
                    _registeredLoopbackKey = normalizedPort;
                    _owner.RegisterActiveLoopback(normalizedPort, loopback);
                }
                else
                {
                    _registeredLoopbackKey = null;
                }

                // Ownership transferred to _inner.
                candidate = null;
            }
        }
        finally
        {
            if (candidate is not null)
            {
                await candidate.DisposeAsync();
            }
        }

        if (previous is not null)
        {
            previous.PinChanged -= OnInnerPinChanged;
            if (previousLoopbackKey is not null && previous is LoopbackSerialTransport previousLoopback)
            {
                _owner.UnregisterActiveLoopback(previousLoopbackKey, previousLoopback);
            }

            await previous.DisposeAsync();
        }
    }

    public async Task CloseAsync(CancellationToken ct = default)
    {
        ISerialTransport? inner;
        string? loopbackKey;

        lock (_lock)
        {
            inner = _inner;
            loopbackKey = _registeredLoopbackKey;
            _registeredLoopbackKey = null;
        }

        if (loopbackKey is not null && inner is LoopbackSerialTransport loopback)
        {
            _owner.UnregisterActiveLoopback(loopbackKey, loopback);
        }

        if (inner is not null)
        {
            await inner.CloseAsync(ct);
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        GetOpenInner().ReadAsync(buffer, ct);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
        GetOpenInner().WriteAsync(data, ct);

    public void SetDtr(bool enabled) => GetOpenInner().SetDtr(enabled);

    public void SetRts(bool enabled) => GetOpenInner().SetRts(enabled);

    public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) =>
        GetOpenInner().SendBreakAsync(durationMs, ct);

    public void FlushBuffers() => GetOpenInner().FlushBuffers();

    public async ValueTask DisposeAsync()
    {
        ISerialTransport? inner;
        string? loopbackKey;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            inner = _inner;
            loopbackKey = _registeredLoopbackKey;
            _inner = null;
            _registeredLoopbackKey = null;
        }

        if (inner is not null)
        {
            inner.PinChanged -= OnInnerPinChanged;
            if (loopbackKey is not null && inner is LoopbackSerialTransport loopback)
            {
                _owner.UnregisterActiveLoopback(loopbackKey, loopback);
            }

            await inner.DisposeAsync();
        }
    }

    private static ISerialTransport CreateInnerTransport(string normalizedPort) =>
        SwitchableSerialTransportFactory.IsDemoPortName(normalizedPort)
            ? new LoopbackSerialTransport
            {
                EchoWrites = true,
                LoopbackPins = true,
            }
            : new SerialPortStreamTransport();

    private ISerialTransport GetOpenInner()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _inner ?? throw new InvalidOperationException("Serial transport is not open.");
        }
    }

    private void OnInnerPinChanged(object? sender, PinSignals e) =>
        PinChanged?.Invoke(this, e);
}
