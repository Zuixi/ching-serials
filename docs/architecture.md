# Ching Serials Architecture & Component Design

> **North Star**: A world-class, effortless Windows serial debugging tool built on **high-cohesion, low-coupling, composable building blocks** — clean and simple on the surface, rock-solid at 921600 baud underneath, and extensible from v1.0 to v2 without modifying core plumbing.

### Related Documentation
- **Specs (per block)**: [00-shared-contracts](specs/00-shared-contracts.md) · [01-discovery](specs/01-discovery.md) · [02-transport](specs/02-transport.md) · [03-processing](specs/03-processing.md) · [04-session](specs/04-session.md) · [05-automation](specs/05-automation.md) · [06-storage](specs/06-storage.md) · [07-ui-workbench](specs/07-ui-workbench.md) · [08-ui-receive-viewport](specs/08-ui-receive-viewport.md) · [09-waveform](specs/09-waveform.md) · [10-bus-monitor](specs/10-bus-monitor.md) · [11-sequence-runner](specs/11-sequence-runner.md) · [12-mcp](specs/12-mcp.md) · [12-network-forwarding](specs/12-network-forwarding.md) · [13-cli](specs/13-cli.md) · [14-updates](specs/14-updates.md)
- **Standards**: [Coding & MVVM](standards/coding-and-mvvm.md) · [Acceptance Gates](standards/acceptance-gates.md) · [WinUI 3 & UX](standards/winui3-and-ux.md) · [Localization](standards/localization.md) · [Serial Quirks](standards/serial-quirks.md)
- **Decisions & Tasks**: [ADRs](adr/README.md) · [Milestone Task Board](tasks/README.md) · [Test Strategy](testing/test-strategy.md)
- **Research & References**: [Competitive Survey](competitive/competitive-survey.md) · [MCP Protocol Reference](references/mcp-protocol-reference.md)

---

## 1. Three Composable Axes

Rather than fracturing the codebase into dozens of `.csproj` assemblies, Ching Serials keeps **2 primary production assemblies** (`ChingSerials.Core` + `ChingSerials.App`), **thin v2.1 MCP companions** (`ChingSerials.Mcp.Protocol` class library + `ChingSerials.Mcp` `stdio` relay / `--headless` exe; Core stays MCP-SDK-free), a **v2.2 CLI companion** (`ChingSerials.Cli` standalone `cserial.exe`), and **test assemblies** (`ChingSerials.Core.Tests` + `ChingSerials.IntegrationTests`, `ChingSerials.Mcp.Tests` + `ChingSerials.App.Tests` in v2.1, plus `ChingSerials.Cli.Tests` in v2.2), organizing internals along three orthogonal composable axes:

1. **Core Domain Blocks (`ChingSerials.Core`)**: UI-free, high-cohesion modules with narrow interfaces (`Discovery`, `Transport`, `Processing`, `Session`, `Automation`, `Storage`, v2.0 `Waveform`, v2.1 `Mcp` / `Forwarding`, and v2.3 `Updates`).
2. **Data Pipeline & Tap Blocks**: Pluggable TX/RX processors and side-channel consumers (`IPacketFramer`, `IByteCodec`, `IChecksumProvider`, `ISessionTap`, `IWaveformParser`) attached to `PortSession` (or `BusMonitorSession`).
3. **Workbench UI Blocks (`ChingSerials.App`)**: A title-bar `TabView` `MainWindow` (v2.0 `ADR-0008`) hosting per-tab DI-scoped `WorkbenchHost` / `BusMonitorHost` instances with independent UI blocks (`ConnectionBar`, `BusMonitorBar`, `ReceiveViewport`, center split `WaveformViewport`, `SendComposer`, `StatusStrip`) plus a lazy-loaded `ToolShelf` (`IToolPanel`).

