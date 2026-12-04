# Spec 12: Serial-to-Network Forwarding (`ChingSerials.Core.Forwarding` + `Panels/NetworkForward`)

- **Owned Directories**: `src/ChingSerials.Core/Forwarding/`, `src/ChingSerials.App/Panels/NetworkForward/`
- **Scope Milestone**: v2.1 (`M12`)
- **Related Specs**: [Spec 00: Shared Contracts](00-shared-contracts.md), [Spec 04: Session](04-session.md), [Spec 05: Automation](05-automation.md), [Spec 07: Workbench Shell](07-ui-workbench.md), [Spec 10: Bus Monitor](10-bus-monitor.md)
- **Related ADRs**: [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md), [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md)

---

## 1. Scope & Non-Goals

- **Primary use case (Scenario A)**: a physical serial device is attached to the Windows machine running Ching Serials. Linux servers, WSL2 distributions, CI runners, or local Python / `socat` scripts connect over TCP or UDP to read and write that serial stream, while Ching Serials keeps its full workbench experience: `ReceiveViewport`, HEX/Text rendering, `WaveformViewport`, `FileRecorderTap`, counters, and per-device profiles.
- **Owns (`ChingSerials.Core.Forwarding`)**:
  - **Immutable rule model (`ForwardMode`, `ForwardDirection`, `ForwardRuleState`, `ForwardRule`, `ForwardRuleSnapshot`, `ForwardValidationResult`, `ForwardingLimits`)** and the pure `ForwardRuleValidator`.
  - **Engine (`IPortForwarderEngine`, `PortForwarderEngine`)** implementing `ISessionTap` with a single bounded ingress channel and a single fan-out pump. It never modifies `PortSession`'s RX/TX pipeline.
  - **Polymorphic endpoint actors** (`IForwardEndpoint`, `TcpServerForwardEndpoint`, `TcpClientForwardEndpoint`, `UdpForwardEndpoint`) with per-connection egress channels, dedicated read/write loops, and deterministic teardown.
  - **Persisted rule store (`IForwardRuleStore`, `ForwardRuleStore`)** writing `forward-rules.json` through `IAtomicJsonStore`. It persists configuration only, never runtime state.
  - **Linux interop helper (`LinuxInteropCommandBuilder`)** producing copyable `socat`, `ssh -R`, and `pyserial` commands.
- **Owns (`ChingSerials.App/Panels/NetworkForward`)**:
  - Lazy-loaded `NetworkForwardPanel` (`IToolPanel`, `Id = "network-forward"`, `Order = 60`), `NetworkForwardView`, `NetworkForwardViewModel`, `ForwardRuleEditDialog`, and `LinuxInteropDialog`.
