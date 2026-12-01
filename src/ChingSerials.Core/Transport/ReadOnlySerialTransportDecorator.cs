namespace ChingSerials.Core.Transport;

/// <summary>
/// Enforces the Bus Monitor strictly-passive hardware guard at the lowest I/O boundary:
/// opening never pulses DTR/RTS or asserts flow control, and every write-side operation
/// is rejected with <see cref="InvalidOperationException"/>.
/// </summary>
public sealed class ReadOnlySerialTransportDecorator : ISerialTransport
{
    public const string ReadOnlyViolationMessage = "Bus monitor transport is strictly read-only.";

    private readonly ISerialTransport _inner;

    public ReadOnlySerialTransportDecorator(ISerialTransport inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public bool IsOpen => _inner.IsOpen;

    public string? PortName => _inner.PortName;

    public PinSignals CurrentPins => _inner.CurrentPins;

    public event EventHandler<PinSignals>? PinChanged
    {
        add => _inner.PinChanged += value;
        remove => _inner.PinChanged -= value;
    }

    public Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(config);

        var sanitized = config with
        {
            InitialDtr = false,
            InitialRts = false,
            FlowControl = SerialFlowControl.None,
        };

        return _inner.OpenAsync(portName, sanitized, ct);
    }

    public Task CloseAsync(CancellationToken ct = default) => _inner.CloseAsync(ct);

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        _inner.ReadAsync(buffer, ct);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
        throw new InvalidOperationException(ReadOnlyViolationMessage);

    public void SetDtr(bool enabled) => throw new InvalidOperationException(ReadOnlyViolationMessage);

    public void SetRts(bool enabled) => throw new InvalidOperationException(ReadOnlyViolationMessage);

    public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) =>
        throw new InvalidOperationException(ReadOnlyViolationMessage);

    public void FlushBuffers() => _inner.FlushBuffers();

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>
/// Wraps an <see cref="ISerialTransportFactory"/> so every transport created for a Bus Monitor
/// internal session is read-only.
/// </summary>
internal sealed class ReadOnlySerialTransportFactory : ISerialTransportFactory
{
    private readonly ISerialTransportFactory _inner;

    public ReadOnlySerialTransportFactory(ISerialTransportFactory inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public ISerialTransport Create() => new ReadOnlySerialTransportDecorator(_inner.Create());
}