```mermaid
flowchart TB
    subgraph App["ChingSerials.App (WinUI 3)"]
        Tabs["MainWindow Title-Bar TabView (v2.0 Per-Tab DI Scope)"]
        Shell["WorkbenchHost / BusMonitorHost"]
        UI_Conn["ConnectionBar / BusMonitorBar Block"]
        UI_Recv["ReceiveViewport Block"]
        UI_Wave["WaveformViewport Block (v2.0 Split / ScottPlot 5)"]
        UI_Send["SendComposer Block"]
        UI_Shelf["ToolShelf Slot (IToolPanel)"]
        UI_Status["StatusStrip Block"]
        P_Quick["QuickCommands Panel (v1.0)"]
        P_Timer["PeriodicSend Panel (v1.0)"]
        P_Pins["LineSignals Panel (v1.0)"]
        P_Auto["AutoReply Panel (v1.1)"]
        P_Seq["SequenceRunner Panel (v2.0)"]
        P_Fwd["NetworkForward Panel (v2.1 M12)"]

        Tabs --> Shell
        Shell --> UI_Conn
        Shell --> UI_Recv
        Shell --> UI_Wave
        Shell --> UI_Send
        Shell --> UI_Shelf
        Shell --> UI_Status
        UI_Shelf -.-> P_Quick
        UI_Shelf -.-> P_Timer
        UI_Shelf -.-> P_Pins
        UI_Shelf -.-> P_Auto
        UI_Shelf -.-> P_Seq
        UI_Shelf -.-> P_Fwd
    end

    subgraph Core["ChingSerials.Core (Zero UI Dependencies)"]
        Session["Session Orchestrator (PortSession / BusMonitorSession)"]
        Discovery["Discovery Block (CfgMgr32/SetupAPI)"]
        Transport["Transport Block (SerialPortStream + ReadOnlyDecorator)"]
        Processing["Processing Block (Framer/Codec/CRC/ANSI)"]
        Automation["Automation Block (QuickCmd/Periodic/AutoReply/Sequence)"]
        Waveform["Waveform Block (v2.0 Parsers + Ring Buffer)"]
        Forwarding["Forwarding Block (v2.1 M12 TCP/UDP)"]
        Storage["Storage Block (Profiles/Export/Recorder)"]

        Session --> Transport
        Session --> Processing
        Session --> Discovery
        Automation -.->|"ISessionTap / IPortSession"| Session
        Waveform -.->|"ISessionTap"| Session
        Forwarding -.->|"ISessionTap / SendRawAsync"| Session
        Storage -.->|"ISessionTap / IRawFrameStore"| Session
    end

    App -->|"DI Scopes + Interfaces & Events"| Core
```

### Non-Negotiable Boundary Rules

1. **One-way dependency**: `App -> Core`. Zero WinUI / WindowsAppSDK / SkiaSharp references in `Core`.
2. **No cross-block UI coupling**: UI blocks never hold references to each other. Shared tab state flows through `ISessionWorkspace`; intra-tab UI intents use a **per-tab scoped `IMessenger`** (`ADR-0008`) so keyboard shortcuts and banners never leak across tabs.
3. **Extend by slot, not by surgery**: New checksums implement `IChecksumProvider`; new RX consumers implement `ISessionTap`; new telemetry formats implement `IWaveformParser`; new tool drawers implement `IToolPanel`. All register via DI.
4. **No global singleton session**: `PortSession` is a normal instantiable object. v1.x hosted one `ActiveSession`; v2.0 hosts N isolated `AsyncServiceScope` tabs (both standard Serial tabs and strictly-passive Dual-Port Bus Monitor tabs) with `PortSession`'s RX/TX pipeline untouched (adding only the optional `ReconnectPortClaimer` property and an `internal IRawFrameStore` constructor seam so `BusMonitorSession` injects a zero-retention `NullFrameStore`).

---

## 2. Core Layer: High-Cohesion Building Blocks

