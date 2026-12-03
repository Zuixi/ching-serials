# Spec 10: Dual-Port Passive Bus Monitor (`ChingSerials.Core.Session` + `ChingSerials.App/Shell`)

- **Owned Directories**: `src/ChingSerials.Core/Session/BusMonitor*`, `src/ChingSerials.Core/Session/NullFrameStore.cs`, `src/ChingSerials.Core/Transport/ReadOnlySerialTransportDecorator.cs`, `src/ChingSerials.App/Blocks/BusMonitorBar/`, `src/ChingSerials.App/Shell/BusMonitor*`
- **Scope Milestone**: v2.0 (`M9`)
- **Related ADRs**: [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md), [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - **Strictly-Passive Hardware Guard (`ReadOnlySerialTransportDecorator`)**: Transport wrapper enforcing zero-write and zero-pin-mutation invariants at the lowest I/O boundary.
  - **Zero-Retention Internal Store (`NullFrameStore : IRawFrameStore`)**: Stateless discard store passed to internal `SessionA` and `SessionB` via `PortSession`'s `internal` `IRawFrameStore` constructor seam so dual-port monitoring never allocates duplicate ring buffers.
  - **Dual-Port Arrival-Order Merger (`IBusMonitorSession`, `BusMonitorSession`)**: Coordinates two read-only `PortSession` instances (`Channel A` and `Channel B`), merges incoming RX frames in **host arrival order** into a single authoritative `IRawFrameStore` with unified monotonic `SequenceId`s, true unmodified `Timestamp`s, and `DataFrame.ChannelId` (`1` or `2`), aggregates per-channel + combined `BusTrafficSnapshot`, and fans out merged frames to `IFileRecorder` and `IWaveformEngine`.
  - **Hardware-Free Demo Bus Simulator (`DemoBusSimulator`)**: Virtual `DEMO-BUS-A` (`Host TX`) and `DEMO-BUS-B` (`Device RX`) request-response traffic generator for zero-hardware testing and UI verification (resolves both virtual `LoopbackSerialTransport` handles via the tab's scoped `SwitchableSerialTransportFactory` for passive `InjectRx` feeding).
  - **Bus Monitor Tab UI (`BusMonitorBarView`, `BusMonitorHost`)**: Dedicated tab type (`Ctrl+Shift+T` or `+ -> New Bus Monitor`) with dual port pickers, customizable channel aliases (`TX / RX`, `Host / MCU`), shared-by-default serial parameters (with optional `Independent B Config` toggle), compact read-only live pin indicators (`CTS/DSR/CD/RI`) inside `BusMonitorBar`, channel filter (`All | A | B`) inside `ReceiveViewport`, and complete omission of `SendComposer` and `ToolShelf`.
  - **MCP Read-Only Exposure (v2.1 `M11`, ADR-0010)**: Bus Monitor tabs remain observable through MCP (`serial_discover` including `pins_a` / `pins_b`, `serial_read`, `serial_waveform_summary`, `serial_log` notes and captures, which never touch either port), while every write / sequence / break / pin mutation is rejected at the policy layer (`BUS_MONITOR_READ_ONLY`) and structurally impossible through `ReadOnlySerialTransportDecorator`.
- **Does NOT own (Explicit Non-Goals for v2.0)**:
  - **Transparent A↔B Bridging / MITM Forwarding**: Software never forwards bytes from Port A to Port B; users tap hardware TX/RX lines passively via two USB-UART RX pins or RS-485 sniffers.
  - **Sub-millisecond Hardware Timestamp Sorting**: USB-UART bulk transfers have inherent `0.5–2 ms` OS/USB scheduling jitter; `BusMonitorSession` merges in arrival order and preserves each frame's true read-completion timestamp verbatim without artificial timestamp rewriting.

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core;

public static class BusChannelIds
{
    public const byte Default = 0;  // Single-port session
    public const byte ChannelA = 1; // Bus Monitor Channel A (e.g., Host -> Device)
    public const byte ChannelB = 2; // Bus Monitor Channel B (e.g., Device -> Host)
}

// Updated in DataFrame.cs (0-byte struct size increase — fits in alignment padding after 1-byte FrameDirection):
public readonly record struct DataFrame(
    long SequenceId,
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    ReadOnlyMemory<byte> Payload,
    byte ChannelId = BusChannelIds.Default,
    FrameOrigin Origin = FrameOrigin.Unknown); // v2.1 (M11): appended after ChannelId; 48-byte layout preserved
```

```csharp
namespace ChingSerials.Core.Session;

public sealed record BusMonitorConnectOptions(
    PortDescriptor PortA,
    PortDescriptor PortB,
    SerialConfig ConfigA,
    SerialConfig? IndependentConfigB = null, // null = mirror ConfigA (InitialDtr=false, InitialRts=false, FlowControl=None forced)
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
    Monitoring,           // Both Channel A and Channel B connected
    DegradedReconnecting, // One or both channels unplugged and awaiting hot-plug return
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
    Func<byte, PortDescriptor, bool>? ReconnectPortClaimer { get; set; } // Invoked with (channelId, candidate) before opening a returning port on reconnect
    Action<byte, string>? ReconnectPortReleaser { get; set; }            // Invoked with (channelId, portName) if ConnectAsync throws after claimer returned true

    event EventHandler<BusMonitorStateChangedEventArgs>? StateChanged;
    event EventHandler<SessionErrorEventArgs>? ErrorOccurred;
    event EventHandler? PinsChanged;

    Task StartAsync(BusMonitorConnectOptions options, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);

    // MUST forward immediately to both internal SessionA.UpdateFraming(...) and SessionB.UpdateFraming(...)
    // and retain the updated options for subsequent opens/reconnects (frames are cut inside SessionA/SessionB).
    void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode);
    void ClearFrames();
    void ResetCounters();

    // v2.1 (M11, ADR-0010): commits a Marker (e.g. MCP agent note) into the merged store with a fresh merged
    // SequenceId; never touches either port, so the strictly-passive invariant is preserved.
    void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown);

    void AttachTap(ISessionTap tap);
    void DetachTap(string tapId);
}
```

---

## 3. Core Flows & Safety Architecture

### 3.1 Defense-in-Depth Read-Only Guard (`ReadOnlySerialTransportDecorator`)
1. Wraps `ISerialTransport` via an internal `ReadOnlySerialTransportFactory` passed into `SessionA` and `SessionB`.
2. On `OpenAsync(portName, config, ct)`, sanitizes `config = config with { InitialDtr = false, InitialRts = false, FlowControl = SerialFlowControl.None }` so opening a passive sniffer never pulses reset lines or asserts RTS/XOFF onto a live bus.
3. `WriteAsync`, `SetDtr`, `SetRts`, and `SendBreakAsync` unconditionally throw `InvalidOperationException("Bus monitor transport is strictly read-only.")`.

### 3.2 Mandatory Single Frame Buffer (`NullFrameStore`)
1. `PortSession` widens **both** its `private readonly IRawFrameStore _frames;` field and its `internal PortSession(..., IRawFrameStore frameStore, ...)` constructor parameter from concrete `RawFrameStore` to `IRawFrameStore` (zero changes to `PortSession` public API or pipeline behavior; `Frames`, `Append`, and `Clear` are all interface members).
2. `BusMonitorSession` **MUST** pass `NullFrameStore.Instance` into both internal `SessionA` and `SessionB` (`NullFrameStore.Append` is a pure no-op; `Count == 0`, `TotalBytes == 0`).
3. `IBusMonitorSession.Frames` owns the **single** `RawFrameStore` instance for the tab — eliminating 3x ring-buffer memory duplication under dual 921600 baud streams. UI (`ReceiveViewport`), `FileRecorderTap`, `FrameExporter`, and `WaveformTap` attach exclusively to `IBusMonitorSession`.

### 3.3 Arrival-Order Merge (`Rx` + `Marker`, Unmodified Timestamps)
1. Internal `SessionA` and `SessionB` attach lightweight forwarding taps (`ChannelForwarderTap(BusChannelIds.ChannelA)` and `ChannelForwarderTap(BusChannelIds.ChannelB)`).
2. **Mandatory `Marker` Forwarding**: `ChannelForwarderTap` **MUST forward both `FrameDirection.Rx` AND `FrameDirection.Marker`** (ignoring `FrameDirection.Tx` only). Forwarding `Marker` frames (`marker:data_loss:{bytes}`, `marker:device_removed:{port}`, `marker:reconnected:{port}`) preserves per-channel byte-loss alerts in `ReceiveViewport` and `FileRecorderTap`, and lets `WaveformTap` trigger `OnStreamDiscontinuity()` on `marker:data_loss:*` (and `Reset()` on `marker:device_removed:*`) so `JustFloat` never stitches pre-drop and post-drop fragments into a corrupt frame while never swallowing clean post-reconnect frames!
3. `BusMonitorSession.EmitMergedFrame` executes under a short `Lock` (`_mergeLock`):
   - Assigns `seq = ++_mergedSequenceId` strictly monotonically.
   - **Preserves `frame.Timestamp` verbatim** (never clamps or rewrites timestamps; if OS thread scheduling delivers a Channel B read completion `0.2 ms` after a slightly newer Channel A timestamp, both true timestamps remain intact).
   - Tags `ChannelId = BusChannelIds.ChannelA` or `ChannelB` on both `Rx` and `Marker` frames **and copies `source.Origin`** (never leaves an MCP note as `Unknown`). TX frames are still dropped.
   - Appends to `IBusMonitorSession.Frames` and fans out non-blockingly (`O(1)`) to attached taps (`IFileRecorder`, `IWaveformEngine`).

### 3.4 Atomic Dual-Open & Slot-Safe Hot-Plug Reconnect
1. **Validation & Atomic Port Lease**:
   - Normalizes port names via `DeviceIdentityParser.NormalizePortName` and rejects `PortA == PortB` immediately with `SerialErrorKind.InvalidConfig`.
   - In `BusMonitorWorkspace`, acquires **both** `PortA` and `PortB` leases via `IPortLeaseRegistry.TryAcquire` before calling `StartAsync` (releasing `PortA` immediately in `catch`/`finally` if `PortB` is already leased or if `StartAsync` fails; virtual `DEMO-*` ports bypass exclusivity automatically).
2. **Atomic Hardware Startup**:
   - Opens `SessionA` first, then `SessionB`.
   - If `SessionB.ConnectAsync` fails (e.g., `PortBusy` by an external process), `BusMonitorSession` **immediately disconnects `SessionA`** and returns to `Disconnected`, surfacing the exact failing port name (`COM8: PortBusy`) so a half-open state never occurs on initial connect.
3. **Degraded Mid-Capture Unplug & Ambiguous-Dongle Protection**:
   - Once `Monitoring` is active, if one adapter unplugs mid-capture while the other remains alive, `BusMonitorSession` enters `DegradedReconnecting` — **continuing to capture and record traffic from the surviving channel** while watching for the unplugged slot's device to return.
   - **Inner sessions do not auto-reconnect**: `PortSession.AutoReconnectEnabled` defaults to `true`. `BusMonitorSession` **MUST** set `SessionA.AutoReconnectEnabled = false` and `SessionB.AutoReconnectEnabled = false` immediately after construction and never turn them back on. Otherwise each inner `ReconnectCoordinator` opens on fingerprint match, skipping both the slot rule and `IBusMonitorSession.ReconnectPortClaimer`. Because an inner `PortSession` with `AutoReconnectEnabled == false` emits `ErrorOccurred(DeviceRemoved)` + `marker:disconnected` and transitions to `Disconnected` (not `Reconnecting`), `BusMonitorSession` intercepts inner `ErrorOccurred(DeviceRemoved)`, transitions that slot's synthetic `StateA`/`StateB` to `SessionState.Reconnecting` (monitor state -> `DegradedReconnecting`), emits `marker:device_removed:{portName}` tagged with `ChannelId`, and runs its own slot-aware `IPortDiscoveryService.PortsChanged` watcher.
   - **Slot-Bound Identity Disambiguation & Pre-Open Lease Claim (`DeviceIdentityConfidence.TopologyPath`)**:
     - Reconnect candidates MUST NOT match the port currently open in the surviving slot (`NormalizePortName(candidate.PortName) != NormalizePortName(survivingPortName)`).
     - Before calling `ConnectAsync` on a returning candidate port for slot `channelId` (`BusChannelIds.ChannelA` or `ChannelB`), `BusMonitorSession` **MUST invoke `ReconnectPortClaimer?.Invoke(channelId, candidate)`** (which `TryAcquire`s **only that slot**). If it returns `false`, do **not** call `ConnectAsync`, stay in `DegradedReconnecting`, and do **not** `Release` the surviving slot or call `ReleaseAllForTab`.
     - If the claimer returns `true` and `ConnectAsync` then throws, `BusMonitorSession` catches the exception, invokes **`ReconnectPortReleaser?.Invoke(channelId, candidate.PortName)`** so `BusMonitorWorkspace` releases **only** that slot's pending name, and stays in `DegradedReconnecting`. Inner `ConnectAsync` failure transitions that `PortSession` to `Disconnected`, not a monitor-wide `Reconnecting` that drops every lease ([Spec 07 §2.3](07-ui-workbench.md)).
     - **Bounded re-open retry**: when a returning candidate is found but `ConnectAsync` fails (typically a transient access-denied while the USB-serial driver settles), the reconnect consumer retries with a bounded backoff (default 300/600/1200/2000 ms; internal `ReconnectRetryDelays` test seam), re-reading `IPortDiscoveryService.GetPorts()` each time. A newer `PortsChanged` snapshot supersedes the wait and restarts the budget; once the budget is spent the slot stays `DegradedReconnecting` until the next `PortsChanged`. `StopAsync`/`DisposeAsync` cancel a pending backoff immediately.
     - **One error per reconnect episode**: while a slot is pending, only the first non-removal inner error is forwarded through ``ErrorOccurred``; repeats from retry attempts are traced and suppressed so a single unplug cannot spam banners. The throttle re-arms when the slot is marked pending again.
     - **Ordered state delivery**: ``StateChanged`` transitions are enqueued under the state lock and delivered by a single drainer, so subscribers always observe ``Old == previous New`` and a throwing subscriber never blocks later deliveries.
     - **Initial reconcile**: after a slot is marked pending, the consumer is woken once to reconcile against `GetPorts()`, so a device that re-enumerated before the removal was processed (and will never raise another `PortsChanged`) still reconnects.
     - Note on USB CH340/CP2102 without serial numbers: Windows `CfgMgr32` assigns **`DeviceIdentityConfidence.TopologyPath`** (`loc:...` per physical USB hub/port), which **uniquely distinguishes** two unserialized USB-TTL dongles plugged into different USB ports — auto-reconnect **is allowed** when `Confidence >= DeviceIdentityConfidence.TopologyPath` (`SerialNumber` or `TopologyPath`)!
     - If **both** Slot A and Slot B unplug and share an **ambiguous low-confidence identity** (**`Confidence < DeviceIdentityConfidence.TopologyPath`**, i.e., `InstanceId` or `PortNameOnly` without USB port location) and return on changed COM numbers, `BusMonitorSession` **aborts auto-reconnect (`State -> Disconnected`)** and emits `ErrorOccurred` (`Error_BusMonitorAmbiguousReconnect`) rather than risking silently swapping `Channel A` and `Channel B`!

### 3.5 Live Framing Propagation (`UpdateFraming`)
- Because packetization executes inside the inner `SessionA` and `SessionB` pipelines (the merger does **not** re-frame bytes), `BusMonitorSession.UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode)` **MUST**:
  1. Persist `(options, activeViewMode)` on `BusMonitorSession` so future `StartAsync` calls and reconnects use the latest framing.
  2. Immediately forward `SessionA.UpdateFraming(options, activeViewMode)` and `SessionB.UpdateFraming(options, activeViewMode)` so switching `Text <-> HEX` or `Auto / Timeout / Delimiter / Immediate` in `ReceiveViewport` takes effect live on both channels.

### 3.6 Recording & Export Rules (`.bin` Explicitly Rejected)
- Unframed raw binary (`.bin`) files contain no channel boundary metadata and cannot represent interleaved two-port traffic faithfully.
- **Hard Rule**:
  - `FileRecorderTap.StartAsync` throws `ArgumentException` if `format == RecordingFormat.RawBinary` when `channelAAlias` / `channelBAlias` are set.
  - `FrameExporter.ExportAsync` throws `ArgumentException` if `options.Format == ExportFormat.RawBinary` when `ChannelAAlias` / `ChannelBAlias` are set.
  - `BusMonitorHost` / `StatusStrip` **omits `.bin` from Record and Export format pickers**, offering `TimestampedTextLog` (`.log`), `TimestampedHexLog` (`.log`), and `Csv` (`.csv`) formatted with `[AliasA]` / `[AliasB]` columns.

---

## 4. UI Layout & Guardrails

- **Top — `BusMonitorBarView`** (replaces `ConnectionBarView` in Bus Monitor tabs):
  - **Channel A Selector**: Teal badge `[A]` + editable alias pill (`Host` / `TX`, max 8 chars) + Port A picker (showing cross-tab `IPortLeaseRegistry` badges).
  - **Channel B Selector**: Violet/Amber badge `[B]` + editable alias pill (`MCU` / `RX`, max 8 chars) + Port B picker + **`Swap A↔B`** button (enabled when disconnected).
  - **Config Pill (`115200 · 8N1 · Passive`)**: Flyout configures shared baud/data/parity/stop bits + optional *"Independent Channel B parameters"* switch + compact read-only live pin status (`A: CTS/DSR/CD/RI`, `B: CTS/DSR/CD/RI`) + passive safety notice (*"Strictly passive: TX, DTR, and RTS are locked off"*).
  - **Right Controls**: Center Waveform Layout pill (`Log | Split | Plot`, `Alt+W`), Settings gear button (no `ToolShelf` toggle button).
  - **Primary Action (`F5`)**: **"Start Monitor (F5)"** / **"Stop (F5)"**.
- **Center — `ReceiveViewport` (+ optional Split `WaveformViewport`)**:
  - Reuses `ReceiveViewportView` with a segmented channel filter pill (`All | [A] | [B]`) bound to `DisplayOptions.BusChannelFilter` and distinct semantic badges for Channel A vs Channel B.
  - `WaveformViewport` (`M8`) allows filtering `WaveformParserOptions.SourceChannelFilter` (`All`, `Channel A only`, `Channel B only`).
- **Bottom & Right**: `SendComposer` and `ToolShelf` are completely absent (`Panels/LineSignals/**` remains untouched single-port code).

---

## 5. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **User selects the same COM port for Channel A and Channel B** | Inline validation blocks Start button (`Error_BusMonitorSamePort`). |
| **Port A succeeds on open, Port B fails with `PortBusy`** | `BusMonitorSession` immediately disconnects Port A and releases both leases in `IPortLeaseRegistry`; shows actionable `InfoBar` naming Port B. |
| **Two non-USB / missing-location adapters (`Confidence < TopologyPath`) both unplug at once** | Auto-reconnect refuses to guess A vs B assignment when `Confidence < DeviceIdentityConfidence.TopologyPath` and COM numbers differ; transitions to `Disconnected` with localized banner (`TopologyPath` USB dongles on distinct ports still reconnect normally). |
| **One slot returns on a COM port another tab already leased** | `ReconnectPortClaimer` returns `false` before `ConnectAsync`. That slot stays `DegradedReconnecting`. The surviving slot's lease and OS handle stay. No `ReleaseAllForTab`. |
| **Claim succeeds, then `ConnectAsync` throws `PortBusy`** | `Release` only that slot's pending name. The other slot stays leased and monitoring. |
| **Internal `SessionA` drops raw chunks (`marker:data_loss`)** | `ChannelForwarderTap` forwards `FrameDirection.Marker` with `ChannelId = ChannelA` into `IBusMonitorSession`, surfacing the loss in UI/recording and triggering `WaveformTap` resynchronization. |
| **Caller attempts `RecordingFormat.RawBinary` on Bus Monitor** | Rejected in Core (`ArgumentException`) and omitted in Bus Monitor UI format pickers. |
| **Dual 921600 baud flood (`~184 KB/s` aggregate)** | Internal `SessionA`/`SessionB` use `NullFrameStore.Instance` (0 bytes retained); single `IBusMonitorSession.Frames` ring buffer enforces `MaxBufferedFrames` / `MaxTotalBytes` cleanly. |

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Session/`)

- `ReadOnlySerialTransportDecoratorTests`: verifies `OpenAsync` strips `InitialDtr`/`InitialRts`/`FlowControl` and `WriteAsync`/`SetDtr`/`SetRts`/`SendBreakAsync` throw `InvalidOperationException`.
- `NullFrameStoreTests`: verifies `Append` retains zero frames/bytes while satisfying `IRawFrameStore` invariants.
- `BusMonitorSessionTests`:
  - Verifies internal `SessionA`/`SessionB` retain `0` frames via `NullFrameStore`.
  - Rejects identical `PortA` and `PortB` names; rolls back `PortA` cleanly when `PortB.OpenAsync` throws `PortBusy`.
  - Arrival-order merge assigns monotonic `SequenceId`, preserves exact unmodified `Timestamp`s, tags `ChannelId` (`1` vs `2`), and copies `FrameOrigin` (an MCP note remains `Mcp`).
  - Internal `SessionA` / `SessionB` stay at `AutoReconnectEnabled == false` for the lifetime of the monitor (no inner `ReconnectCoordinator` opens).
  - Single-slot unplug enters `DegradedReconnecting` while surviving channel keeps streaming; single-slot replug claims only that slot and reconnects without touching the surviving port. A failed claim, or a claim followed by `ConnectAsync` throwing, releases only the pending slot and leaves the surviving lease in place. Dual unplug of ambiguous `VidPid`-only dongles aborts reconnect safely instead of swapping channels.
- `FrameExporterTests` & `FileRecorderTapTests`: verifies `[AliasA]` / `[AliasB]` output in `.log`/`.csv` and `ArgumentException` rejection on `RawBinary` when channel aliases are active.
