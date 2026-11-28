# Ching Serials Architecture & Component Design

> **North Star**: A world-class, effortless Windows serial debugging tool built on **high-cohesion, low-coupling, composable building blocks** — clean and simple on the surface, rock-solid at 921600 baud underneath, and extensible from v1.0 to v2 without modifying core plumbing.

### Related Documentation
- **Specs (per block)**: [00-shared-contracts](specs/00-shared-contracts.md) · [01-discovery](specs/01-discovery.md) · [02-transport](specs/02-transport.md) · [03-processing](specs/03-processing.md) · [04-session](specs/04-session.md) · [05-automation](specs/05-automation.md) · [06-storage](specs/06-storage.md) · [07-ui-workbench](specs/07-ui-workbench.md) · [08-ui-receive-viewport](specs/08-ui-receive-viewport.md)
- **Standards**: [Coding & MVVM](standards/coding-and-mvvm.md) · [Acceptance Gates](standards/acceptance-gates.md) · [WinUI 3 & UX](standards/winui3-and-ux.md) · [Localization](standards/localization.md) · [Serial Quirks](standards/serial-quirks.md)
- **Decisions & Tasks**: [ADRs](adr/README.md) · [Milestone Task Board](tasks/README.md) · [Test Strategy](testing/test-strategy.md)

---

## 1. Three Composable Axes

Rather than fracturing the codebase into dozens of `.csproj` assemblies, Ching Serials keeps **2 production assemblies** (`ChingSerials.Core` + `ChingSerials.App`) and **2 test assemblies** (`ChingSerials.Core.Tests` + `ChingSerials.IntegrationTests`), organizing internals along three orthogonal composable axes:

1. **Core Domain Blocks (`ChingSerials.Core`)**: UI-free, high-cohesion modules with narrow interfaces (`Discovery`, `Transport`, `Processing`, `Session`, `Automation`, `Storage`).
2. **Data Pipeline & Tap Blocks**: Pluggable TX/RX processors and side-channel consumers (`IPacketFramer`, `IByteCodec`, `IChecksumProvider`, `ISessionTap`) attached to `PortSession`.
3. **Workbench UI Blocks (`ChingSerials.App`)**: A thin WinUI 3 `Shell` hosting independent, non-coupled UI blocks (`ConnectionBar`, `ReceiveViewport`, `SendComposer`, `StatusStrip`) plus a lazy-loaded `ToolShelf` (`IToolPanel`).

```mermaid
flowchart TB
    subgraph App["ChingSerials.App (WinUI 3)"]
        Shell["Workbench Shell (Layout & Lifecycle)"]
        UI_Conn["ConnectionBar Block"]
        UI_Recv["ReceiveViewport Block"]
        UI_Send["SendComposer Block"]
        UI_Shelf["ToolShelf Slot (IToolPanel)"]
        UI_Status["StatusStrip Block"]
        P_Quick["QuickCommands Panel (v1.0)"]
        P_Timer["PeriodicSend Panel (v1.0)"]
        P_Pins["LineSignals Panel (v1.0)"]
        P_Auto["AutoReply Panel (v1.1)"]

        Shell --> UI_Conn
        Shell --> UI_Recv
        Shell --> UI_Send
        Shell --> UI_Shelf
        Shell --> UI_Status
        UI_Shelf -.-> P_Quick
        UI_Shelf -.-> P_Timer
        UI_Shelf -.-> P_Pins
        UI_Shelf -.-> P_Auto
    end

    subgraph Core["ChingSerials.Core (Zero UI Dependencies)"]
        Session["Session Orchestrator (PortSession)"]
        Discovery["Discovery Block (CfgMgr32/SetupAPI)"]
        Transport["Transport Block (SerialPortStream)"]
        Processing["Processing Block (Framer/Codec/CRC/ANSI)"]
        Automation["Automation Block (QuickCmd/Periodic/AutoReply)"]
        Storage["Storage Block (Profiles/Export/Recorder)"]

        Session --> Transport
        Session --> Processing
        Session --> Discovery
        Automation -.->|"ISessionTap / IPortSession"| Session
        Storage -.->|"ISessionTap / IRawFrameStore"| Session
    end

    App -->|"DI + Interfaces & Events"| Core
```

### Non-Negotiable Boundary Rules

