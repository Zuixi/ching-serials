# Spec 04: Session Block (`ChingSerials.Core.Session`)

- **Owned Directory**: `src/ChingSerials.Core/Session/`
- **Related ADR**: [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - `PortSession` (implements `IPortSession`): instantiable orchestrator binding `ISerialTransport`, `IPacketFramer`, `IRawFrameStore`, `ISessionTap` fan-out, TX pipeline, and `ReconnectCoordinator`.
  - `RawFrameStore` (implements `IRawFrameStore`): thread-safe, bounded ring buffer storing immutable `DataFrame`s with delta-pull APIs for UI batching.
  - `TrafficCounterTap`: computes RX/TX byte/frame totals and rolling 1-second throughput rates.
  - `ReconnectCoordinator`: watches `IPortDiscoveryService.PortsChanged` while in `Reconnecting` state and reconnects automatically when the same `DeviceIdentity` returns (even under a different COM number!).
  - **v2.0 Additions (`M7` & `M9`)**:
    - `IPortLeaseRegistry` / `PortLeaseRegistry`: process-wide atomic port lease table (`TryAcquire` / `UpdateState` / `Release`) preventing two tabs in the same window from racing on `OpenAsync` and powering cross-tab *"In use in Tab X"* badges.
    - `NullFrameStore` (`IRawFrameStore`): zero-retention discard store injected into internal `PortSession` instances of `BusMonitorSession` via `PortSession`'s `internal` `IRawFrameStore` constructor seam so dual-port monitoring never triple-buffers frames (see [Spec 10](10-bus-monitor.md)).
- **Does NOT own**: WinUI timers (`DispatcherQueueTimer` lives in `App`), file serialization (lives in `Storage`), or periodic send UI.

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Session;

public interface ISessionTap
{
    string Id { get; }
    bool IsEnabled { get; set; }
    void OnFrame(in DataFrame frame);
}

// ADR-0017: pre-framing raw byte chunk & passive tap for binary protocol framers (e.g. Modbus RTU t3.5).
// Immutability/Z4 contract: Bytes is never mutated or pooled after publication; taps must not mutate
// Bytes, block, or re-enter IPortSession writes. TX chunks are enqueued under _writeLock and drained
// via a single-drainer trampoline strictly after _writeLock is released.
public readonly record struct RawByteChunk(
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    ReadOnlyMemory<byte> Bytes,
    int BaudRate,
    byte ChannelId = BusChannelIds.Default);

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
    long EvictedFrameCount { get; } // Tracks bounded UI ring-buffer evictions ("display trimmed, disk unaffected")
    long LatestSequenceId { get; }
    long OldestSequenceId { get; }
    int MaxFrames { get; }
    long MaxTotalBytes { get; }

    void Append(in DataFrame frame);
    int CopySince(long afterSequenceId, List<DataFrame> destination, int maxCount = 2000);
    int CopyLatest(List<DataFrame> destination, int maxCount); // v2.1 (M11): newest maxCount frames in ascending SequenceId order, O(maxCount); 0 for NullFrameStore
    long ClearedThroughSequenceId { get; } // v2.1 (M11): LatestSequenceId captured at the most recent Clear(); 0 if never cleared (NullFrameStore: 0)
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

// v2.1 (M11): result of a completed tracked write (also consumed by MCP serial_send/serial_run_sequence).
public readonly record struct SendOutcome(long SequenceId, int BytesSent);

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

    // v2.0 (M7): Optional pre-open reconnect port claimer invoked on a background thread inside
    // _lifecycleLock BEFORE TransitionState(Connecting) and BEFORE OpenTransportAndStartLoopsLockedAsync.
    // Must be fast/non-blocking, must NOT call back into IPortSession lifecycle methods (deadlock risk),
    // and must marshal any UI notifications to the UI dispatcher. Returning false (or throwing) aborts
    // reconnect immediately without flashing Connecting, touching the OS handle, or retrying backoff.
    Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

    event EventHandler<SessionStateChangedEventArgs>? StateChanged;
    event EventHandler<SessionErrorEventArgs>? ErrorOccurred;
    event EventHandler<PinSignals>? PinChanged;

    Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);

    // v2.1 (M11, ADR-0010): tracked TX returns the emitted TX SequenceId and exact wire byte count.
    // SendAsync / SendRawAsync remain convenience wrappers that delegate to these methods
    // (origin = request.Origin / FrameOrigin.User). See "Commit/Drain Emit & Write Lock" below.
    Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default);
    Task<SendOutcome> SendRawWithResultAsync(
        ReadOnlyMemory<byte> payload,
        FrameOrigin origin = FrameOrigin.User,
        CancellationToken ct = default);   // CancellationToken last (CA1068)

    // v2.1 (M11): commits a Marker frame (e.g. MCP agent note "marker:agent_note:<text>") through the same
    // commit/drain path; never touches the transport. Valid in any state (frames are kept while disconnected).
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
}

