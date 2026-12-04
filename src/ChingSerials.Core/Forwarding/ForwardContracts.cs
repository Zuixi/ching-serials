using ChingSerials.Core.Session;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// How a forwarding rule exposes or reaches the serial stream over the network.
/// </summary>
public enum ForwardMode : byte
{
    /// <summary>Listen for observers that dial in (socat / ssh -R / pyserial socket://).</summary>
    TcpServer = 0,

    /// <summary>Dial an external collector and stream the serial RX to it.</summary>
    TcpClient = 1,

    /// <summary>Datagrams: optional passive reply-to peers and/or a unicast target.</summary>
    Udp = 2,
}

/// <summary>
/// Whether a rule may write network bytes back into the serial port.
/// </summary>
public enum ForwardDirection : byte
{
    /// <summary>Default. RX is broadcast; inbound bytes are read and discarded.</summary>
    SerialToNetworkOnly = 0,

    /// <summary>Remote bytes are written to serial via <see cref="IPortSession.SendRawAsync"/>.</summary>
    Bidirectional = 1,
}

/// <summary>
/// Runtime state of a single forwarding rule. Never persisted.
/// </summary>
public enum ForwardRuleState : byte
{
    /// <summary>Not started.</summary>
    Stopped = 0,

    /// <summary>TCP server listener bound, or passive UDP socket bound.</summary>
    Listening,

    /// <summary>TCP client dialing or retrying, or UDP unicast target being resolved.</summary>
    Connecting,

    /// <summary>At least one TCP client attached, or the outbound TCP / UDP unicast socket is established.</summary>
    Connected,

    /// <summary>Non-retryable for this start attempt (bind denied/conflict, invalid configuration).</summary>
    Faulted,
}

/// <summary>
/// Fixed bounds shared by the engine, endpoint actors, and validation.
/// </summary>
public static class ForwardingLimits
{
    public const int MaxRulesPerSession = 8;

    /// <summary>Engine ingress, DropOldest, SingleReader.</summary>
    public const int IngressChannelCapacity = 512;

    /// <summary>Per TCP client connection / outbound dialer / UDP endpoint.</summary>
    public const int EndpointEgressCapacity = 128;

    public const int DefaultMaxClients = 8;

    public const int HardMaxClients = 32;

    public const int MaxUdpPeers = 64;

    public const int DefaultUdpPeerIdleTtlSeconds = 300;

    public const int MinUdpPeerIdleTtlSeconds = 10;

    public const int MaxUdpPeerIdleTtlSeconds = 86_400;

    /// <summary>One reusable buffer per socket read loop.</summary>
    public const int ReceiveBufferBytes = 4096;

    /// <summary>Hard cap for a network to serial write.</summary>
    public const int MaxInboundChunkBytes = 4096;

    /// <summary>UDP payloads above this are split into multiple datagrams.</summary>
    public const int MaxOutboundDatagramBytes = 8192;

    public const int MinConnectBackoffMs = 250;

    public const int MaxConnectBackoffMs = 10_000;

    /// <summary>Bounded wait before force-aborting sockets during teardown.</summary>
    public const int TeardownGraceMs = 1_000;

    /// <summary>Counter-only <c>StatusChanged</c> coalescing window.</summary>
    public const int StatusThrottleMs = 250;

    public const int MinPort = 1;

    public const int MaxPort = 65_535;

    public const string DefaultBindHost = "127.0.0.1";

    public const string RuleFileName = "forward-rules.json";
}

/// <summary>
/// Persistable configuration of a single forwarding rule. Contains no runtime state.
/// </summary>
public sealed record ForwardRule(
    string Id,
    string Name,
    ForwardMode Mode = ForwardMode.TcpServer,
    ForwardDirection Direction = ForwardDirection.SerialToNetworkOnly,
    string BindHost = ForwardingLimits.DefaultBindHost,
    int ListenPort = 0,
    string? RemoteHost = null,
    int? RemotePort = null,
    int MaxClients = ForwardingLimits.DefaultMaxClients,
    bool MirrorLocalTx = false,
    int UdpPeerIdleTtlSeconds = ForwardingLimits.DefaultUdpPeerIdleTtlSeconds,
    int Order = 0);

/// <summary>
/// Immutable runtime view of one endpoint. Produced by the engine; never persisted.
/// </summary>
public readonly record struct ForwardRuleSnapshot(
    string RuleId,
    ForwardMode Mode,
    ForwardRuleState State,
    int? BoundPort,
    int ActiveClients,
    int UdpPeerCount,
    long BytesSerialToNetwork,
    long BytesNetworkToSerial,
    long DroppedOutbound,
    long SuppressedInbound,
    long InboundWriteFailures,
    long ClientsAccepted,
    long ClientsRejected,
    string? LastErrorKey,
    DateTimeOffset? LastStateChangeUtc);

/// <summary>
/// Result of <see cref="ForwardRuleValidator.Validate"/>.
/// </summary>
public readonly record struct ForwardValidationResult(
    bool IsValid,
    string? ErrorKey = null,
    string? ErrorDetail = null)
{
    /// <summary>A successful validation result with no error.</summary>
    public static ForwardValidationResult Ok { get; } = new(IsValid: true);

    /// <summary>Creates a failed validation result carrying a localized-key placeholder.</summary>
    public static ForwardValidationResult Fail(string errorKey, string? errorDetail = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorKey);
        return new(IsValid: false, errorKey, errorDetail);
    }
}