1. **One-way dependency**: `App -> Core`. Zero WinUI / WindowsAppSDK references in `Core`.
2. **No cross-block UI coupling**: UI blocks never hold references to each other. Shared state flows through `ISessionWorkspace`; rare cross-block UI actions (e.g., focus search bar, load snippet into composer) use `WeakReferenceMessenger`.
3. **Extend by slot, not by surgery**: New checksums implement `IChecksumProvider`; new RX consumers implement `ISessionTap`; new tool drawers implement `IToolPanel`. All register via DI.
4. **No global singleton session**: `PortSession` is a normal instantiable object. v1.0 hosts one `ActiveSession` (and allows launching multiple app instances concurrently); v2 upgrades to multi-port tabs by hosting a collection of `PortSession`s with zero Core changes.

---

## 2. Core Layer: Six High-Cohesion Building Blocks

| Block | Responsibility | Public Contracts | Encapsulated Internals |
|---|---|---|---|
| **1. `Discovery`** | Fast port enumeration, hot-plug notifications, stable device fingerprinting | `IPortDiscoveryService`, `PortDescriptor`, `DeviceIdentity` | Win32 `CfgMgr32` / `SetupAPI` P/Invoke (`CM_Get_Device_Interface_List`, `DEVPKEY_Device_*`, `CM_Register_Notification`) — no WMI dependency |
| **2. `Transport`** | Serial open/close/read/write, explicit DTR/RTS, line status, error classification | `ISerialTransport`, `SerialConfig`, `PinSignals`, `SerialErrorKind` | `SerialPortStream` adapter, `\\.\COMn` handling, exception-to-domain error mapping (`PortBusy`, `DeviceRemoved`, `AccessDenied`, `InvalidConfig`) |
| **3. `Processing`** | Framing, codecs, checksums, ANSI SGR parsing (pure logic, 100% unit-testable) | `IPacketFramer`, `IByteCodec`, `IChecksumProvider`, `AnsiSgrParser` | Smart framing (`Timeout`, `Delimiter`, `Immediate`), forgiving Hex parser, UTF-8/GBK/ASCII codecs, CRC16-Modbus/CCITT |
| **4. `Session`** | Lifecycle state machine, TX/RX pipeline, raw frame ring buffer, auto-reconnect | `IPortSession`, `ISessionTap`, `IRawFrameStore`, `DataFrame` | Bounded `Channel<T>` (drop-oldest + visible data-loss `Marker` frames), atomic sequence IDs, bounded ring buffer, `ReconnectCoordinator` (matches returning `DeviceIdentity` even on new COM number) |
| **5. `Automation`** | Periodic sending, quick command snippets, (v1.1) auto-reply | `IPeriodicSender`, `IQuickCommandStore`, (v1.1) `IAutoReplyEngine` | High-precision timer, snippet groups per device/workspace, (v1.1) loop-safe auto-reply tap |
| **6. `Storage`** | Per-device settings memory, Portable mode, log export, direct-to-file recording | `IAppSettingsStore`, `IDeviceProfileStore`, `IFrameExporter`, `IFileRecorder` | Atomic JSON file writes (multi-instance safe), Portable folder detection (`portable.txt`), `.txt`/`.csv`/`.bin` export, async streaming `FileRecorderTap` |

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
        R3 --> R4["DataFrame (Seq, Time, Dir, RawBytes)"]
    end

    R4 --> Store["Tap 1: RawFrameStore (Bounded Ring Buffer)"]
    R4 --> Counter["Tap 2: TrafficCounter (Bytes & Rate)"]
    R4 --> Recorder["Tap 3: FileRecorderTap (Optional Disk Stream)"]
    R4 -.-> FutureAuto["v1.1 Tap: AutoReplyTap"]
    R4 -.-> FutureV2["v2 Taps: Waveform / Script"]