// --- v2.0 (M7): Process-Wide Atomic Cross-Tab Port Lease Registry ---
public readonly record struct PortLeaseEntry(
    string PortName, // Normalized via DeviceIdentityParser.NormalizePortName ("COM5")
    Guid OwnerTabId,
    string OwnerTabTitle,
    SessionState State);

public interface IPortLeaseRegistry
{
    // Rules:
    // 1. Normalizes portName via DeviceIdentityParser.NormalizePortName ("com5", "COM5", @"\\.\COM5" -> "COM5").
    // 2. Virtual non-exclusive ports (prefix "DEMO-", e.g. DEMO-LOOPBACK / DEMO-BUS-A / DEMO-BUS-B) bypass
    //    exclusivity: TryAcquire returns true without inserting a lock entry; TryGetOwner returns null.
    // 3. Re-entrant same-tab acquire: if OwnerTabId == tabId already holds portName, TryAcquire succeeds
    //    (returns true) and updates OwnerTabTitle / State in place.
    bool TryAcquire(string portName, Guid tabId, string tabTitle, SessionState initialState, out PortLeaseEntry existingOwner);
    void UpdateState(string portName, Guid tabId, string tabTitle, SessionState state);
    void Release(string portName, Guid tabId);
    void ReleaseAllForTab(Guid tabId);
    PortLeaseEntry? TryGetOwner(string portName);
    IReadOnlyList<PortLeaseEntry> GetAll();
    event EventHandler? Changed;
}
```

---

## 3. Core Flows & Pipeline Architecture

### RX Pipeline (Two Decoupled Tasks)
1. **Serial Read Loop Task**:
   - Allocates a 4 KB read buffer, loops `await _transport.ReadAsync(buf, ct)`.
   - Stamps **one single authoritative timestamp** immediately on read completion (`DateTimeOffset.Now` anchored to monotonic ordering) so UI display and `FileRecorderTap` share the exact same millisecond local-time timestamp.
   - Copies exact `bytesRead` slice into an owned `byte[]`, advances a monotonic cumulative byte counter (`endByteOffset += bytesRead`), and pushes `(chunkSeq, endByteOffset, bytes, timestamp)` into a bounded `Channel<RawChunk>(capacity: 256, FullMode = BoundedChannelFullMode.DropOldest)`. **Drop-oldest, never `Wait`**: blocking the read loop lets the OS driver buffer overflow and lose bytes invisibly; instead the pipeline task detects `chunkSeq` gaps on drain, computes exact `droppedBytes = chunk.EndByteOffset - chunk.Bytes.Length - lastEndByteOffset`, and emits a `Marker` frame recording the dropped byte count, so any loss is explicit in the UI, the frame store, and the disk recording.
   - On `SerialTransportException(DeviceRemoved)`: transitions to `Reconnecting` (if `AutoReconnectEnabled`) or `Disconnected`, emits a `Marker` frame and `ErrorOccurred`, and exits cleanly.
2. **Session Pipeline Task**:
   - Drains `Channel<RawChunk>` and feeds chunks into the active `IPacketFramer`.
   - Uses a non-allocating timeout wait (`framer.NextFlushDelay`) so idle gaps call `framer.Flush()` reliably.
   - Each emitted packet receives an atomically incremented `SequenceId = Interlocked.Increment(ref _seq)`, becomes a `DataFrame`, and fans out synchronously (non-blocking) to:
     1. `FileRecorderTap` / attached enabled `ISessionTap`s (each wrapped in `try/catch` so a faulty tap can never kill the RX pipeline — **single raw byte source guarantees what you see equals what is recorded**)
     2. `RawFrameStore.Append(frame)` (UI pause NEVER stops ingestion or disk recording!)
     3. `TrafficCounterTap.OnFrame(frame)`

### TX Pipeline (`SendAsync`)
1. Encode `SendRequest.RawInput` using `HexCodec` (if `Hex`) or `EncodingRegistry` (if `Text`).
2. Append `LineEndingKind` bytes (for Text, or if explicitly configured).
3. If `ChecksumProviderId` is set, compute checksum bytes via `IChecksumRegistry` and append.
4. Write final payload via `await _transport.WriteAsync(finalBytes, ct)`.
5. Emit a `DataFrame(seq, now, FrameDirection.Tx, finalBytes, Origin: request.Origin)` through the same tap fan-out (`RawFrameStore`, `TrafficCounterTap`, `FileRecorderTap`).

### Commit/Drain Emit & Write Lock (v2.1 `M11`, ADR-0010)
- `EmitFrame` is split into two phases:
  1. **`CommitFrame(direction, payload, timestamp, origin)`** — under `_emitLock`: assign `++_sequenceId`, `RawFrameStore.Append`, `TrafficCounterTap.OnFrame`, enqueue into `_tapDeliveryQueue`, and claim the drainer role if free. Returns whether the caller must drain.
  2. **`DrainTaps()`** — the existing single-drainer trampoline, executed **outside every lock**.
- RX and Marker paths call `CommitFrame` + `DrainTaps` back-to-back (identical behavior to v2.0).
- Tracked TX (`SendRawWithResultAsync`): `ct.ThrowIfCancellationRequested()` -> `await _writeLock.WaitAsync(ct)` -> `ct.ThrowIfCancellationRequested()` -> `await transport.WriteAsync(payload, ct)` -> `CommitFrame(Tx, ..., origin)` -> **release `_writeLock`** -> `DrainTaps()` if claimed. `_writeLock` is a **new per-session field** (v2.0 has no session-level write lock; transport locks alone do not order TX `SequenceId`s). Concurrent writers can never interleave bytes on the wire or invert TX `SequenceId`s, and tap fan-out latency never extends `_writeLock` (a tap that synchronously sends from `OnFrame` cannot deadlock).
- If an `Origin == FrameOrigin.Mcp` write throws (cancellation/timeout/transport) **after** `WriteAsync` was invoked, `CommitFrame(Marker, "marker:tx_aborted:<payloadLength>", Mcp)` is committed before rethrowing. Non-MCP failure behavior is unchanged.
- `AppendMarker(text, origin)` = `CommitFrame(Marker, UTF-8(text), now, origin)` + `DrainTaps()`.

### Auto-Reconnect Flow (`ReconnectCoordinator`)
1. Triggered only when an **unexpected** disconnect (`DeviceRemoved`) happens and `AutoReconnectEnabled == true`. (User-initiated `DisconnectAsync()` NEVER triggers auto-reconnect!)
2. Captures full session context: `(targetIdentity, targetConfig, activeDtr, activeRts)` — **active `ISessionTap`s including `FileRecorderTap` remain attached and uninterrupted across reconnects**.
3. Listens to `IPortDiscoveryService.PortsChanged`. When a port arrives whose `Identity.Fingerprint == targetIdentity.Fingerprint` (even if `COM5` became `COM9`!):
   - Waits **300 ms driver settle delay** (per `serial-quirks.md`).
   - The backoff loop stays in `ReconnectCoordinator` **outside** `_lifecycleLock` (`300 ms -> 600 ms -> 1200 ms -> 2000 ms`). Each attempt calls `TryReconnectMatchedPortAsync` **once**. Do **not** loop the three `Open` calls inside a single lock hold.
   - Each attempt, after `_lifecycleLock` is taken and **before** `TransitionState(Connecting)` and **before** `OpenTransportAndStartLoopsLockedAsync`, invokes `ReconnectPortClaimer?.Invoke(matchedPort)` (if set):
     - If it returns `false` (e.g., another tab already leased `COM9` in `IPortLeaseRegistry`), `PortSession` **does NOT open the OS handle** (avoiding DTR/RTS glitches and a `PortBusy` retry storm), does **not** run the remaining attempts, stops `ReconnectCoordinator` immediately, emits `marker:disconnected`, and transitions `Reconnecting -> Disconnected` (without emitting a redundant generic `ErrorOccurred(PortBusy)` that would overwrite the claiming workspace's targeted tab-conflict banner).
     - If it returns `true`, transition to `Connecting` and call `OpenTransportAndStartLoopsLockedAsync` **once** for this attempt. A rejected claim must not flash `Connecting`.
   - If that `Open` throws, transition back to `Reconnecting` on the **original** target port (Spec 07 releases `_pendingReconnectLeasePort` on that fallback) and return `false`. The coordinator may delay and invoke the next attempt, which **must call `ReconnectPortClaimer` again**. A lease released by the failed attempt does not cover a later `Open`.
   - On success, restores explicit DTR/RTS state and transitions `Reconnecting -> Connected`, updating `CurrentPort` to the new COM number. `ReconnectAttempt` is reported via `StateChanged`.
4. Calling `DisconnectAsync()` while in `Reconnecting` immediately cancels waiting and transitions to `Disconnected`.

### Strict Shutdown Ordering (`DisconnectAsync` / `DisposeAsync`)
1. Cancel and await the Serial Read Loop task exit.
2. Drain/stop the Session Pipeline task.
3. Close and dispose `ISerialTransport` (never close the OS handle while a read is still racing).
4. On full `DisposeAsync`, detach/flush taps (e.g., `FileRecorderTap`) after the pipeline stops.

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **`RawFrameStore` hits capacity** (default `MaxFrames = 10_000`, `MaxTotalBytes = 16 * 1024 * 1024`) | Evicts oldest frames FIFO until both `Count <= MaxFrames` and `TotalBytes <= MaxTotalBytes`. Always keeps at least the newest single frame even if it exceeds limit. |
| **`ClearFrames()` called while UI `UiFrameBatcher` is polling** | `RawFrameStore.Clear()` clears buffer entries but **does NOT reset `LatestSequenceId`** (monotonic counter keeps advancing). UI detects `OldestSequenceId > lastRenderedSeq` or `Count == 0` and resets its visual list cleanly with zero race condition. |
| **Switching `FramingOptions` or `ReceiveViewMode` mid-session** | Flushes any pending bytes from the old framer before swapping to the new framer on the pipeline task. |
| **Calling `SendAsync` when `Disconnected` or `Reconnecting`** | Throws/reports clear `SerialErrorKind.PortNotFound` / invalid state without crashing. |
| **A tap throws an exception inside `OnFrame`** | Isolate per-tap exceptions, surface via diagnostic log/event, and continue delivering the frame to all other taps (never drop `RawFrameStore` or `FileRecorderTap`). |
| **Session pipeline stalls and the raw chunk channel hits capacity** | `DropOldest` evicts oldest chunks; the read loop is never blocked. Pipeline detects the `chunkSeq` gap and emits a `Marker` data-loss frame with the dropped byte count (surfaced in UI status and recording). |
| **Re-entering `ConnectAsync` while already `Connecting` or `Connected`** | Serialize lifecycle transitions via `SemaphoreSlim(1, 1)` (`_lifecycleLock`); cleanly disconnect previous transport if switching ports. |

---

## 5. Threading & Performance Budget

- `RawFrameStore` uses a short `Lock` (C# 13 `System.Threading.Lock`) around ring-buffer indexing (`O(1)` append/evict, fast slice copy in `CopySince`).
- `AttachTap` / `DetachTap` use copy-on-write snapshot array so the hot RX fan-out loop iterates lock-free!
- Every `ISessionTap.OnFrame` MUST be O(1) non-blocking (Spec 00 invariant 5); slow work belongs on the tap's own async queue. A blocking tap is a contract violation, not a supported scenario.
- Sustained throughput target: `>= 90 KB/s` (921600 baud) with flat managed heap after ring buffer fills.

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Session/`)

