using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

public interface ISessionTap
{
    string Id { get; }

    bool IsEnabled { get; set; }

    void OnFrame(in DataFrame frame);
}

/// <summary>
/// Pre-framing raw byte chunk observed directly from the serial read/write pipeline before
/// display-oriented framing (newline/idle-timeout) is applied.
/// <para>
/// Immutability contract: <see cref="Bytes"/> is read-only and never mutated or returned to a pool
/// by the session after publication; consumers must never mutate its backing memory.
/// </para>
/// </summary>
public readonly record struct RawByteChunk(
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    ReadOnlyMemory<byte> Bytes,
    int BaudRate,
    byte ChannelId = BusChannelIds.Default);

/// <summary>
/// Protocol-level passive tap that receives raw RX/TX byte chunks prior to session display framing
/// so binary protocols (e.g. Modbus RTU t3.5) stay completely decoupled from Text/HEX viewport modes.
/// Implementations must be fast, non-blocking, and strictly passive (no blocking I/O or re-entrant
/// writes back into <see cref="IPortSession"/>).
/// </summary>
public interface ISessionByteTap
{
    string Id { get; }

    bool IsEnabled { get; }

    void OnBytes(in RawByteChunk chunk);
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

    /// <summary>
    /// Copies the newest <paramref name="maxCount"/> frames in ascending <see cref="DataFrame.SequenceId"/>
    /// order. Runs in <c>O(maxCount)</c> and never copies the whole ring.
    /// </summary>
    int CopyLatest(List<DataFrame> destination, int maxCount);

    /// <summary>
    /// The <see cref="LatestSequenceId"/> captured at the most recent <see cref="Clear"/>, or
    /// <c>0</c> when the store has never been cleared.
    /// </summary>
    long ClearedThroughSequenceId { get; }

    IReadOnlyList<DataFrame> SnapshotAll();

    void SetCapacity(int maxFrames, long? maxTotalBytes = null);

    void Clear();
}

/// <summary>Result of a completed tracked write: the emitted TX frame id and exact wire byte count.</summary>
public readonly record struct SendOutcome(long SequenceId, int BytesSent);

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

    /// <summary>
    /// Optional pre-open reconnect port claimer invoked on a background thread while the session holds
    /// its internal lifecycle lock, before transitioning to <see cref="SessionState.Connecting"/> or opening
    /// the transport. Implementations must be fast and non-blocking, must not call back into
    /// <see cref="IPortSession"/> lifecycle methods (such as <see cref="DisconnectAsync"/> or
    /// <see cref="ConnectAsync"/>), and must marshal any UI updates to the UI dispatcher.
    /// </summary>
    Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

    event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    event EventHandler<PinSignals>? PinChanged;

    Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default);

    Task DisconnectAsync(CancellationToken ct = default);

    /// <summary>
    /// Tracked TX: returns the emitted TX <see cref="DataFrame.SequenceId"/> and exact wire byte count.
    /// <see cref="SendAsync"/> delegates to this method.
    /// </summary>
    Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default);

    /// <summary>
    /// Tracked raw TX. Concurrent callers are serialized so wire order and TX sequence order agree;
    /// tap fan-out never runs while the write lock is held.
    /// </summary>
    Task<SendOutcome> SendRawWithResultAsync(
        ReadOnlyMemory<byte> payload,
        FrameOrigin origin = FrameOrigin.User,
        CancellationToken ct = default);

    /// <summary>
    /// Commits a Marker frame through the same commit/drain path without touching the transport.
    /// Valid in any state (frames are retained while disconnected).
    /// </summary>
    void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown);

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

    void AttachByteTap(ISessionByteTap tap) { }

    void DetachByteTap(string tapId) { }
}

public readonly record struct PortLeaseEntry(
    string PortName,
    Guid OwnerTabId,
    string OwnerTabTitle,
    SessionState State);

public interface IPortLeaseRegistry
{
    bool TryAcquire(
        string portName,
        Guid tabId,
        string tabTitle,
        SessionState initialState,
        out PortLeaseEntry existingOwner);

    void UpdateState(string portName, Guid tabId, string tabTitle, SessionState state);

    void Release(string portName, Guid tabId);

    void ReleaseAllForTab(Guid tabId);

    PortLeaseEntry? TryGetOwner(string portName);

    IReadOnlyList<PortLeaseEntry> GetAll();

    event EventHandler? Changed;
}