```

### Key Pipeline Decisions

1. **Raw-First Frame Store**: `RawFrameStore` stores immutable raw frames `DataFrame(SequenceId, Timestamp, Direction, ReadOnlyMemory<byte> Payload)` rather than pre-formatted text.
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
    ReadOnlyMemory<byte> Payload);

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

- **Top — `ConnectionBarBlock`**: Port picker (friendly name + VID/PID badge), compact config pill (`115200 · 8N1`) that expands into a Flyout for full settings (custom baud, data/parity/stop bits, flow control, initial DTR/RTS), and a prominent Open/Release button (`F5`, firmware-flashing friendly).
- **Center — `ReceiveViewportBlock`**: View mode switcher (`Text | HEX | HEX+ASCII`), encoding picker (`UTF-8 / GBK / ASCII`), timestamp & ANSI toggle, `Ctrl+F` floating search/filter bar, virtualized `ItemsRepeater` driven by a **33 ms UI batch pump**, pause-scroll indicator, and ergonomic copy actions (single-frame, multi-select `Ctrl+C`, copy visible view).
- **Bottom — `SendComposerBlock`**: `Text | HEX` input with Enter-to-send / Shift+Enter newline, inline byte preview, compact pills for Line Ending / Checksum / History / Periodic toggle.
- **Side Drawer (Collapsible) — `ToolShelfBlock`**: Hosts lazy-loaded `IToolPanel` plugins:
  - v1.0: `QuickCommandsPanel`, `PeriodicSendPanel`, `LineSignalsPanel`
  - v1.1: `AutoReplyPanel`
  - v2: `WaveformPanel`, `ScriptPanel`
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
| **Session Pipeline Task** | Drains `Channel`, runs `IPacketFramer` (with idle timeout), emits `DataFrame` to `ISessionTap`s | No blocking synchronous I/O (`FileRecorderTap` owns its own async writer queue) |
| **Discovery Watcher** | Handles Win32 `CM_Register_Notification`, debounces (~150 ms), updates port list | Never opens/closes ports directly inside notification callback |
| **UI Thread** | 33 ms `DispatcherQueueTimer` pulls delta frames `(LastSeq..CurrentSeq]`, projects & updates virtualized list | Never touches `SerialPortStream`, never performs sync file or WMI queries |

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

## 7. Multi-Instance, Portability & Distribution

- **Multi-instance allowed**: No single-instance mutex. Users debugging two devices simultaneously in v1.0 simply open two windows; `AtomicJsonStore` (write temp + replace + short retry) keeps settings/snippets corruption-free.
- **Portable Mode**: If `portable.txt` (or `portable`) exists beside the executable, all profiles and snippets are stored locally under `./data/`; otherwise under `%LocalAppData%\ChingSerials\`.
- **Distribution**: Unpackaged self-contained WinUI 3 **portable ZIP** (honest packaging — WinUI 3 does not support true single-file exe), paired with an installer and `winget` manifest via GitHub Actions CI.

---

## 8. Solution Layout

```text
ching-serials/
  ChingSerials.sln
  THIRD-PARTY-NOTICES.md
  docs/
    architecture.md
  src/
    ChingSerials.Core/
      Discovery/       # CfgMgr32/SetupAPI enumerator, hot-plug watcher, DeviceIdentity
      Transport/       # ISerialTransport, SerialPortStream adapter, PinSignals, error classifier
      Processing/      # IPacketFramer, IByteCodec (Text/Hex/GBK/UTF-8), IChecksumProvider, AnsiSgrParser
      Session/         # PortSession, RawFrameStore, ISessionTap, ReconnectCoordinator
      Automation/      # PeriodicSender, QuickCommandStore, (v1.1) AutoReplyTap
      Storage/         # AtomicJsonStore, DeviceProfileStore, PortableResolver, Exporters, FileRecorderTap
    ChingSerials.App/
      Shell/           # MainWindow, WorkbenchHost, IToolPanel registry
      Blocks/
        ConnectionBar/
        ReceiveViewport/
        SendComposer/
        StatusStrip/
      Panels/
        QuickCommands/
        PeriodicSend/
        LineSignals/
      Services/        # Dispatcher, Theme, Localization, Dialogs
      Strings/
        zh-CN/Resources.resw
        en-US/Resources.resw
  tests/
    ChingSerials.Core.Tests/
    ChingSerials.IntegrationTests/
```

---

## 9. Planned Evolution Path

| Version | Focus | Core Impact |
|---|---|---|
| **v1.0** | Rock-solid single-port debugging: Port Discovery (`CfgMgr32`), Smart Framing, Text/HEX/HEX+ASCII, UTF-8/GBK, basic ANSI SGR, Search/Filter, Quick Commands, Periodic Send, CRC16, Streaming Recording & Export, Per-Device Profiles, Multi-instance & Portable mode, zh-CN/en-US | Establishes all 6 Core blocks & Workbench Shell |
| **v1.1** | Auto-Reply (`AutoReplyTap` + `AutoReplyPanel`), extra checksums, `winget` release automation | Plug-in only — zero changes to `PortSession` |
| **v2.0** | Multi-port tabs, live waveform plotting (`WaveformTap` + `WaveformPanel`), scripting, dual-port bus monitor, MCP/AI control | Reuses `PortSession` & all UI blocks untouched |