| Block | Responsibility | Public Contracts | Encapsulated Internals |
|---|---|---|---|
| **1. `Discovery`** | Fast port enumeration, hot-plug notifications, stable device fingerprinting | `IPortDiscoveryService`, `PortDescriptor`, `DeviceIdentity` | Win32 `CfgMgr32` / `SetupAPI` P/Invoke (`CM_Get_Device_Interface_List`, `DEVPKEY_Device_*`, `CM_Register_Notification`) — no WMI dependency |
| **2. `Transport`** | Serial open/close/read/write, explicit DTR/RTS, line status, error classification | `ISerialTransport`, `SerialConfig`, `PinSignals`, `SerialErrorKind` | `SerialPortStream` adapter, `\\.\COMn` handling, exception-to-domain error mapping (`PortBusy`, `DeviceRemoved`, `AccessDenied`, `InvalidConfig`) |
| **3. `Processing`** | Framing, codecs, checksums, ANSI SGR parsing (pure logic, 100% unit-testable) | `IPacketFramer`, `IByteCodec`, `IChecksumProvider`, `AnsiSgrParser` | Smart framing (`Timeout`, `Delimiter`, `Immediate`), forgiving Hex parser, UTF-8/GBK/ASCII codecs, CRC16-Modbus/CCITT |
| **4. `Session`** | Lifecycle state machine, TX/RX pipeline, raw frame ring buffer, auto-reconnect, (v2.0) passive dual-port bus merger | `IPortSession`, `IBusMonitorSession`, `ISessionTap`, `IRawFrameStore`, `DataFrame` | Bounded `Channel<T>` (drop-oldest + visible data-loss `Marker` frames), atomic sequence IDs, bounded ring buffer, `ReconnectCoordinator`, `ReadOnlySerialTransportDecorator` |
| **5. `Automation`** | Periodic sending, quick command snippets, (v1.1) auto-reply, (v2.0) interactive `Send + Expect` sequences | `IPeriodicSender`, `IQuickCommandStore`, `IQuickCommandSequenceRunner`, `IAutoReplyEngine`, (v2.0) `IInteractiveSequenceRunner`, `ISequenceDefinitionStore` | High-precision timer, snippet groups, loop-safe auto-reply tap, Arm-Before-Send interactive sequence runner |
| **6. `Storage`** | Per-device settings memory, Portable mode, log export, direct-to-file recording | `IAppSettingsStore`, `IDeviceProfileStore`, `IFrameExporter`, `IFileRecorder` | Atomic JSON file writes (multi-instance safe), Portable folder detection (`portable.txt`), `.txt`/`.csv`/`.bin` export, async streaming `FileRecorderTap` |
| **7. `Waveform` (v2.0)** | Streaming telemetry protocol parsing & bounded multi-channel sample buffering | `IWaveformEngine`, `IWaveformParser`, `WaveformParserOptions`, `WaveformSamplePoint` | `CsvFireWater`, `KeyValueRegex`, and stateful `JustFloat` binary sync + `NaN`/`Infinity` guard (`MaxChannels = 16`) |
| **8. `Forwarding` (v2.1, `M12`)** | Serial-to-network bridge for Linux/WSL2/CI observers (TCP server/client + UDP) without touching the RX/TX pipeline | `IPortForwarderEngine`, `IForwardRuleStore`, `ForwardRule`, `ForwardRuleSnapshot`, `LinuxInteropCommandBuilder` | Bounded ingress/egress channels, isolated per-client actors, bounded UDP peer registry, socket keep-alive, deterministic socket/task/event teardown DAG |
| **9. `Mcp` (v2.1, `M11`)** | MCP-SDK-free domain seam: isolated settings store, authorization/arbitration contracts, audit ring, and bounded frame query engine | `IMcpSettingsStore`, `McpSettings`, `McpOperationCoordinator`, `FrameReadQueryEngine`, `McpTabArbiter` | DPAPI + current-user ACL persistence (`mcp.json` / `mcp.json.lock`), rate/wait budgets, scan-budget frame reader, zero-allocation state evaluation |

---

## 3. Composable TX / RX Data Pipeline

```mermaid
flowchart LR
    subgraph TX["TX Pipeline (Sequential Composition)"]
        T1["User Input (Text / Hex)"] --> T2["IByteCodec"]
        T2 --> T3["LineEnding Appender"]
        T3 --> T4["IChecksumProvider (Optional)"]
        T4 --> T5["ISerialTransport.WriteAsync"]
    end

    T5 -.->|"Emit TX DataFrame"| Store

    subgraph RX["RX Pipeline (Framing + Tap Fan-Out)"]
        R1["ISerialTransport Read Loop"] --> R2["Bounded Channel"]
        R2 --> R3["IPacketFramer"]
        R3 --> R4["DataFrame (Seq, Time, Dir, RawBytes, ChannelId)"]
    end

    R4 --> Store["Tap 1: RawFrameStore (Bounded Ring Buffer)"]
    R4 --> Counter["Tap 2: TrafficCounter (Bytes & Rate)"]
    R4 --> Recorder["Tap 3: FileRecorderTap (Optional Disk Stream)"]
    R4 --> AutoReply["Tap 4: AutoReplyTap (v1.1 Loop-Safe)"]
    R4 -.-> FutureV2["v2.0 Taps: WaveformTap / InteractiveSequenceRunner"]
    R4 -.-> ForwardV21["v2.1 Tap: PortForwarderEngine (Serial -> TCP/UDP observers)"]
```

### Key Pipeline Decisions

1. **Raw-First Frame Store**: `RawFrameStore` stores immutable raw frames `DataFrame(SequenceId, Timestamp, Direction, ReadOnlyMemory<byte> Payload, byte ChannelId)` rather than pre-formatted text.
   - Switching `Text / Hex / Hex+ASCII`, changing encoding (`UTF-8` <-> `GBK`), toggling timestamps or ANSI stripping **instantly and losslessly re-renders existing history**.
2. **Smart Default Framing (Settled)**:
   - **Auto mode (default)**: adapts to the active view mode — in **Text** mode, splits on `\n` with an idle timeout fallback (so partial prompts without `\n` still appear promptly); in **HEX / HEX+ASCII** mode, splits on a **20 ms idle timeout** so binary packets (Modbus, custom frames) stay intact instead of shattering across `Read()` calls.
   - **Manual override**: users can explicitly pin `Idle Timeout (configurable ms)`, `Delimiter (\n / \r\n / custom)`, or `Immediate (raw)` at any time.
