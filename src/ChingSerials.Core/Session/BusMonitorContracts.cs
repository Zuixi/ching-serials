using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

public sealed record BusMonitorConnectOptions(
    PortDescriptor PortA,
    PortDescriptor PortB,
    SerialConfig ConfigA,
    SerialConfig? IndependentConfigB = null,
    string AliasA = "CH-A",
    string AliasB = "CH-B",
    FramingOptions? Framing = null);

public readonly record struct BusTrafficSnapshot(
    TrafficSnapshot ChannelA,
    TrafficSnapshot ChannelB,
    long CombinedRxBytes,
    long CombinedRxFrames,
    double CombinedBytesPerSecond);

public enum BusMonitorState : byte
{
    Disconnected = 0,
    Connecting,
    Monitoring,
    DegradedReconnecting,
}

public sealed class BusMonitorStateChangedEventArgs(
    BusMonitorState oldState,
    BusMonitorState newState,
    SessionState stateA,
    SessionState stateB) : EventArgs
{
    public BusMonitorState OldState { get; } = oldState;

    public BusMonitorState NewState { get; } = newState;

    public SessionState StateA { get; } = stateA;

    public SessionState StateB { get; } = stateB;
}

public interface IBusMonitorSession : IAsyncDisposable
{
    BusMonitorState State { get; }

    SessionState StateA { get; }

    SessionState StateB { get; }

    PortDescriptor? CurrentPortA { get; }

    PortDescriptor? CurrentPortB { get; }

    PinSignals CurrentPinsA { get; }

    PinSignals CurrentPinsB { get; }

    string AliasA { get; set; }

    string AliasB { get; set; }

    FramingOptions FramingOptions { get; }

    IRawFrameStore Frames { get; }

    BusTrafficSnapshot Traffic { get; }

    bool AutoReconnectEnabled { get; set; }

    /// <summary>
    /// Invoked with <c>(channelId, candidate)</c> before a returning port is opened on reconnect.
    /// Returning <see langword="false"/> aborts that slot's reconnect attempt without touching the
    /// OS handle; the surviving slot keeps its lease and handle.
    /// </summary>
    Func<byte, PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

    /// <summary>
    /// Invoked with <c>(channelId, portName)</c> when <see cref="ReconnectPortClaimer"/> claimed a
    /// candidate but opening the transport then failed, so only that slot's pending lease is released.
    /// </summary>
    Action<byte, string>? ReconnectPortReleaser { get; set; }

    event EventHandler<BusMonitorStateChangedEventArgs>? StateChanged;

    event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    event EventHandler? PinsChanged;

    Task StartAsync(BusMonitorConnectOptions options, CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);

    void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode);

    void ClearFrames();

    void ResetCounters();

    /// <summary>
    /// Commits an agent/system marker into the merged store with a fresh merged sequence id.
    /// Never touches either port, so the strictly-passive invariant is preserved.
    /// </summary>
    void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown);

    void AttachTap(ISessionTap tap);

    void DetachTap(string tapId);

    void AttachByteTap(ISessionByteTap tap) { }

    void DetachByteTap(string tapId) { }
}