- **Does NOT own (explicit non-goals for v2.1)**:
  - Any change to `src/ChingSerials.Core/Session/PortSession.cs` RX/TX plumbing or `src/ChingSerials.Core/Transport/SerialPortStreamTransport.cs`. Forwarding is a consumer/producer over existing seams.
  - Scenario B (using a remote serial server such as `ser2net` as Ching Serials' own serial transport), transparent A-to-B bus bridging, authentication, TLS, or scripting. The listener is a plaintext, unauthenticated byte pipe; remote exposure MUST be presented as such in the UI.
  - Persisting "started/running" state, counters, peers, or connection identities across app launches or tab lifetimes.

---

## 2. Public Contracts

```csharp
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Forwarding;

public enum ForwardMode : byte
{
    TcpServer = 0, // Listen for observers that dial in (socat / ssh -R / pyserial socket://)
    TcpClient = 1, // Dial an external collector and stream the serial RX to it
    Udp         = 2, // Datagrams: optional passive reply-to peers and/or a unicast target
}

public enum ForwardDirection : byte
{
    SerialToNetworkOnly = 0, // Default: RX is broadcast; inbound bytes are read and discarded
    Bidirectional = 1,       // Remote bytes are written to serial via IPortSession.SendRawAsync
}

public enum ForwardRuleState : byte
{
    Stopped = 0,
    Listening,   // TcpServer listener bound, or passive UDP socket bound
    Connecting,  // TcpClient dialing or retrying, or UDP unicast target being resolved
    Connected,   // At least one TCP client attached, or the outbound TCP / UDP unicast socket is established
    Faulted      // Non-retryable for this start attempt (bind denied/conflict, invalid config)
}

public static class ForwardingLimits
{
    public const int MaxRulesPerSession = 8;
    public const int IngressChannelCapacity = 512;      // engine ingress, DropOldest, SingleReader
    public const int EndpointEgressCapacity = 128;      // per TCP client connection / outbound dialer / UDP endpoint
    public const int DefaultMaxClients = 8;
    public const int HardMaxClients = 32;
    public const int MaxUdpPeers = 64;
    public const int DefaultUdpPeerIdleTtlSeconds = 300;
    public const int MinUdpPeerIdleTtlSeconds = 10;
    public const int MaxUdpPeerIdleTtlSeconds = 86_400;
    public const int ReceiveBufferBytes = 4096;         // one reusable buffer per socket read loop
    public const int MaxInboundChunkBytes = 4096;       // hard cap for a network -> serial write
    public const int MaxOutboundDatagramBytes = 8192;   // UDP payloads above this are split
    public const int MinConnectBackoffMs = 250;
    public const int MaxConnectBackoffMs = 10_000;
    public const int TeardownGraceMs = 1_000;           // bounded wait before force-aborting sockets
    public const int StatusThrottleMs = 250;            // counter-only StatusChanged coalescing
    public const int MinPort = 1;
    public const int MaxPort = 65_535;
    public const string DefaultBindHost = "127.0.0.1";
    public const string RuleFileName = "forward-rules.json";
}

public sealed record ForwardRule(
    string Id,
    string Name,
    ForwardMode Mode = ForwardMode.TcpServer,
    ForwardDirection Direction = ForwardDirection.SerialToNetworkOnly,
    string BindHost = ForwardingLimits.DefaultBindHost,
    int ListenPort = 0,                          // 0 = OS-assigned ephemeral port (TcpServer / passive UDP)
    string? RemoteHost = null,                   // TcpClient destination, or UDP unicast destination
    int? RemotePort = null,
    int MaxClients = ForwardingLimits.DefaultMaxClients,
    bool MirrorLocalTx = false,                  // Rejected when Direction == Bidirectional
    int UdpPeerIdleTtlSeconds = ForwardingLimits.DefaultUdpPeerIdleTtlSeconds,
    int Order = 0);

public readonly record struct ForwardRuleSnapshot(
    string RuleId,
    ForwardMode Mode,
    ForwardRuleState State,
    int? BoundPort,                 // Actual port, including an OS-assigned ephemeral port
    int ActiveClients,
    int UdpPeerCount,
    long BytesSerialToNetwork,
    long BytesNetworkToSerial,
    long DroppedOutbound,           // Egress channel overflow for this endpoint
    long SuppressedInbound,         // Inbound bytes read but deliberately not written to serial
    long InboundWriteFailures,
    long ClientsAccepted,
    long ClientsRejected,
    string? LastErrorKey,
    DateTimeOffset? LastStateChangeUtc);

public readonly record struct ForwardValidationResult(
    bool IsValid,
    string? ErrorKey = null,
    string? ErrorDetail = null)
{
    public static ForwardValidationResult Ok { get; }
    public static ForwardValidationResult Fail(string errorKey, string? errorDetail = null);
}

public sealed class ForwardRuleValidationException(string errorKey, string message) : ArgumentException(message)
{
    public string ErrorKey { get; }
}

public readonly record struct ForwardEngineStatus(
    bool IsRunning,
    IReadOnlyList<ForwardRuleSnapshot> Rules,
    long TotalBytesSerialToNetwork,
    long TotalBytesNetworkToSerial,
    long TotalDroppedOutbound,      // Sum of per-endpoint egress losses (itemDropped callbacks)
    long TotalIngressDropped,       // Engine ingress channel losses (itemDropped callback)
    long TotalSuppressedInbound);

public static class ForwardRuleValidator
{
    public static ForwardValidationResult Validate(ForwardRule rule, int activeRuleCount = 0);
    public static bool IsLanExposed(ForwardRule rule); // BindHost that is not loopback
}

/// <summary>
/// One engine per tab, owned by the tab's ISessionWorkspace. Attach/detach is symmetric with
/// IAutoReplyEngine: attach once, then start/stop rules without passing a session again.
/// </summary>
public interface IPortForwarderEngine : ISessionTap, IAsyncDisposable
{
    bool IsRunning { get; }
    bool IsAttached { get; }
    bool IsReadOnly { get; }        // true after AttachReadOnly; inbound writes are always off

    /// <summary>
    /// True while inbound network bytes must not reach the serial port (e.g. an interactive
    /// Send + Expect sequence owns the wire). Bound from ISessionWorkspace.IsManualTxBlocked.
    /// </summary>
    bool IsInboundWriteBlocked { get; set; }

    IReadOnlyList<ForwardRuleSnapshot> Snapshots { get; }
    event EventHandler<ForwardEngineStatus>? StatusChanged;

    ForwardValidationResult Validate(ForwardRule rule);

    // Attach is idempotent for the same IPortSession instance. Attaching a different session
    // detaches the prior session first (unsubscribes StateChanged and detaches the tap), so a
    // stale handler can never survive a session switch. Attach never starts a rule.
    // When not attached, inbound writes are suppressed and counted, but endpoints stay bound.
    void Attach(IPortSession session);

    // Attach + force read-only behavior regardless of rule direction (future Bus Monitor seam).
    void AttachReadOnly(IPortSession session);

    // Unsubscribes StateChanged and detaches the tap. Does NOT stop endpoints: listeners and
    // clients survive serial reconnects/flashes, matching Spec 12 section 5.4. Call
    // StopAllAsync/DisposeAsync to release sockets.
    void Detach();

    // StartRuleAsync/StartAllAsync throw InvalidOperationException when !IsAttached so a rule
    // can never start against an unbound engine. StartAllAsync starts each rule independently;
    // one bind failure faults only that rule.
    Task StartRuleAsync(ForwardRule rule, CancellationToken ct = default);
    Task StartAllAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct = default);
    Task StopRuleAsync(string ruleId, CancellationToken ct = default);
    Task StopAllAsync(CancellationToken ct = default);
}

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

// Internal transport abstraction. IAsyncDisposable supplies DisposeAsync.
internal interface IForwardEndpoint : IAsyncDisposable
{
    string RuleId { get; }
    ForwardRuleSnapshot Snapshot { get; }

    // True when this endpoint's rule mirrors local FrameDirection.Tx frames. The pump filters
    // per endpoint so a Tx frame can never reach a non-mirroring (e.g. Bidirectional) endpoint.
    bool MirrorLocalTx { get; }

    Task StartAsync(CancellationToken ct);
    void EnqueueOutbound(ReadOnlyMemory<byte> payload); // Non-blocking TryWrite only
    Task StopAsync(CancellationToken ct);
}

public sealed record LinuxInteropCommands(string Socat, string SshReverse, string PySerial);

public static class LinuxInteropCommandBuilder
{
    // sshTarget is optional; null/whitespace falls back to "user@linux-host" so users who only
    // need socat/pyserial are not blocked by a missing SSH target.
    public static LinuxInteropCommands Build(
        ForwardRule rule, int boundPort, string? sshTarget = null, string? advertisedHost = null);
    public static string BuildSocat(ForwardRule rule, int boundPort, string? advertisedHost = null);
    public static string BuildSshReverse(ForwardRule rule, int boundPort, string? sshTarget = null);
    public static string BuildPySerial(ForwardRule rule, int boundPort, string? advertisedHost = null);
}

public static class ForwardingServiceCollectionExtensions
{
    // Registered by M12.2 inside CoreServiceCollectionExtensions.AddChingSerialsCore().
    public static IServiceCollection AddForwardingCore(this IServiceCollection services);
}
```

---

## 3. Component Architecture & Concurrency Invariants

### 3.1 Pipeline Topology

```mermaid
flowchart LR
    subgraph Serial["PortSession (unmodified)"]
        RX["RX pipeline -> DataFrame fan-out"]
        TX["SendRawAsync -> TX pipeline"]
    end

    RX -->|"ISessionTap.OnFrame (O(1) TryWrite)"| ING["Engine ingress Channel&lt;ForwardPacket&gt; (512, DropOldest, SingleReader)"]
    ING --> PUMP["Single fan-out pump task"]
    PUMP -->|"TryWrite"| E1["TCP client egress (128)"]
    PUMP -->|"TryWrite"| E2["TCP dialer egress (128)"]
    PUMP -->|"TryWrite"| E3["UDP egress (128)"]
    E1 --> W1["client write loop"] --> S1["client socket"]
    E2 --> W2["dial write loop"] --> S2["dial socket"]
    E3 --> W3["datagram write loop"] --> S3["UDP socket"]
    S1 --> R1["client read loop (4096 buffer)"]
    S2 --> R2["dial read loop (4096 buffer)"]
    S3 --> R3["datagram receive loop (4096 buffer)"]
    R1 --> GATE["Inbound write gate (SemaphoreSlim 1,1)"]
    R2 --> GATE
    R3 --> GATE
    GATE -->|"SendRawAsync"| TX
```

### 3.2 Zero-Touch Integration With `PortSession`

Forwarding uses exactly two existing seams; neither requires an RX/TX pipeline change:

1. **Serial -> network**: `PortSession.AttachTap(engine)`. `PortForwarderEngine` implements `ISessionTap` (tap `Id = "network-forward"`) and obeys [Spec 00 Invariant #5](00-shared-contracts.md) — no socket I/O, no locks, no allocations beyond the channel enqueue.
2. **Network -> serial**: `IPortSession.SendRawAsync(ReadOnlyMemory<byte>, CancellationToken)` from [Spec 04](04-session.md). Inbound bytes therefore pass the normal TX pipeline and automatically appear in `TrafficSnapshot`, `RawFrameStore` (visible in `ReceiveViewport`), and `FileRecorderTap` — full auditability with byte-exact pass-through (no line-ending or checksum rewriting).

`ISessionTap.IsEnabled` is a read-only view of `IsRunning`; the session fan-out uses it to skip the tap. The setter is ignored: start/stop is exclusively through the explicit async methods so socket teardown is never fire-and-forget.

### 3.3 Engine `OnFrame`: `O(1)`, Bounded, and Never Throwing

`PortForwarderEngine.OnFrame(in DataFrame frame)` performs only:

1. Read the immutable active-rule snapshot (`Volatile.Read`). Return when no endpoint is running.
2. Return for `FrameDirection.Marker` (markers are session metadata, never wire data).
3. Return for `FrameDirection.Tx` unless at least one active rule has `MirrorLocalTx` (tracked in a volatile counter maintained on start/stop).
4. `_ingress.Writer.TryWrite(new ForwardPacket(frame.Payload, frame.Direction))` and count the observed bytes.

The channel is created once per engine with the **`itemDropped` callback overload**. With `BoundedChannelFullMode.DropOldest`, `Writer.TryWrite` returns `true` even when it evicts an item, so the return value can never detect loss:

```csharp
_ingress = Channel.CreateBounded<ForwardPacket>(
    new BoundedChannelOptions(ForwardingLimits.IngressChannelCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest, // never Wait: a stalled remote must not stall PortSession
        AllowSynchronousContinuations = false,
    },
    itemDropped: _ => Interlocked.Increment(ref _ingressDropped));
```

`DataFrame.Payload` is already an immutable owned slice ([Spec 00 Invariant #2](00-shared-contracts.md)), so the enqueue is zero-copy and the frame's buffer is never pooled or mutated. `ForwardPacket` carries only `(ReadOnlyMemory<byte> Payload, FrameDirection Direction)`.

The single pump task drains the ingress channel and, per packet, iterates the frozen active-endpoint snapshot. **Filtering is per endpoint**, never global:

```csharp
foreach (var endpoint in snapshot)
{
    if (packet.Direction == FrameDirection.Tx && !endpoint.MirrorLocalTx)
    {
        continue; // A Bidirectional endpoint must never echo local/remote TX back to its peers
    }

    endpoint.EnqueueOutbound(packet.Payload); // TryWrite only, never await
}
```

`EnqueueOutbound` is a `TryWrite` on the endpoint's own channel. Its loss counter is incremented by that channel's `itemDropped` callback (see the egress channel construction below), never by inspecting the `TryWrite` boolean:

```csharp
Channel.CreateBounded<ReadOnlyMemory<byte>>(
    new BoundedChannelOptions(ForwardingLimits.EndpointEgressCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest,
        AllowSynchronousContinuations = false,
    },
    itemDropped: _ => Interlocked.Increment(ref _droppedOutbound));
```

A full egress channel therefore increments only that endpoint's `DroppedOutbound` and drops only that endpoint's copy. Consequence, stated explicitly: forwarding is a best-effort live mirror; lossless capture remains `FileRecorderTap`.

`OnFrame` must not throw. Any unexpected exception is caught at the outermost engine boundary, counted, and surfaced as a diagnostics event; the session pipeline is never affected.

### 3.4 Endpoint Actors

Every endpoint owns a rule-scoped linked `CancellationTokenSource` (`engineCts + ruleCts + stopCts`), a bounded egress channel, one write loop, and zero or more read loops. Completed loop tasks are never accumulated: long-lived endpoints track only **live** tasks, and per-client teardown tasks remove themselves from the tracked set in `finally` (see §4.2). A `TcpServerForwardEndpoint` serving thousands of short-lived `pyserial`/`socat` connections over days therefore keeps steady-state memory strictly `O(activeClients) <= O(HardMaxClients)`.

#### 3.4.1 `TcpServerForwardEndpoint`

- Binds a single `Socket` to the exact configured `IPAddress`. The requested address family is used verbatim with `DualMode = false` on IPv6 sockets; there is no implicit dual-stack listener. `ListenPort == 0` binds an ephemeral port and exposes it as `Snapshot.BoundPort` (cleared to `null` on `Stopped`/`Faulted`).
- Accept loop: on each accepted socket, configure the mandatory options (see §5.2), then enforce `MaxClients`. When the cap is reached the accepted socket is disposed immediately and `ClientsRejected++`; the accept loop continues serving.
- Each accepted socket becomes an isolated `TcpClientConnection` actor with its own `CancellationTokenSource`, bounded egress `Channel<ReadOnlyMemory<byte>>` (capacity 128, `DropOldest`, `SingleReader = true`), dedicated write loop, dedicated read loop, and `_closed` interlocked idempotence flag.
- Clients live in a bounded `Dictionary<long, TcpClientConnection>` (capacity at most `HardMaxClients = 32`); each entry is added before its loops start and removed by the connection's single memoized teardown task. The pump sees at most `MaxClients` writers.
- In-flight teardown tasks live in a `HashSet<Task>`; each task removes itself in `finally` under the same lock immediately on completion. The set is therefore empty at steady state and cannot accumulate across unlimited connect/disconnect cycles. `StopRuleAsync` snapshots and awaits the set once.
- Snapshot state: `Listening` while the listener is bound with zero clients; `Connected` while at least one client is attached (the listener remains bound in both).

#### 3.4.2 `TcpClientForwardEndpoint`

- Dials `RemoteHost:RemotePort` with a single bounded egress channel and one write loop, trying every resolved IPv4/IPv6 address in order per dial attempt (so e.g. `localhost` resolving `::1` then `127.0.0.1` succeeds against an IPv4 listener).
- Discards any stale outbound frames accumulated in `_egress` while disconnected (counting them in `DroppedOutbound`) right before transitioning to `Connected`, so reconnected peers receive live serial traffic cleanly.
- On dial failure, EOF, reset, or keep-alive failure it transitions to `Connecting` and retries with a fixed exponential backoff (`250 -> 500 -> 1000 -> 2000 -> 4000 -> 8000 -> 10_000 ms`, capped) until `StopRuleAsync`. The backoff resets to `MinConnectBackoffMs` after a successful dial. All delays use the injected `TimeProvider` so `FakeTimeProvider` tests are deterministic.
- The host is re-resolved on every dial attempt, so DNS changes and failover are picked up. A successful dial applies the mandatory socket options (see §5.2).
- Only non-retryable conditions (invalid configuration) produce `Faulted`; transient network failures stay `Connecting`.

#### 3.4.3 `UdpForwardEndpoint`

- **One socket serves both directions and is always bound to `BindHost:ListenPort`** (`ListenPort == 0` = ephemeral). There is no silent `IPAddress.Any:0` bind: the socket uses the rule's `BindHost` verbatim, so a loopback-default rule (`127.0.0.1:0`) never opens a LAN-reachable port. The address family follows the resolved `BindHost`.
- Valid `ForwardMode.Udp` combinations, enforced by `ForwardRuleValidator`:
  1. **Passive-only**: `ListenPort >= 0`, `RemoteHost == null`, `RemotePort == null` — bind and learn reply-to peers from inbound datagrams.
  2. **Unicast-only**: `RemoteHost != null`, `RemotePort in 1..65535` — bind `BindHost:0` and send to the unicast target; replies arrive on the same bound socket.
  3. **Hybrid**: passive plus unicast (`ListenPort >= 0` and `RemoteHost/RemotePort` set) — both behaviors on one socket.
  4. Anything else (no passive port and no unicast target) → `Forward_Error_UdpTargetRequired`.
- **Windows UDP traps (mandatory handling)**:
  - After socket creation on Windows, disable `SIO_UDP_CONNRESET` with `socket.IOControl(-1744830452, new byte[] { 0 }, null)`. In addition, `udpReceiveLoop` catches `SocketException(SocketError.ConnectionReset)` (WSAECONNRESET / 10054, caused by ICMP Port Unreachable from an earlier send) and continues the loop instead of terminating.
  - `udpWriteLoop` catches transient `SocketException` (port unreachable, host unreachable, transient network errors) and continues; it must not crash the endpoint. Fatal socket disposal is detected via the rule token.
  - On Windows, an inbound datagram larger than the 4096-byte receive buffer surfaces as `SocketException(SocketError.MessageSize)` (WSAEMSGSIZE / 10040), not a partial read. `udpReceiveLoop` catches it, adds `SuppressedInbound += ReceiveBufferBytes` (a conservative lower bound for the discarded datagram), and continues. On platforms that instead return 4096 bytes, the truncated payload is likewise counted in `SuppressedInbound`.
- **Strictly bounded peer registry (`UdpPeerRegistry`)**: a lock-protected table capped at `MaxUdpPeers = 64` with last-seen timestamps. A new peer when full evicts the least-recently-seen peer before insertion; a peer idle beyond `UdpPeerIdleTtlSeconds` is evicted by a lazily triggered sweep (at most once per TTL/4, no dedicated timer thread). The write loop reads a volatile immutable `IPEndPoint[]` snapshot rebuilt only when membership changes, so sending allocates nothing per packet.
- Payloads above `MaxOutboundDatagramBytes` are split into multiple datagrams; each serial frame normally stays far below this because `FramingOptions.MaxFrameBytes` is 4096.

### 3.5 Inbound Write Gate (Network -> Serial)

All endpoint read loops funnel into one engine-level `SemaphoreSlim(1, 1)`, so remote writes are serialized and can never pile up unbounded tasks. The waiter count is bounded by the sum of all active rules' readers: each TCP server contributes at most `MaxClients`, each TCP client contributes 1, and each UDP endpoint contributes 1. The worst case is `MaxRulesPerSession * HardMaxClients = 8 * 32 = 256` concurrent readers (all eight rules are TCP servers at the hard client cap); every reader blocks on the gate at most once and there is no per-chunk task churn.

Each read loop, for every received chunk:

1. Read at most `MaxInboundChunkBytes` (4096) bytes into its reusable fixed buffer.
2. If `Direction == SerialToNetworkOnly`, or `IsReadOnly`, or `!IsAttached`, or `IsInboundWriteBlocked`, or `session.State != SessionState.Connected`, discard the chunk and increment `SuppressedInbound`. The socket is still read so a stalled remote cannot block the reader and so EOF/reset is detected.
3. Otherwise copy exactly `n` bytes into a new owned `byte[]` (`buffer.AsSpan(0, n).ToArray()`), acquire the gate with the linked rule token, re-check step 2, and `await session.SendRawAsync(ownedChunk, linkedToken)`.
4. On `SerialTransportException` / `OperationCanceledException` from a disconnect, count `InboundWriteFailures`, drop the chunk, and continue the read loop (the endpoint itself stays healthy; nothing cascades into a rule fault).

The gate is never held while awaiting socket I/O and is released in `finally`. The copy in step 3 guarantees the reusable receive buffer is never retained by `DataFrame` or by an in-flight write.

### 3.6 Rule Lifecycle State Machine

```mermaid
stateDiagram-v2
    [*] --> Stopped
    Stopped --> Listening: Start (TCP server / passive UDP bound)
    Stopped --> Connecting: Start (TCP client / UDP unicast)
    Connecting --> Connected: dial established
    Connecting --> Connecting: dial failed (backoff retry)
    Connected --> Connecting: EOF / reset / keep-alive timeout (TCP client)
    Listening --> Connected: first client accepted
    Connected --> Listening: last client left (TCP server)
    Listening --> Faulted: listener error / bind denied
    Connecting --> Faulted: non-retryable error
    Listening --> Stopped: StopRuleAsync
    Connecting --> Stopped: StopRuleAsync
    Connected --> Stopped: StopRuleAsync
    Faulted --> Stopped: StopRuleAsync
    Faulted --> Listening: restart (user)
```

**USB unplug, `Reconnecting`, and `F5` release never change an endpoint's state.** Endpoints stay bound and connected across serial disconnect/flash cycles (see §5.4).

---

## 4. Resource Lifecycle & Leak-Prevention Matrix

This section is binding. A task is not complete unless every row has a corresponding assertion in `Core.Tests/Forwarding/`.

### 4.1 Bounded Memory Everywhere

| Resource | Bound | Overflow Behavior | Counter |
|---|---|---|---|
| Engine ingress channel (`ForwardPacket`) | `512` items, `DropOldest`, `SingleReader = true` | Oldest serial packets are dropped; never blocks `OnFrame` | `TotalIngressDropped` via the `Channel.CreateBounded(options, itemDropped)` callback (`TryWrite` always returns `true` under `DropOldest`, so the return value is never used) |
| TCP server per-client egress channel | `128` items, `DropOldest`, `SingleReader = true` | Only that client's packets drop; other clients and the serial pipeline are unaffected | `DroppedOutbound++` via `itemDropped` |
| TCP client egress channel | `128` items, `DropOldest` | The dialer's own queue drops | `DroppedOutbound++` via `itemDropped` |
| UDP egress channel | `128` items, `DropOldest` | The UDP endpoint's queue drops | `DroppedOutbound++` via `itemDropped` |
| TCP server client table | `MaxClients` (default 8, hard max 32) | Extra accepted sockets are disposed immediately | `ClientsRejected++` |
| UDP peer registry | `64` peers + idle TTL (default 300 s) | LRU eviction on insert; expired peers swept lazily | `UdpPeerCount` |
| Per-connection receive buffer | Exactly one reusable `byte[4096]` allocated per read loop on connection start | Released on disconnect | — |
| TCP server active client table | `Dictionary<long, TcpClientConnection>`, at most `HardMaxClients = 32` | Entry removed by the connection's memoized teardown | `ActiveClients` |
| TCP server in-flight teardown tasks | `HashSet<Task>`; each task removes itself in `finally` on completion, so steady state is empty | Cannot accumulate across unlimited connect/disconnect cycles | `ForwardingLeakTests` (500 churn cycles) |
| Network -> serial payload | Copy of exactly `n <= 4096` bytes per write | Larger reads are truncated at 4096 | `SuppressedInbound++` for discarded bytes |
| Inbound write waiters | One `SemaphoreSlim`; at most `MaxRulesPerSession * HardMaxClients = 256` readers | FIFO wait, cancelled on stop/disconnect | `InboundWriteFailures++` |
| Rule count per engine | `MaxRulesPerSession = 8` | Additional starts are rejected by validation | `Forward_Error_RuleLimit` |

No `byte[]` is pooled or shared between frames. Serial -> network payloads are never copied (the `DataFrame.Payload` slice is already immutable); network -> serial payloads are copied once into an owned array.

### 4.2 Deterministic Teardown DAG

Every background loop is a stored `Task`; there is no `async void` and no untracked `Task.Run`:

| Loop | Owner | Cancellation Source | Unblocking Action |
|---|---|---|---|
| `acceptLoop` | `TcpServerForwardEndpoint` | rule CTS | Dispose the listener socket |
| `clientReadLoop` (per client) | `TcpClientConnection` | client CTS | `Socket.Shutdown(Both)` then `Dispose()` |
| `clientWriteLoop` (per client) | `TcpClientConnection` | client CTS + `Writer.TryComplete()` | Complete the egress channel |
| `clientTeardown` (per client, self-reaping) | `TcpClientConnection` / endpoint | client CTS | None; awaits both client loops and removes itself from the tracked set |
| `dialLoop` / `dialWriteLoop` | `TcpClientForwardEndpoint` | rule CTS | Dispose the dial socket; cancel backoff delay |
| `udpReceiveLoop` / `udpWriteLoop` | `UdpForwardEndpoint` | rule CTS | Dispose the UDP socket |
| `fanoutPump` | `PortForwarderEngine` | engine CTS | Complete the ingress channel |

#### 4.2.1 Per-client teardown (single memoized task, never inside a loop)

`TcpClientConnection` exposes exactly one `Task DisposeConnectionAsync()`, memoized with `Interlocked.CompareExchange` (or `Lazy<Task>`) so every caller — either loop, `StopRuleAsync`, or a fault observer — receives the same in-flight task and no second teardown is scheduled. The task runs **outside both loops** and executes strictly in this order:

1. Remove self from the endpoint's active client dictionary under the lock (the pump stops writing to it immediately).
2. **Cancel `clientCts` first**, so both loops exit immediately. The write loop must never attempt up to 128 `SendAsync` calls onto a dead socket before noticing the disconnect.
3. `writer.TryComplete()`; `Socket.Shutdown(SocketShutdown.Both)` (ignore errors); `Dispose()` the socket.
4. `await Task.WhenAll(readLoop, writeLoop)` **from outside both loops**, observing each task's exception.
5. Dispose `clientCts` **strictly after both loops have exited**.
6. Remove self from the endpoint's in-flight `HashSet<Task>` in `finally` under the lock.
7. If zero clients remain, transition the server to `Listening`.

Ordering rationale: cancelling first makes the loops exit promptly; awaiting from outside avoids a loop awaiting its own task (deadlock) and avoids disposing `clientCts` while the other loop or `StopRuleAsync` still calls `clientCts.Token`/`Cancel()` (`ObjectDisposedException` race). `StopRuleAsync` must never dispose a client CTS itself; each connection's teardown owns that disposal after its own loops exit.

Each teardown task is started exactly once (the first observer wins `Interlocked.CompareExchange`), added to the endpoint's `HashSet<Task>` under the lock, and wrapped so every exception is caught and recorded in `LastErrorKey`. The stored task therefore never faults, so `StopRuleAsync` can await it without risking an unobserved exception.

**`StopRuleAsync(ruleId)`** (idempotent; unknown id is a no-op) — public entry acquires `_lifecycleLock`:

1. Remove the endpoint from the active map (the pump and `OnFrame` stop seeing it); cancel the rule CTS.
2. Close listener / dial / UDP sockets immediately to unblock `AcceptAsync`, `ReceiveAsync`, and `ConnectAsync`.
3. Snapshot and `await` every in-flight `clientTeardown` task in the endpoint's `HashSet<Task>`; each removes itself and disposes its own client CTS after both loops exit.
4. Await the endpoint's own loops (`acceptLoop` / `dialLoop` / `udpReceiveLoop` and their write loops) with a bounded `TeardownGraceMs` wait; on timeout force-abort sockets, then await once more.
5. `TryComplete` any remaining egress writers; dispose the rule CTS; raise the final `Stopped` snapshot.

#### 4.2.2 Lifecycle serialization (`_lifecycleLock`)

All lifecycle mutations — `Attach`, `AttachReadOnly`, `Detach`, `StartRuleAsync`, `StartAllAsync`, `StopRuleAsync`, `StopAllAsync`, and `DisposeAsync` — are serialized by one `SemaphoreSlim(1, 1)`. The synchronous `Attach`/`AttachReadOnly`/`Detach` take it with `Wait()` and hold it only for field swaps and event subscribe/unsubscribe (never I/O), and they are called only on the workspace lifecycle path (tab construction/disposal), never per UI interaction. The async methods use `WaitAsync()`. Public methods acquire the lock; internal `*CoreAsync` bodies never re-acquire it (avoiding `DisposeAsync -> StopAllAsync` self-deadlock).

`_disposed` is checked **inside** `_lifecycleLock` before any socket is bound. A start that observes disposal throws `ObjectDisposedException` and never inserts an endpoint. Without this lock, a concurrent `StartRuleAsync` could bind a listener after `DisposeAsync` finished `StopAllAsync`, leaking an OS listening socket permanently.

Semaphore disposal safety: `_inboundGate` is disposed only after `StopAllCoreAsync` has awaited every read loop, so no waiter can remain. `_lifecycleLock` is deliberately **not** disposed: a concurrent late caller may already be queued on it, and disposing it would throw into that waiter. `Detach`, `StopRuleAsync`, and `StopAllAsync` take a `Volatile.Read(_disposed)` fast path and return before `Wait`/`WaitAsync`, and `SemaphoreSlim` holds no OS handle unless `.AvailableWaitHandle` is accessed (the engine never does), so leaving the lock to GC is safe.

Endpoint conflict detection is enforced uniformly across both `StartRuleAsync` and `StartAllAsync`: candidate endpoints are compared against currently active rules using canonicalized IP addresses and single-stack wildcard overlap (`0.0.0.0` vs IPv4 binds and `::` vs IPv6 binds on the same protocol and listen port), while a rule that failed to bind never triggers false conflicts against subsequent rules.

**`StopAllAsync()`**: stops all rules concurrently (`Task.WhenAll`); each stop self-bounds, so the total wait is bounded by one grace period, not `N` grace periods.

**`DisposeAsync()`** (used on tab close through the per-tab `AsyncServiceScope`, [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md)):

1. `await _lifecycleLock.WaitAsync()`; if already disposed, release and return. Otherwise set `_disposed` (the method is idempotent).
2. `DetachCore()`: unsubscribe `IPortSession.StateChanged`, detach the tap, clear the active-rule snapshot.
3. Cancel the engine CTS.
4. `await StopAllCoreAsync()` (all sockets closed and all loops awaited).
5. Complete the ingress channel and await `fanoutPump`.
6. `await _statusTimer.DisposeAsync()` (see §4.4) so no callback can run after this point or retain the engine.
7. Dispose the inbound gate (no readers remain) and the engine CTS; do not dispose `_lifecycleLock` (a late caller may be queued on it), release it last and leave it to GC.

Listener sockets are closed in step 2 of `StopRuleAsync`, before any await on loops, so the OS port is released immediately and a restart can rebind without a TIME_WAIT failure on Windows.

### 4.3 Event Subscription Hygiene

| Subscriber | Subscribes To | Unsubscribes In |
|---|---|---|
| `PortForwarderEngine` | `IPortSession.StateChanged` (in `Attach`/`AttachReadOnly`) | `Detach()` and `DisposeAsync()` (guarded by an attached flag); a session switch unsubscribes the prior session first |
| `NetworkForwardViewModel` | `IPortForwarderEngine.StatusChanged`, `IForwardRuleStore.Changed`, `ISessionWorkspace.ManualTxBlockedChanged`, `IPortSession.StateChanged`, `ILocalizationService.LanguageChanged` | `Dispose()` (the panel/view is scoped to the tab and disposed with the tab scope; any active 1 s rate-decay timer stops on stop and unsubscribes on dispose) |
| `SessionWorkspace` | `InteractiveSequenceRunner`-driven `ManualTxBlockedChanged` (already owned) | Existing tab disposal path |

**Single engine instance per tab**: `SessionWorkspace` constructs/owns the tab's one `IPortForwarderEngine` and attaches it exactly once in its constructor with `Session.AttachTap(Forwarder); Forwarder.Attach(Session);` (mirroring the existing `Session.AttachTap(AutoReply); AutoReply.Attach(session);` pattern). `NetworkForwardViewModel` receives the engine exclusively through `ISessionWorkspace.Forwarder`; resolving `IPortForwarderEngine` from DI inside the ViewModel would create a second Transient instance with its own sockets, counters, and event handlers.

`Attach(session)` is idempotent for the same `IPortSession` instance. Attaching a different session first unsubscribes `StateChanged` and detaches the tap from the prior session, so no handler or tap can outlive a session switch. `Detach()` never stops endpoints (listeners keep serving through unplug/flash); socket teardown is exclusively `StopAllAsync` / `DisposeAsync`.

`PortForwarderEngine` snapshots the endpoint array with copy-on-write so the pump never holds a lock while invoking endpoints. No engine or endpoint holds a strong reference to a UI object; the App marshals `StatusChanged` to the UI thread.

`IPortSession.StateChanged` is consumed only to raise an immediate status update (so the panel can show "serial disconnected — inbound suppressed") and to flush counters. Endpoints never start, stop, or change state because of it; the inbound gate re-reads `SessionState` at write time.

### 4.4 Async Discipline

- Zero `async void`. Zero fire-and-forget `Task.Run`: loops are started via tracked task fields and awaited during teardown.
- Every `await` on a loop or socket passes a linked cancellation token.
- Exceptions from loops are caught, recorded as `LastErrorKey`, and transition the endpoint to `Faulted` when non-retryable; cancellation is the only silently swallowed category.
- `PortForwarderEngine.StatusChanged` is raised at most once per `StatusThrottleMs` for counter-only updates; state transitions flush immediately.
- Status throttling uses `TimeProvider.CreateTimer` (injectable, deterministic under `FakeTimeProvider`). The timer is created once but armed **only on demand**: the first counter change arms it for `StatusThrottleMs`, and the callback raises one coalesced event and re-arms to `Timeout.InfiniteTimeSpan`. It is therefore **zero background ticks while idle or stopped**. The callback checks the disposed flag first and no-ops; `DisposeAsync` awaits `_statusTimer.DisposeAsync()` before returning, so no callback can run after disposal or retain the engine.

---

## 5. Linux Server Interoperability (Scenario A First-Class)

### 5.1 Raw Byte Stream Contract

The TCP listener is a raw byte pipe: no length-prefix header, no handshake, no escaping, no line-ending translation, and no protocol negotiation. Bytes emitted by the serial device arrive verbatim and bytes the remote writes reach `SendRawAsync` verbatim. This is exactly what the following tools expect:

```bash
# 1) Attach a Linux pseudo-terminal to the Windows serial stream
socat pty,link=/tmp/vcom0,raw,echo=0 tcp:192.168.1.20:7000

# 2) Expose the Windows loopback listener on a Linux host (run from Windows; requires OpenSSH client)
ssh -R 7000:127.0.0.1:7000 user@linux-host

# 3) pyserial socket URL
python3 -c "import serial; s = serial.serial_for_url('socket://192.168.1.20:7000'); print(s.read(64))"
```

The `ssh -R` form is generated only for `TcpServer` rules and assumes the listener is reachable from the Windows host at `127.0.0.1:<port>`; it must also be documented that the remote SSH daemon needs `AllowTcpForwarding yes`.

### 5.2 Mandatory Socket Options (Every TCP Connection)

| Option | Value | Rationale |
|---|---|---|
| `Socket.NoDelay` | `true` (`TCP_NODELAY`) | Removes 40–200 ms Nagle latency on small AT / Modbus / CLI packets |
| `SocketOptionName.KeepAlive` | `true` | Detects dead peers |
| `TcpKeepAliveTime` | `15` seconds | First probe after 15 s idle |
| `TcpKeepAliveInterval` | `3` seconds | Probe spacing |
| `TcpKeepAliveRetryCount` | `3` | Declares the connection dead after ~24 s, so a `kill -9`'d Linux process or dropped Wi-Fi link cannot hold a `MaxClients` slot indefinitely |

Options are applied both to accepted client sockets and to the outbound dial socket, before the read/write loops start. UDP sockets require no keep-alive; idle peers are reaped by the TTL registry.

### 5.3 Generated Commands (`LinuxInteropCommandBuilder`)

- Deterministic, pure string construction from a `ForwardRule`, the actual `BoundPort` (important when `ListenPort == 0`), and — for `ssh -R` — an optional SSH target.
- **`sshTarget` is optional**: `null`/whitespace defaults to `"user@linux-host"`, so copying `socat` or `pyserial` commands never requires filling in the SSH target first.
- Host selection: a loopback `BindHost` becomes `127.0.0.1` (or `::1` for an IPv6 loopback); a specific non-loopback IP is used as-is; `0.0.0.0` requires `advertisedHost` from the UI (the user's LAN address) and otherwise falls back to `127.0.0.1` with a note.
- **IPv6 formatting**: IPv6 literals are always bracketed when joined with a port (`[::1]:7000`, `[2001:db8::5]:7000`) for `socat`, `ssh -R`, and `pyserial`. `socat` uses `tcp6:[<ipv6>]:<port>` for an IPv6 literal and `tcp:<host>:<port>` for IPv4/hostnames, because `socat` requires brackets around IPv6 literals and resolves `tcp:` as IPv4 in common builds.
- `sshTarget` and `advertisedHost` (as well as configured `RemoteHost` values) are validated before interpolation or accept: hostnames match `[A-Za-z0-9._-]` (never leading `-`), bracketed literals `[...]` are rejected, and IPv6 addresses must parse via `IPAddress.TryParse` with any `%scope` zone restricted strictly to `[A-Za-z0-9_-]`; anything else is rejected cleanly.
- The builder returns `LinuxInteropCommands(Socat, SshReverse, PySerial)` for `TcpServer` rules; `ForwardMode.Udp` throws `NotSupportedException` (since `ssh -R` and `pyserial socket://` require TCP streams) and `Build`/`BuildSshReverse` require `ForwardMode.TcpServer`. The UI enables the Copy-Linux-command action only when a `TcpServer` rule is running and `BoundPort > 0`, and disables it with an explanatory tooltip even while disabled.

### 5.4 Hot-Plug & Firmware-Flash Survival

- Endpoint lifetime is independent of `SessionState`. A USB unplug (`Reconnecting`) or a user `F5` release to flash firmware **keeps TCP listeners bound and existing clients connected**.
- While not `Connected`, inbound bytes are read and discarded (`SuppressedInbound++`); nothing is written to a half-open or absent serial handle.
- When the same device returns (possibly under a new COM number via `ReconnectCoordinator`) and the session reaches `Connected`, inbound writes resume automatically. `socat`, `ssh -R`, and `pyserial` clients therefore survive an unplug/flash/replug without reconnecting or resetting their pseudoterminal state.
- Serial -> network simply emits nothing while disconnected; no synthetic filler bytes are generated.

---

## 6. Safety, Anti-Loop & Workspace Arbitration

1. **OFF by default**: no rule starts on app launch, window open, or new tab creation. `ForwardRuleStore` persists rule configuration only (never `ForwardRuleState`, counters, peers, or `BoundPort`). The engine always starts with an empty active set.
2. **Loopback default**: `ForwardRule.BindHost` defaults to `127.0.0.1`. A non-loopback bind IP (`0.0.0.0` or any LAN/non-loopback IP literal) is allowed, but the panel shows a persistent LAN-exposure warning badge and saving such a rule requires an explicit confirmation. The connection is plaintext and unauthenticated; the badge tooltip recommends SSH tunneling for untrusted networks.
3. **Read-only default**: `ForwardDirection.SerialToNetworkOnly` is the default. Switching to `Bidirectional` is an explicit, per-rule choice.
4. **Anti-loop validation (per rule and per endpoint)**: `MirrorLocalTx == true` is rejected when `Direction == Bidirectional` (`Forward_Error_MirrorTxBidirectional`). In bidirectional mode only `FrameDirection.Rx` is forwarded. The fan-out pump additionally filters **per endpoint** (`if (packet.Direction == Tx && !endpoint.MirrorLocalTx) continue;`), so a concurrent `SerialToNetworkOnly` rule with `MirrorLocalTx = true` can never cause TX packets to be echoed by a `Bidirectional` endpoint. Because inbound writes themselves emit `FrameDirection.Tx` frames through `SendRawAsync`, these two layers together guarantee that remote writes are never echoed back to remote clients — no cross-client echo storm and no self-amplifying loop. `Marker` frames are never forwarded in any mode.
5. **Mutual exclusion with automated TX**: `SessionWorkspace` binds `Forwarder.IsInboundWriteBlocked = IsManualTxBlocked`. While an `InteractiveSequenceRunner` (`Send + Expect`) is active, inbound remote bytes are suppressed (never written) while TCP/UDP sessions stay open and counted. This prevents a remote script from corrupting an expected response. The flag is also held during tab teardown.
6. **Tab close protection**: `ISessionWorkspace.HasActiveWorkForCloseConfirmation` gains `|| Forwarder.IsRunning`, so closing a tab with live network observers triggers the standard confirmation.
7. **Bus Monitor compatibility**: `PortForwarderEngine.AttachReadOnly(IPortSession)` forces inbound writes off regardless of rule direction; it exists as a seam for future use and is not wired to `BusMonitorTab` UI in v2.1. Spec 10's omission of `SendComposer` and `ToolShelf` in Bus Monitor tabs is preserved: `NetworkForwardPanel` is registered only in `SerialSession` tabs.
8. **Single engine instance per tab**: `SessionWorkspace` owns the tab's only `IPortForwarderEngine` and attaches it exactly once (`Session.AttachTap(Forwarder); Forwarder.Attach(Session);`). `NetworkForwardViewModel` accesses that instance exclusively through `ISessionWorkspace.Forwarder`; it never resolves `IPortForwarderEngine` from DI, which would create a second Transient engine with independent sockets, counters, and event handlers. This mirrors the existing `AutoReply` ownership pattern.

---

## 7. UI Specification (`NetworkForwardPanel`, `Order = 60`)

The panel lives in the Serial Session tab's `ToolShelf` and follows the shared `Controls/ToolPanelChrome` slots (`Header` / `Filter` / `Body` / `EmptyState` / `Footer`). `NetworkForwardViewModel` drives the engine obtained from `ISessionWorkspace.Forwarder` only; it never injects `IPortForwarderEngine` directly.

- **Header**: title, master **Start All** / **Stop All** toggle (disabled while a rule transition is in flight), and a live summary pill (`2 running · 4 clients · 12.4 KB/s`, decaying cleanly back to `0 B/s` when idle). A subtle `OFF` badge is shown when nothing is running.
- **Rule cards** (`Body`, virtualized when needed):
  - Mode pill: `TCP :7000` (server), `TCP -> host:7000` (client), `UDP :7000` / `UDP -> host:7000`.
  - Direction pill: `RX ->` (`RxBadgeBrush`) or `⇄` (`TxBadgeBrush`).
  - State badge: `LISTENING`, `CONNECTED 3/8`, `RECONNECTING`, `FAULTED` (with `LastErrorKey` tooltip), or `STOPPED`.
  - Counters: `OUT 12.4 KB · IN 0 B`, plus `drop N` / `suppressed N` qualifiers when non-zero (tooltips explain each counter).
  - `LAN EXPOSED` warning badge for non-loopback binds.
  - Row actions: Start/Stop switch, **Copy Linux command** (opens `LinuxInteropDialog` for running `TcpServer` rules; disabled with a hit-testable wrapper tooltip otherwise), Edit (stops/restarts live rules cleanly when saved while running, or preserves edits with a restart notice if saved mid-transition), Duplicate & JSON Import (both enforce `MaxRulesPerSession` and explicit LAN-exposure confirmation), Move Up/Down, Delete (deletes from store before stopping running or faulted snapshots under the transition gate).
- **Interop dialog (`LinuxInteropDialog`)**: XAML `ContentDialog` using design/theme tokens with copyable `socat`, `ssh -R`, and `pyserial` sections generated by `LinuxInteropCommandBuilder` from the live `BoundPort`, wildcard `0.0.0.0`/`::` loopback-fallback guidance when `AdvertisedHost` is empty, and live `LanguageChanged` updates.
- **`ForwardRuleEditDialog`**: mode selector, bind host/port (with an "ephemeral port" hint for `0`), remote host/port, direction, max clients (`1–32`), `MirrorLocalTx` (disabled and explained when bidirectional while preserving prior check state), UDP peer TTL (`10–86,400 s`), live validation through `ForwardRuleValidator`, and explicit LAN confirmation that invalidates when host/port/mode changes (and is shown only once configuration is otherwise valid).
- **`EmptyState`**: icon, short explanation of Scenario A, and a `New Rule` action.
- **`Footer`**: `Start all` hint plus a `Linux clients stay connected during unplug/flash` note.
- **`StatusStrip`**: a compact forwarding indicator (`⇄ 2`) appears while `Forwarder.IsRunning`; clicking it posts `OpenToolPanelMessage("network-forward")` on the tab-scoped `IMessenger`.

All strings are new localized keys in `en-US` and `zh-CN` (`Panel_NetworkForward`, `Forward_State_*`, `Forward_Mode_*`, `Forward_Error_*`, `Forward_Interop_*`, `Forward_LanExposureWarning`, …), with `LocalizationGuardTests` / `LocalizationParityTests` parity.

---

## 8. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Configured port already in use / bind denied** | Rule transitions to `Faulted` with `Forward_Error_BindFailed`; other rules in the same `StartAllAsync` batch continue unaffected. |
| **Two rules in one tab target overlapping endpoints** | Both `StartRuleAsync` and `StartAllAsync` check canonical IP/hostname targets and same-family wildcard binds (`0.0.0.0`/`::`) against active rules; duplicates are marked `Faulted` with `Forward_Error_EndpointConflict` before opening sockets (and `StartRuleAsync` raises `ForwardRuleValidationException`). |
| **Remote client stops reading (slow consumer) during a 921600 RX flood** | Only that client's 128-slot egress channel drops packets (`DroppedOutbound++`); other clients, `PortSession`, `FileRecorderTap`, and `WaveformTap` are unaffected. |
| **Pathological remote writes a flood at 921600** | Read loops cap each chunk at 4096 bytes and share one inbound gate; its waiter count is bounded by the sum of active rules' readers (worst case `8 * 32 = 256`). When the gate is blocked (sequence active / disconnected) bytes are discarded and counted. |
| **Linux process killed with `kill -9` / dropped link** | TCP keep-alive (15 s / 3 s / 3 retries) tears the socket down; the client slot is freed and `MaxClients` is not leaked. |
| **All `MaxClients` slots are taken when another client connects** | The extra accepted socket is disposed immediately (`ClientsRejected++`); the listener keeps serving existing clients. |
| **UDP peer flood / spoofed source addresses** | Peer table is hard-capped at 64 with LRU eviction and idle TTL; memory cannot grow with peer count. |
| **UDP datagram larger than the receive buffer** | On Windows this throws `SocketException(SocketError.MessageSize)` (10040); `udpReceiveLoop` catches it, adds `SuppressedInbound += ReceiveBufferBytes` (conservative lower bound), and continues. Platforms that return a truncated 4096-byte payload are counted the same way. |
| **UDP unicast target unreachable (ICMP Port Unreachable)** | `SIO_UDP_CONNRESET` is disabled at socket creation; `udpReceiveLoop` also catches `SocketError.ConnectionReset` (10054) and continues, and `udpWriteLoop` tolerates transient `SocketException` without crashing the endpoint. |
| **Bidirectional rule and a `SerialToNetworkOnly + MirrorLocalTx` rule run together** | The pump filters TX per endpoint, so TX frames reach only the mirror-enabled read-only rule and are never echoed to the bidirectional rule's remote clients. |
| **Hundreds of short-lived client connections over days** | Active clients are bounded by `HardMaxClients = 32`; completed teardown tasks remove themselves from the in-flight `HashSet<Task>` in `finally`, so steady-state memory/task count does not grow with connection count. |
| **Concurrent `StartRuleAsync` races `DisposeAsync`** | `_lifecycleLock` serializes both; `_disposed` is checked inside the lock before binding, so a post-dispose start throws `ObjectDisposedException` and can never leak a listening socket. |
| **USB unplug or `F5` flash while clients are connected** | Listeners stay bound, clients stay connected, inbound is suppressed and counted; traffic resumes automatically after reconnect. |
| **Session is `Reconnecting` when `StartRuleAsync` is called** | The rule starts normally (listeners bind; TCP client dials); inbound writes are suppressed until `Connected`. |
| **Rule is started twice with the same `Id`** | The second `StartRuleAsync` awaits the existing stop, then restarts cleanly; `Start` is idempotent in effect and never leaks the first endpoint. |
| **`StopRuleAsync` for an unknown or already-stopped rule** | No-op; never throws. |
| **Tab closed while rules are running** | `SessionWorkspace.DisposeAsync` awaits `Forwarder.DisposeAsync()` (detach tap, stop all, await loops), then disposes the session. |
| **Serial session disposed before the engine** | `Detach()` unsubscribes events and detaches the tap; `StopAllAsync` tolerates a disposed session; no `ObjectDisposedException` escapes. |
| **`Attach` is called with a different session while already attached** | The engine unsubscribes `StateChanged` and detaches the tap from the prior session first, then attaches the new one; no stale handler or tap survives the switch. |
| **Status updates during heavy traffic** | `StatusChanged` is coalesced to one event per 250 ms for counters; state transitions are immediate. UI marshals to the dispatcher and never reads sockets on the UI thread. |

---

## 9. Acceptance Criteria & Unit Tests (`Core.Tests/Forwarding/`)

All Core tests are hardware-free: real `127.0.0.1` sockets with ephemeral ports, a fake `IPortSession`, and `FakeTimeProvider` for backoff/TTL determinism.

- `ForwardRuleValidatorTests`: every mode/direction combination; missing remote target; invalid host/port/`MaxClients`/TTL; all three valid UDP combinations and `Forward_Error_UdpTargetRequired`; `MirrorLocalTx` rejected in bidirectional mode; `IsLanExposed` classification; rule-count limit.
- `PortForwarderEngineTests`:
  - `OnFrame` returns without throwing when no rule runs, on `Marker`, on `Tx` without any mirroring rule, and under a full ingress channel.
  - Engine ingress overflow increments `TotalIngressDropped` through the `itemDropped` callback even though `TryWrite` returns `true`.
  - `Rx` frames reach all running endpoints; `Tx` frames reach only `MirrorLocalTx` rules.
  - A concurrent `Bidirectional` rule plus a `SerialToNetworkOnly` rule with `MirrorLocalTx = true` proves TX frames reach only the mirror-enabled rule and never echo back to the bidirectional rule's clients.
  - `IsInboundWriteBlocked`, `SerialToNetworkOnly`, non-`Connected`, and detached states suppress inbound writes and increment `SuppressedInbound`.
  - `Attach` is idempotent for the same session; attaching a different session unsubscribes the prior `StateChanged` handler and detaches the prior tap; `StartRuleAsync` throws `InvalidOperationException` when not attached.
  - `IsEnabled` mirrors `IsRunning`; setting it does not tear down endpoints; `AttachReadOnly` forces inbound writes off.
  - `StartRuleAsync` racing `DisposeAsync` is serialized by `_lifecycleLock` and can never insert a socket after disposal.
  - Repeated `StartAllAsync` / `StopAllAsync` / `DisposeAsync` leaves zero live tasks and zero unobserved exceptions.
- `TcpServerForwardEndpointTests`: two clients each receive the live stream; `MaxClients` rejection; one slow client drops only its own packets; client EOF removes the slot and cancels the client CTS before the write loop drains; `StopRuleAsync` releases the port immediately and a rebind succeeds; ephemeral port is reported in `Snapshot.BoundPort`.
- `TcpClientForwardEndpointTests`: reconnect backoff schedule under `FakeTimeProvider`; backoff reset after success; `NoDelay`/keep-alive options applied; stop during backoff cancels promptly.
- `UdpForwardEndpointTests`: unicast send, passive reply-to learning, peer cap 64 with LRU eviction, idle TTL eviction, oversized datagram split; `ConnectionReset`/10054 in the receive loop and transient send failures are tolerated; `MessageSize`/10040 adds `ReceiveBufferBytes` to `SuppressedInbound` and keeps the loop alive; a loopback `BindHost` binds loopback (never `IPAddress.Any`).
- `ForwardRuleStoreTests`: atomic JSON round-trip of configuration only; runtime state never serialized; import merge/replace; corrupt file is backed up as `.corrupt` and loads empty; `Changed` fires once per mutation.
- `LinuxInteropCommandBuilderTests`: exact `socat` / `ssh -R` / `pyserial` strings for loopback, specific IP, IPv6 literals (`[::1]:port` and `socat tcp6:`), and `0.0.0.0` with an advertised host; `sshTarget == null` defaults to `user@linux-host`; ephemeral `BoundPort` interpolation; shell-safety rejection of invalid targets.
- `ForwardingLeakTests`:
  - 100 start/stop cycles leave the loopback port rebindable and the process socket count flat; `DisposeAsync` completes within the bounded grace period; no `TaskScheduler.UnobservedTaskException` fires.
  - **500 rapid connect/disconnect churn cycles** against one running `TcpServerForwardEndpoint` confirm tracked active clients == 0 and in-flight teardown tasks == 0 after each burst, with the listener still open (no task/object accumulation).
  - A counter-only status burst followed by idle produces zero timer ticks, and no status callback runs after `DisposeAsync` returns.
- Architecture guards continue to pass: `ChingSerials.Core` gains no UI dependency; `Panels/NetworkForward` references no other panel.

---

## 10. Verification

```powershell
pwsh scripts/verify.ps1 -Docs     # zero broken links, strictly English-only
pwsh scripts/verify.ps1 -Fast     # format + Release build + Core/guard tests
pwsh scripts/verify.ps1 -Full     # + coverage (>= 80% on Forwarding), integration tests, publish smoke
pwsh scripts/verify.ps1 -Milestone M12   # after M12.2 extends the Verify.ps1 Milestone ValidateSet
```