3. **Decoupled Bounded UI vs. Unbounded Disk Recording**:
   - UI memory stays strictly bounded by `RawFrameStore` capacity.
   - Enabling `FileRecorderTap` streams every byte/frame asynchronously to disk (`.log` or raw `.bin`) so multi-hour soak tests never lose history.

---

## 4. Core C# Interface Contracts

```csharp
public enum FrameDirection : byte { Rx, Tx, Marker }

public readonly record struct DataFrame(
    long SequenceId,
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    ReadOnlyMemory<byte> Payload,
    byte ChannelId = 0); // v2.0 (M9): 0 = Default, 1 = Bus Channel A, 2 = Bus Channel B

public interface ISerialTransport : IAsyncDisposable
{
    bool IsOpen { get; }
    PinSignals CurrentPins { get; }
    event EventHandler<PinSignals>? PinChanged;

    Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default);
    Task CloseAsync(CancellationToken ct = default);
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);
    void SetDtr(bool enabled);
    void SetRts(bool enabled);
}

public interface IPacketFramer
{
    void Feed(ReadOnlySpan<byte> chunk, DateTimeOffset timestamp, Action<ReadOnlyMemory<byte>, DateTimeOffset> emit);
    void Flush(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit);
}

public interface IChecksumProvider
{
    string Id { get; }
    string DisplayNameKey { get; }
    ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload);
}

public interface ISessionTap
{
    string Id { get; }
    bool IsEnabled { get; set; }
    void OnFrame(in DataFrame frame);
}

public interface IPortSession : IAsyncDisposable
{
    SessionState State { get; }
    PortDescriptor? CurrentPort { get; }
    SerialConfig CurrentConfig { get; }
    IRawFrameStore Frames { get; }
    TrafficSnapshot Traffic { get; }

    event EventHandler<SessionStateChangedEventArgs>? StateChanged;
    event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    Task SendAsync(SendRequest request, CancellationToken ct = default);

    void AttachTap(ISessionTap tap);
    void DetachTap(string tapId);
}
```

---

## 5. WinUI 3 Workbench & Progressive Disclosure UI

### Layout Blueprint

- **Window Title Bar (`v2.0 M7`)**: Integrated `TabView` (`Ctrl+T` Serial Tab, `Ctrl+Shift+T` Passive Bus Monitor Tab, `Ctrl+W` close with conditional active-recording/automation confirmation) backed by per-tab `AsyncServiceScope` isolation ([ADR-0008](adr/0008-multi-tab-per-session-di-scope.md)).
- **Top — `ConnectionBarBlock` (or `BusMonitorBarBlock` in Bus Monitor Tabs)**: Port picker (friendly name + VID/PID + cross-tab in-use badge), compact config pill (`115200 · 8N1`) that expands into a Flyout for full settings (custom baud, data/parity/stop bits, flow control, explicit DTR/RTS), and a prominent Open/Release button (`F5`, firmware-flashing friendly).
- **Center — `ReceiveViewportBlock` + Resizable Split `WaveformViewportBlock` (`v2.0 M8`)**:
  - `ReceiveViewportBlock`: View mode switcher (`Text | HEX | HEX+ASCII`), encoding picker (`UTF-8 / GBK / GB18030 / ASCII`), timestamp & ANSI toggle, `Ctrl+F` search/filter strip, GPU-accelerated Direct2D/DirectWrite virtual log viewport (`LogCanvasControl`, [ADR-0016](adr/0016-win2d-directwrite-virtual-log-viewport.md)) driven by a **33 ms UI batch pump**, pause-scroll indicator, cross-row character & `Alt+Drag` column selection, and ergonomic copy actions.
  - `WaveformViewportBlock` ([ADR-0007](adr/0007-waveform-split-viewport-and-scottplot5.md), amended by [ADR-0012](adr/0012-off-thread-scottplot5-waveform-host.md)): Switchable `LogOnly` (default) / `Split` / `PlotOnly` modes (`Alt+W`), off-thread `ScottPlot 5` + `SkiaSharp` 33 ms streaming canvas (`AsyncWaveformPlotControl`), `CsvFireWater` / `KeyValueRegex` / `VOFA+ JustFloat` parsers, channel legend, crosshair readout, and CSV/PNG export.