/// <summary>
/// Exception carrying a localized <see cref="ForwardRuleValidator"/> error key.
/// </summary>
public sealed class ForwardRuleValidationException(string errorKey, string message)
    : ArgumentException(message)
{
    public string ErrorKey { get; } = errorKey;
}

/// <summary>
/// Aggregated engine status raised through <see cref="IPortForwarderEngine.StatusChanged"/>.
/// </summary>
public readonly record struct ForwardEngineStatus(
    bool IsRunning,
    IReadOnlyList<ForwardRuleSnapshot> Rules,
    long TotalBytesSerialToNetwork,
    long TotalBytesNetworkToSerial,
    long TotalDroppedOutbound,
    long TotalIngressDropped,
    long TotalSuppressedInbound);

/// <summary>
/// One engine per tab, owned by the tab's session workspace. Attach/detach is symmetric with
/// the auto-reply engine: attach once, then start/stop rules without passing a session again.
/// </summary>
public interface IPortForwarderEngine : ISessionTap, IAsyncDisposable
{
    bool IsRunning { get; }

    bool IsAttached { get; }

    /// <summary>True after <see cref="AttachReadOnly"/>; inbound writes are always off.</summary>
    bool IsReadOnly { get; }

    /// <summary>
    /// True while inbound network bytes must not reach the serial port (for example while an
    /// interactive Send + Expect sequence owns the wire).
    /// </summary>
    bool IsInboundWriteBlocked { get; set; }

    IReadOnlyList<ForwardRuleSnapshot> Snapshots { get; }

    event EventHandler<ForwardEngineStatus>? StatusChanged;

    ForwardValidationResult Validate(ForwardRule rule);

    /// <summary>
    /// Attach is idempotent for the same <see cref="IPortSession"/> instance. Attaching a
    /// different session detaches the prior session first. Attach never starts a rule.
    /// </summary>
    void Attach(IPortSession session);

    /// <summary>Attach and force read-only behavior regardless of rule direction.</summary>
    void AttachReadOnly(IPortSession session);

    /// <summary>
    /// Unsubscribes <see cref="IPortSession.StateChanged"/> and detaches the tap. Does not stop
    /// endpoints; use <see cref="StopAllAsync"/> or <see cref="IAsyncDisposable.DisposeAsync"/>.
    /// </summary>
    void Detach();

    Task StartRuleAsync(ForwardRule rule, CancellationToken ct = default);

    Task StartAllAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct = default);

    Task StopRuleAsync(string ruleId, CancellationToken ct = default);

    Task StopAllAsync(CancellationToken ct = default);
}

/// <summary>
/// Atomic-JSON persistence of forwarding rule configuration only.
/// </summary>
public interface IForwardRuleStore
{
    IReadOnlyList<ForwardRule> GetAll();

    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task UpsertAsync(ForwardRule rule, CancellationToken ct = default);

    Task DeleteAsync(string ruleId, CancellationToken ct = default);

    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);

    Task<int> ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);

    Task ExportAsync(string filePath, CancellationToken ct = default);
}

/// <summary>
/// Copyable commands that let a Linux host consume the forwarded serial stream.
/// </summary>
public sealed record LinuxInteropCommands(string Socat, string SshReverse, string PySerial);

/// <summary>
/// A serial frame captured by the engine ingress pump.
/// </summary>
internal readonly record struct ForwardPacket(
    ReadOnlyMemory<byte> Payload,
    FrameDirection Direction);

/// <summary>
/// Outcome of a network-to-serial write attempt through the shared inbound gate.
/// </summary>
internal enum InboundWriteOutcome : byte
{
    Written = 0,
    Suppressed = 1,
    Failed = 2,
}

/// <summary>
/// The engine-level inbound write seam shared by every endpoint read loop.
/// </summary>
internal delegate ValueTask<InboundWriteOutcome> ForwardInboundAsync(
    ForwardRule rule,
    ReadOnlyMemory<byte> chunk,
    CancellationToken ct);

/// <summary>
/// Internal transport abstraction implemented by the TCP server, TCP client, and UDP actors.
/// </summary>
internal interface IForwardEndpoint : IAsyncDisposable
{
    string RuleId { get; }

    ForwardRuleSnapshot Snapshot { get; }

    /// <summary>
    /// True when this endpoint's rule mirrors local <see cref="FrameDirection.Tx"/> frames. The
    /// pump filters per endpoint so a TX frame can never reach a non-mirroring endpoint.
    /// </summary>
    bool MirrorLocalTx { get; }

    Task StartAsync(CancellationToken ct);

    /// <summary>Non-blocking <c>TryWrite</c> only; never awaits.</summary>
    void EnqueueOutbound(ReadOnlyMemory<byte> payload);

    Task StopAsync(CancellationToken ct);
}

/// <summary>
/// Internal factory creating transport-specific endpoint actors from validated rules.
/// </summary>
internal interface IForwardEndpointFactory
{
    IForwardEndpoint Create(
        ForwardRule rule,
        ForwardInboundAsync onInbound,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider timeProvider);
}
