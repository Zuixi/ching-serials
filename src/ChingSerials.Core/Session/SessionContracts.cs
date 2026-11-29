using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

public interface ISessionTap
{
    string Id { get; }

    bool IsEnabled { get; set; }

    void OnFrame(in DataFrame frame);
}

public interface IRawFrameStore
{
    int Count { get; }

    long TotalBytes { get; }

    long EvictedFrameCount { get; }

    long LatestSequenceId { get; }

    long OldestSequenceId { get; }

    int MaxFrames { get; }

    long MaxTotalBytes { get; }

    void Append(in DataFrame frame);

    int CopySince(long afterSequenceId, List<DataFrame> destination, int maxCount = 2000);

    IReadOnlyList<DataFrame> SnapshotAll();

    void SetCapacity(int maxFrames, long? maxTotalBytes = null);

    void Clear();
}

public sealed class SessionStateChangedEventArgs(
    SessionState oldState,
    SessionState newState,
    PortDescriptor? port,
    int reconnectAttempt = 0) : EventArgs
{
    public SessionState OldState { get; } = oldState;

    public SessionState NewState { get; } = newState;

    public PortDescriptor? Port { get; } = port;

    public int ReconnectAttempt { get; } = reconnectAttempt;
}

public sealed class SessionErrorEventArgs(SerialErrorKind kind, string? detail) : EventArgs
{
    public SerialErrorKind Kind { get; } = kind;

    public string? Detail { get; } = detail;
}

public interface IPortSession : IAsyncDisposable
{
    SessionState State { get; }

    PortDescriptor? CurrentPort { get; }

    SerialConfig CurrentConfig { get; }

    FramingOptions FramingOptions { get; }

    PinSignals CurrentPins { get; }

    IRawFrameStore Frames { get; }

    TrafficSnapshot Traffic { get; }

    bool AutoReconnectEnabled { get; set; }

    event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    event EventHandler<PinSignals>? PinChanged;

    Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default);

    Task DisconnectAsync(CancellationToken ct = default);

    Task SendAsync(SendRequest request, CancellationToken ct = default);

    Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default);

    void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode);

    void SetDtr(bool enabled);

    void SetRts(bool enabled);

    Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default);

    void ClearFrames();

    void ResetCounters();

    void AttachTap(ISessionTap tap);

    void DetachTap(string tapId);
}