- **Bottom — `SendComposerBlock`** *(omitted in strictly-passive Bus Monitor Tabs)*: `Text | HEX | MIX` input with Enter-to-send / Shift+Enter newline, inline byte preview, compact pills for Line Ending / Checksum / Persisted Searchable History / Periodic toggle.
- **Side Drawer (Collapsible) — `ToolShelfBlock`**: Hosts lazy-loaded `IToolPanel` plugins:
  - v1.0: `QuickCommandsPanel`, `PeriodicSendPanel`, `LineSignalsPanel`
  - v1.1: `AutoReplyPanel`
  - v2.0: `SequenceRunnerPanel` (interactive `Send + Expect` sequences; waveform lives in the wide center split pane per `ADR-0007`)
  - v2.1: `NetworkForwardPanel` (`M12`: TCP server/client + UDP observer forwarding & Linux interop commands)
- **Footer — `StatusStripBlock`**: Connection state, RX/TX byte counts & live throughput, buffer usage, active file-recording indicator, portable-mode badge.

### UI Tool Panel Contract

```csharp
public interface IToolPanel
{
    string Id { get; }
    string TitleResourceKey { get; }
    string Glyph { get; }
    int Order { get; }
    UIElement CreateView(); // Lazy-created on first open to keep cold startup fast
}
```

---

## 6. Threading, Backpressure & Lifecycle

| Execution Context | Responsibility | Forbidden |
|---|---|---|
| **Serial Read Loop** | Calls `ISerialTransport.ReadAsync`, pushes raw chunks into bounded `Channel` | No text decoding, regex, disk I/O, or UI dispatch |
| **Session Pipeline Task** | Drains `Channel`, runs `IPacketFramer` (with idle timeout), emits `DataFrame` to `ISessionTap`s | No blocking synchronous I/O or regex (`FileRecorderTap`, `AutoReplyTap`, `WaveformTap`, and `InteractiveSequenceRunner` hand off via `O(1)` channels to async workers) |
| **Discovery Watcher** | Handles Win32 `CM_Register_Notification`, debounces (~150 ms), updates port list | Never opens/closes ports directly inside notification callback |
| **UI Thread** | 33 ms `DispatcherQueueTimer` pulls delta frames/samples `(LastSeq..CurrentSeq]`, projects & updates virtualized list / plot | Never touches `SerialPortStream`, never performs sync file or WMI queries |

```mermaid
stateDiagram-v2
    [*] --> Disconnected
    Disconnected --> Connecting: Open / F5
    Connecting --> Connected: Port opened
    Connecting --> Disconnected: Busy / Error (clear user message)
    Connected --> Disconnected: User close / release
    Connected --> Reconnecting: Device unplugged mid-read
    Reconnecting --> Connecting: Same DeviceIdentity returned (even new COM#)
    Reconnecting --> Disconnected: User cancels reconnect
```

---

## 7. AI Agent Integration (MCP, v2.1)

Ching Serials ships a **zero-side-effect dual-transport MCP server** ([ADR-0009](adr/0009-mcp-dual-transport-and-safety-model.md), [ADR-0010](adr/0010-mcp-isolation-and-zero-side-effect-amendments.md), [ADR-0011](adr/0011-mcp-protocol-sdk-authorization-and-testability-corrections.md), [Spec 12](specs/12-mcp.md)). A user who never enables MCP pays no runtime cost: no MCP taps attach, no `mcp.json` is created, no ASP.NET Core assembly loads, and the companion executable is only ever started by an MCP client.

### 7.1 Assembly & process topology

| Layer | Responsibility | Forbidden references |
|---|---|---|
| `ChingSerials.Core/Mcp` | SDK-free contracts, `mcp.json` store (DPAPI + ACL + locked read-modify-write), policy gate, operation coordinator, audit ring, `FrameReadQueryEngine`, `McpTabArbiter` | `ModelContextProtocol*`, `Microsoft.AspNetCore*` |
| `ChingSerials.Mcp.Protocol` | Static `McpCatalog` + `McpCatalogSnapshot`, `[McpServerTool]` wrappers, result projection, `McpPipeHost` (per-connection `McpServer.Create`), relay router, settings watcher | `Microsoft.AspNetCore*`, WinUI / Windows App SDK |
| `ChingSerials.Mcp` (`Exe`) | Persistent lazy `stdio` relay, Job-Object-detached GUI launch workflow, `--headless` stdio host | `Microsoft.AspNetCore*`, WinUI |
| `ChingSerials.App/Mcp` | `GuiSerialAgentService`, workspace bridge, `McpHostManager`; `Mcp/Http/**` is the only place allowed to touch ASP.NET Core | — |

