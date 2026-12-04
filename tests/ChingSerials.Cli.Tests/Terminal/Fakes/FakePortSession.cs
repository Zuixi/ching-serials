using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli.Tests.Terminal.Fakes;

/// <summary>Hand-written <see cref="IPortSession"/> double for chord and (later) host tests.</summary>
internal sealed class FakePortSession : IPortSession
{
    public SessionState State { get; set; } = SessionState.Disconnected;

    public PortDescriptor? CurrentPort { get; set; }

    public SerialConfig CurrentConfig { get; set; } = new();

    public FramingOptions FramingOptions { get; set; } = new();

    public PinSignals CurrentPins { get; set; }

    public IRawFrameStore Frames => throw new NotSupportedException();

    public TrafficSnapshot Traffic { get; set; }

    public bool AutoReconnectEnabled { get; set; }

    public Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

    public List<bool> DtrCalls { get; } = [];

    public List<bool> RtsCalls { get; } = [];

    public int BreakCallCount { get; private set; }

    public int BreakDurationMs { get; private set; }

    public bool ThrowPortNotFoundOnBreak { get; set; }

    public SerialErrorKind? BreakErrorKind { get; set; }

    /// <summary>When set, <see cref="SetDtr"/>/<see cref="SetRts"/> silently no-op like a closed transport.</summary>
    public bool SimulateClosedTransport { get; set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged
    {
        add { }
        remove { }
    }

    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred
    {
        add { }
        remove { }
    }

    public event EventHandler<PinSignals>? PinChanged
    {
        add { }
        remove { }
    }

    public static PortDescriptor CreateDescriptor(string portName) => new(
        portName,
        $"Fake {portName}",
        $"Fake {portName}",
        null,
        null,
        null,
        null,
        false,
        new DeviceIdentity(
            $"port:{portName}",
            DeviceIdentityConfidence.PortNameOnly,
            null,
            null,
            null,
            null,
            null));

    public Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default)
    {
        CurrentPort = port;
        CurrentConfig = config;
        State = SessionState.Connected;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        State = SessionState.Disconnected;
        return Task.CompletedTask;
    }

    public Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<SendOutcome> SendRawWithResultAsync(
        ReadOnlyMemory<byte> payload,
        FrameOrigin origin = FrameOrigin.User,
        CancellationToken ct = default) => throw new NotSupportedException();

    public void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown)
    {
    }

    public Task SendAsync(SendRequest request, CancellationToken ct = default) => Task.CompletedTask;

    public Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default) =>
        Task.CompletedTask;

    public void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode)
    {
    }

    public void SetDtr(bool enabled)
    {
        DtrCalls.Add(enabled);
        if (!SimulateClosedTransport)
        {
            CurrentPins = CurrentPins with { Dtr = enabled };
        }
    }

    public void SetRts(bool enabled)
    {
        RtsCalls.Add(enabled);
        if (!SimulateClosedTransport)
        {
            CurrentPins = CurrentPins with { Rts = enabled };
        }
    }

    public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default)
    {
        BreakCallCount++;
        BreakDurationMs = durationMs;
        if (BreakErrorKind is { } errorKind)
        {
            throw new SerialTransportException(errorKind, $"fake break error: {errorKind}");
        }

        if (ThrowPortNotFoundOnBreak)
        {
            throw new SerialTransportException(SerialErrorKind.PortNotFound, "fake port gone");
        }

        return Task.CompletedTask;
    }

    public void ClearFrames()
    {
    }

    public void ResetCounters()
    {
    }

    public void AttachTap(ISessionTap tap)
    {
    }

    public void DetachTap(string tapId)
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