- `RawFrameStoreTests`: bounded by `MaxFrames`, bounded by `MaxTotalBytes`, `CopySince` returns exact deltas, `CopyLatest` returns the newest tail in ascending order, `Clear()` preserves monotonic `LatestSequenceId` and sets `ClearedThroughSequenceId`, concurrent writer + reader stress test.
- `DataFrameLayoutTests` (v2.1): `Unsafe.SizeOf<DataFrame>() == 48` exactly on x64; `new DataFrame(seq, ts, dir, payload)` yields `Origin == Unknown`; a source guard rejects positional `Deconstruct`.
- `PortSessionCommitDrainTests` (v2.1): a tap blocking `50 ms` in `OnFrame` does not delay a concurrent `SendRawWithResultAsync` beyond its own write; a tap that synchronously calls `SendRawAsync` from `OnFrame` completes without deadlock; two concurrent tracked writers produce contiguous, non-interleaved payloads with monotonic TX `SequenceId`s; an MCP-origin write cancelled after `WriteAsync` started commits `marker:tx_aborted:<n>`; `AppendMarker` commits a Marker with the requested origin.
- `PortSessionTests` (using `LoopbackSerialTransport` + fake `IPortDiscoveryService`):
  - Full lifecycle transitions: `Disconnected -> Connecting -> Connected -> Disconnected`.
  - TX pipeline appends line ending + CRC16-Modbus and records TX frame in `RawFrameStore`.
  - RX pipeline frames chunks and fans out to custom mock `ISessionTap`.
  - Simulated unplug moves state to `Reconnecting`; firing fake `PortsChanged` with same `DeviceIdentity` on a **different COM port** auto-reconnects to `Connected`.
  - Manual `DisconnectAsync()` during `Reconnecting` cancels reconnect cleanly.
  - Faulty `ISessionTap` throwing `InvalidOperationException` does not break RX pipeline.
  - Stalled-pipeline channel overflow drops oldest chunks, never blocks the read loop, and emits a `Marker` data-loss frame with the correct dropped byte count.