- **stdio relay** — `ChingSerials.Mcp.exe` answers `initialize`, `server/discover`, `ping`, `tools/list`, `resources/list`, `resources/templates/list`, and `prompts/list` locally from the shared catalog, so IDE discovery never launches the GUI. GUI-requiring calls connect lazily to a session-scoped Named Pipe (`CurrentUserOnly` on both ends), replay the cached legacy `initialize`, and continue after GUI restarts/failover.
- **Named Pipe election** — the first pipe instance wins (`FirstPipeInstance`); other windows retry as secondaries and promote when the primary exits. A foreign-owner pipe is detected with a client `UnauthorizedAccessException` probe and never hosted.
- **Streamable HTTP (opt-in)** — constructed lazily only when `IsEnabled && EnableHttpTransport && primary`, bound to `127.0.0.1:11228/mcp` (+ best-effort `[::1]`) by default or confirmed opt-in LAN `0.0.0.0:{port}` per [ADR-0018](adr/0018-mcp-http-optional-lan-bind.md), with a DPAPI-protected Bearer token, strict `Origin`/`Host` checks, per-IP `401` rate-limiting, Kestrel connection/header limits, and a `256 KB` body cap. Port/bind-mode/token/toggle changes stop-before-start; a bind failure never takes the pipe down.
- **`--headless`** — the same 8 tools over stdio with no GUI, an optional pinned port, no settings-file reads, and no `mcp.json` writes.

### 7.2 Safety & arbitration

- **User always wins.** `McpTabArbiter` is a pure state machine (no UI, locks, or I/O) evaluated by the workspace for every MCP mutation. Manual input preempts an MCP sequence with `user_*` conflict sources; a user interactive run is never force-stopped, including by `release_for_flash`.
- **TX atomicity.** `PortSession` serializes `WriteAsync` + `CommitFrame` under a per-session write lock and drains taps outside all locks, so concurrent MCP/user writes produce frame-atomic wire order with no interleaved bytes.
- **Provenance.** `FrameOrigin { Unknown, User, Automation, Mcp }` travels with TX and Marker frames; the UI renders `[MCP]`, and `serial_log(note)` writes an MCP-origin marker.
- **`ReleasedForFlash`** closes the port for an external flasher, suppresses auto-reconnect, keeps the port lease, and later resolves the returning device by fingerprint within `wait_for_port_ms` (new COM numbers included).
- **Emergency Pause** cancels the server-scoped CTS synchronously (stopping in-flight waits and sequences), persists `IsEmergencyPaused` in `mcp.json`, and every later call is denied with `PAUSED` until the user resumes.

### 7.3 Read semantics & bounds

`FrameReadQueryEngine` implements the normative `serial_read` contract: forward scans with `since_seq`/`next_seq`, tail high-water snapshots, attach-before-snapshot wait taps, `settle_idle_ms`, `marker:data_loss` -> `WAIT_OVERFLOW`, a 2,500-frame / 2,000 ms scan budget -> `SCAN_BUDGET_EXCEEDED`, bounded `max_frames`/`max_bytes` output, and a `device_untrusted` source tag so agents treat serial bytes as data.

---

## 8. Multi-Instance, Portability & Distribution

