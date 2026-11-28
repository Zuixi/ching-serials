namespace ChingSerials.Core.Transport;

public sealed class SerialTransportException : Exception
{
    public SerialErrorKind Kind { get; }

    public SerialTransportException(SerialErrorKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}

public interface ISerialTransport : IAsyncDisposable
{
    bool IsOpen { get; }

    string? PortName { get; }

    PinSignals CurrentPins { get; }

    event EventHandler<PinSignals>? PinChanged;

    Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default);

    Task CloseAsync(CancellationToken ct = default);

    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default);

    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);

    void SetDtr(bool enabled);

    void SetRts(bool enabled);

    Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default);

    void FlushBuffers();
}

public interface ISerialTransportFactory
{
    ISerialTransport Create();
}