- **Multi-instance & Multi-tab**: Users can open multiple tabs in one window (v2.0 `M7`) AND launch multiple windows concurrently; `AtomicJsonStore` (write temp + replace + short retry) keeps settings/snippets corruption-free.
- **Portable Mode**: If `portable.txt` (or `portable`) exists beside the executable, all profiles and snippets are stored locally under `./data/`; otherwise under `%LocalAppData%\ChingSerials\`.
- **Distribution**: Unpackaged self-contained WinUI 3 **portable ZIP** (honest packaging — WinUI 3 does not support true single-file exe), paired with an installer and `winget` manifest via GitHub Actions CI.

---

## 8a. Command-Line Companion (v2.2, `M13`)

`cserial.exe` ([ADR-0013](adr/0013-cli-companion-exe-and-terminal-passthrough.md), [Spec 13](specs/13-cli.md)) is a **standalone console-subsystem exe** that composes the existing public Core (`Win32PortDiscoveryService`, `PortSession` with `Immediate` framing and `AutoReconnectEnabled = false`, `ISessionTap`, `IFileRecorder` / `FileRecorderTap`, `EncodingRegistry`, standalone read-only `DeviceProfileStore`) behind a raw-VT console driver. It targets the embedded interactive-shell workflow: every key (`Ctrl+C`, `Tab`, arrows) is forwarded to the device, RX is unframed with post-decode `--vt safe` sanitizing, `Ctrl+]` exits, and a single-flight CLI reconnect controller over `PortSession` keeps the session alive across rapid USB re-enumeration.

| Aspect | Decision |
|---|---|
| Assembly | `ChingSerials.Cli` (`cserial`) references `ChingSerials.Core` only; never App, Mcp*, WinUI, ASP.NET Core |
| Core impact | None: no contract change, no `InternalsVisibleTo`, `ReconnectCoordinator` stays internal |
| Packaging | Staged beside `ChingSerials.App.exe` / `ChingSerials.Mcp.exe` sharing one self-contained runtime (with Core version/hash check); PATH only via an unchecked read-modify-write installer task |
| Safety | Post-decode `--vt safe` allow-list (default on console and pipe; drops OSC/DCS/APC/PM/SOS/XTWINOPS/`ESC c`/`CSI 3 J`/alternate-screen/mouse/focus/bracketed-paste/C1, rate-limits `5n`/`6n`); DTR/RTS never implicit or inherited; standalone read-only store (`FileShare.ReadWrite \| Delete`, never calls `AtomicJsonStore`); no IPC/network; stdout carries primary output only |

---

## 9. Solution Layout

```text
ching-serials/
  ChingSerials.sln
  THIRD-PARTY-NOTICES.md
  docs/
    architecture.md
  src/
    ChingSerials.Core/
      Discovery/       # CfgMgr32/SetupAPI enumerator, hot-plug watcher, DeviceIdentity
      Transport/       # ISerialTransport, SerialPortStream adapter, ReadOnlySerialTransportDecorator (v2.0)
      Processing/      # IPacketFramer, IByteCodec (Text/Hex/GBK/UTF-8), IChecksumProvider, AnsiSgrParser
      Session/         # PortSession, RawFrameStore, ISessionTap, ReconnectCoordinator, BusMonitorSession (v2.0)
      Automation/      # PeriodicSender, QuickCommandStore, AutoReplyTap (v1.1), InteractiveSequenceRunner (v2.0)
      Mcp/             # (v2.1) MCP-SDK-free domain: mcp.json store, policy gate, operation coordinator, audit ring, frame query engine
      Waveform/        # (v2.0) IWaveformParser (CsvFireWater/KeyValueRegex/JustFloat), WaveformTap, RingBuffer
      Forwarding/      # (v2.1) IPortForwarderEngine, TCP/UDP endpoint actors, ForwardRuleStore, LinuxInteropCommandBuilder
      Storage/         # AtomicJsonStore, DeviceProfileStore, PortableResolver, Exporters, FileRecorderTap
      Updates/         # (v2.3, M14) UI-free SemVer 2.0, static manifest parser, host allow-list, streaming SHA-256 download, flavor/sibling detection
    ChingSerials.Mcp.Protocol/ # (v2.1) [McpServerTool] wrappers, static McpCatalog, result projection, Named Pipe host + election, relay router
    ChingSerials.Mcp/  # (v2.1) persistent lazy stdio relay + Job-Object-detached GUI launcher + --headless host
    ChingSerials.Cli/  # (v2.2, M13) cserial.exe terminal-passthrough CLI: connect/ls, console raw mode, VT filter; references Core only
    ChingSerials.App/
      Mcp/             # (v2.1) GUI agent service, workspace bridge, McpHostManager; Mcp/Http/ = lazy Kestrel (only ASP.NET Core consumer)
      Shell/           # MainWindow (Title-bar TabView), WorkbenchHost, BusMonitorHost, Per-Tab DI Scope
      Blocks/
        ConnectionBar/
        BusMonitorBar/ # (v2.0) Dual-port passive monitor top bar
        ReceiveViewport/
        Waveform/      # (v2.0) Center split ScottPlot 5 streaming viewport
        SendComposer/
        StatusStrip/
      Panels/
        QuickCommands/
        PeriodicSend/
        LineSignals/
        AutoReply/
        SequenceRunner/# (v2.0) Interactive Send + Expect sequence runner
        NetworkForward/ # (v2.1) Serial-to-network forwarding panel (TCP/UDP observers)
      Services/        # Dispatcher, Theme, Localization, Dialogs
      Strings/
        zh-CN/Resources.resw
        en-US/Resources.resw
  tests/
    ChingSerials.Core.Tests/          # unit + MCP-SDK-free domain + architecture guards
    ChingSerials.IntegrationTests/    # com0com virtual pairs, soak tests, MCP E2E acceptance (Mcp/)
    ChingSerials.Mcp.Tests/           # MCP protocol, relay, pipe election, headless
    ChingSerials.App.Tests/           # WinUI-layer MCP dispatch/arbitration wiring
    ChingSerials.Cli.Tests/           # (v2.2, M13) CLI args, key routing, VT filter, fake-console session host
```

---

## 10. Planned Evolution Path

| Version | Focus | Core Impact |
|---|---|---|
| **v1.0 (Done)** | Rock-solid single-port debugging: Port Discovery (`CfgMgr32`), Smart Framing, Text/HEX/HEX+ASCII, UTF-8/GBK, basic ANSI SGR, Search/Filter, Quick Commands, Periodic Send, CRC16, Streaming Recording & Export, Per-Device Profiles, Multi-instance & Portable mode, zh-CN/en-US | Establishes 6 Core blocks & Workbench Shell |
| **v1.1 (Done)** | Auto-Reply (`AutoReplyTap` + `AutoReplyPanel`), 10 checksums, persisted Send History, Inno installer + `winget` release automation | Plug-in only — zero changes to `PortSession` |
| **v2.0 (Done: `M7`–`M10`)** | Title-bar Multi-Port Tabs (`ADR-0008`), Center Split Live Waveform (`WaveformTap` + `ScottPlot 5` / `AsyncWaveformPlotControl`, `ADR-0007` amended by `ADR-0012`), Strictly-Passive Dual-Port Bus Monitor (`BusMonitorSession`), Interactive `Send + Expect` Sequence Runner (`SequenceRunnerPanel`) | Keeps `PortSession`'s RX/TX pipeline untouched (adds only optional `ReconnectPortClaimer` + `internal IRawFrameStore` seam / `NullFrameStore`); adds `Waveform` block, `BusMonitorSession` arrival-order merger, `InteractiveSequenceRunner`, and `DataFrame.ChannelId` |
| **v2.1 (Done: `M11`)** | Dual-transport MCP Server (`M11`): persistent lazy `stdio` relay over a session-scoped Named Pipe + opt-in Streamable HTTP `:11228` (`127.0.0.1` default, or confirmed opt-in LAN `0.0.0.0`), 8 agent tools, isolated `mcp.json`, per-tab MCP-owned runner, workspace TX/hardware arbitration (user always wins), `FrameOrigin` provenance, `ReleasedForFlash`, Emergency Pause, zero side effects when disabled | Adds `ChingSerials.Core/Mcp` (SDK-free), `ChingSerials.Mcp.Protocol` library, `ChingSerials.Mcp` companion EXE, `ChingSerials.App/Mcp` host; extends `DataFrame`/`SendRequest`/`IPortSession`/`IRawFrameStore`/`IBusMonitorSession`/`IInteractiveSequenceRunner`/`IStoragePaths`/`FileRecorderTap` additively (see [Spec 12 (MCP)](specs/12-mcp.md), [ADR-0009](adr/0009-mcp-dual-transport-and-safety-model.md), [ADR-0010](adr/0010-mcp-isolation-and-zero-side-effect-amendments.md), [ADR-0011](adr/0011-mcp-protocol-sdk-authorization-and-testability-corrections.md), [ADR-0018](adr/0018-mcp-http-optional-lan-bind.md)) |
| **v2.1 (Done: `M12`)** | Serial-to-Network Forwarding for Linux/WSL2/CI observers (`PortForwarderEngine` + `NetworkForwardPanel`): TCP server/client and UDP, copyable `socat` / `ssh -R` / `pyserial` commands, hot-plug & firmware-flash survival | Adds the standalone `Forwarding` block + `IStoragePaths.ForwardRulesFilePath`; `PortSession` RX/TX pipeline untouched (serial -> network via `ISessionTap`, network -> serial via `SendRawAsync`) (see [Spec 12 (Network Forwarding)](specs/12-network-forwarding.md)) |
| **v2.2 (Done: `M13`)** | Standalone `cserial.exe` terminal-passthrough CLI (GitHub issue #2): `connect`/`ls`, `Ctrl+]` exit, `Ctrl+^` chords, auto-reconnect, `--vt safe`, stream mode | Adds `ChingSerials.Cli` + `ChingSerials.Cli.Tests` only; zero Core changes (see [ADR-0013](adr/0013-cli-companion-exe-and-terminal-passthrough.md), [Spec 13](specs/13-cli.md)) |
| **v2.3 (Planned: `M14`)** | Static-manifest Auto-Update Check (`gh-pages` `updates/latest.json`, streaming SHA-256 verification, non-blocking progress bar, Inno Setup `/SILENT /LAUNCHAFTERUPDATE` & Portable ZIP flows) + Windows Terminal-style title-bar global menu + non-modal `Settings -> About & Updates` | Adds UI-free `ChingSerials.Core/Updates` + additive `AppSettings` update fields; zero new NuGet packages; `cserial.exe` stays offline (see [ADR-0014](adr/0014-auto-update-and-global-menu.md), [Spec 14](specs/14-updates.md)) |
| **v2.3+ (Deferred)** | Sandboxed scripting engine, intra-tab split panes, transparent bus bridge | Future opt-in extension slots |
