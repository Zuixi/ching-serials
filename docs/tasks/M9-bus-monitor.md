# Milestone M9: Dual-Port Passive Bus Monitor (v2.0 P1)

- **Status**: `[x] Completed`
- **Dependencies**:
  - `M9.1` (Bus Monitor Core) requires `M7.0` and can run **in parallel** with `M7.1–M7.3`, `M8.2`, and `M10.1` (zero overlapping files).
  - `M9.2` (Bus Monitor Tab UI) requires **`M8.3` + `M9.1`** (runs sequentially after `M8.3` so `WaveformViewportView`, `ITabWorkspaceBase.Waveform`, `App.xaml.cs`, and `Strings/**` merge cleanly with zero conflicts).
- **Required Reading**:
  - [ADR-0008: Multi-Tab Shell & Strictly-Passive Bus Monitor](../adr/0008-multi-tab-per-session-di-scope.md)
  - [Spec 10: Dual-Port Passive Bus Monitor](../specs/10-bus-monitor.md)
  - [Spec 06: Storage (`.bin` Rejection & Channel Aliases)](../specs/06-storage.md)
  - [Spec 07: Workbench Shell (`IBusMonitorWorkspace`)](../specs/07-ui-workbench.md)
  - [Spec 08: Receive Viewport](../specs/08-ui-receive-viewport.md)

---

## Scope

Enable non-intrusive dual-UART sniffing (`Channel A` + `Channel B`) inside a dedicated **Bus Monitor Tab** (`Ctrl+Shift+T`), merging both hardware RX streams in arrival order into a single `RawFrameStore` (using `NullFrameStore` on internal sessions) while enforcing strict read-only hardware safety, `.bin` format rejection, and ambiguous-dongle reconnect protection.

---

## Tasks

### [x] M9.1 `ReadOnlySerialTransportDecorator`, `NullFrameStore`, `BusMonitorSession` & Exporters
- **Owned Paths**:
  - `src/ChingSerials.Core/Transport/ReadOnlySerialTransportDecorator.cs`
  - `src/ChingSerials.Core/Session/NullFrameStore.cs`
  - `src/ChingSerials.Core/Session/BusMonitor*.cs`
  - `src/ChingSerials.Core/Storage/StorageContracts.cs`
  - `src/ChingSerials.Core/Storage/FileRecorderTap.cs`
  - `src/ChingSerials.Core/Storage/FrameExporter.cs`
  - `tests/ChingSerials.Core.Tests/Transport/ReadOnlySerialTransportDecoratorTests.cs`
  - `tests/ChingSerials.Core.Tests/Session/NullFrameStoreTests.cs`
  - `tests/ChingSerials.Core.Tests/Session/BusMonitorSessionTests.cs`
  - `tests/ChingSerials.Core.Tests/Storage/{FileRecorderTapTests,FrameExporterTests}.cs`
- **Deliverables**:
  - `ReadOnlySerialTransportDecorator`: strips `InitialDtr`, `InitialRts`, and `FlowControl` on `OpenAsync`, and throws `InvalidOperationException` on `WriteAsync`, `SetDtr`, `SetRts`, and `SendBreakAsync`.
  - `NullFrameStore : IRawFrameStore`: stateless singleton discard store (`Count = 0`, `TotalBytes = 0`) passed into internal `SessionA` and `SessionB` via `PortSession`'s `internal` constructor seam — guaranteeing single-buffer memory footprint.
  - `BusMonitorSession : IBusMonitorSession`: normalizes port names via `DeviceIdentityParser.NormalizePortName`, validates `PortA != PortB`, performs atomic dual-open (disconnecting `PortA` immediately if `PortB` fails to open), merges **both `FrameDirection.Rx` and `FrameDirection.Marker`** (never `Tx`) in **arrival order** with monotonic `SequenceId` and unmodified `Timestamp`s, forwards **`UpdateFraming(FramingOptions, ReceiveViewMode)`** immediately to both internal `SessionA` and `SessionB` (and retains it for subsequent opens/reconnects). Sets **`SessionA.AutoReconnectEnabled = false` and `SessionB.AutoReconnectEnabled = false`** (the `PortSession` default is `true`) so only `BusMonitorSession` reconnects (intercepting inner `ErrorOccurred(DeviceRemoved)` to enter `DegradedReconnecting`, emit `marker:device_removed:{port}` with `ChannelId`, and report synthetic `StateA`/`StateB = Reconnecting`). Slot reconnect calls **`ReconnectPortClaimer(channelId, candidate)` before `ConnectAsync`** and **`ReconnectPortReleaser(channelId, candidate.PortName)`** if `ConnectAsync` throws: a `false` claim or a `ConnectAsync` exception releases **only that slot's pending lease**, stays in `DegradedReconnecting`, and does not `ReleaseAllForTab` or drop the surviving slot. `TopologyPath` and `SerialNumber` dongles on distinct ports may reconnect; both slots unplugging with `Confidence < DeviceIdentityConfidence.TopologyPath` abort instead of swapping channels.
  - Built-in `DemoBusSimulator` (`DEMO-BUS-A` / `DEMO-BUS-B`) generating realistic interleaved Host↔MCU frames.
  - Update `StorageContracts.cs` (adding CA1068-compliant `IFileRecorder.StartAsync(..., string? channelAAlias, string? channelBAlias, CancellationToken ct = default)` overload and `ExportOptions.ChannelAAlias` / `ChannelBAlias`), `FileRecorderTap`, and `FrameExporter` to serialize `[AliasA]` / `[AliasB]` labels and throw `ArgumentException` when `RawBinary` is requested with dual-channel aliases.
  - Unit tests covering all of the above invariants.

### [x] M9.2 Bus Monitor Tab UI (`BusMonitorBar`, `BusMonitorHost`) & Channel Filter
- **Owned Paths**:
  - `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`
  - `src/ChingSerials.App/Blocks/BusMonitorBar/**`
  - `src/ChingSerials.App/Blocks/ReceiveViewport/**`
  - `src/ChingSerials.App/Blocks/StatusStrip/**`
  - `src/ChingSerials.App/Shell/BusMonitor*`
  - `src/ChingSerials.App/Shell/MainWindow*`
  - `src/ChingSerials.App/Shell/TabShellCoordinator.cs`
  - `src/ChingSerials.App/App.xaml.cs`
  - `src/ChingSerials.App/Styles/ThemeTokens.xaml`
  - `src/ChingSerials.App/Strings/**`
- **Deliverables**:
  - Extend `MainWindow` `+` new-tab split button with **"New Serial Tab (`Ctrl+T`)"** and **"New Bus Monitor Tab (`Ctrl+Shift+T`)"**.
  - `BusMonitorWorkspace : IBusMonitorWorkspace` tracks **per-slot** leases (`_leasedPortA` / `_leasedPortB`, `_pendingPortA` / `_pendingPortB`) via `IPortLeaseRegistry`. Do not reuse the serial tab's single `_leasedPort` / `ReleaseAllForTab`-on-any-disconnect machine. Failed initial open still rolls both leases back. A one-slot reconnect claim failure, or a claim followed by `ConnectAsync` throwing, releases only that slot's pending name. `ReleaseAllForTab` runs only when the whole monitor stops or the tab is disposed.
  - `BusMonitorBarView` & `BusMonitorBarViewModel`: Channel A & B port pickers with lease badges, editable aliases (`CH-A` / `CH-B`, presets `Host/MCU`, `TX/RX`), `Swap A↔B`, shared/independent B config flyout, compact read-only live pin pills (`A: CTS/DSR/CD/RI`, `B: CTS/DSR/CD/RI` — no `ToolShelf` or `Panels/LineSignals` modifications needed), passive badge, and `F5` Start/Stop.
  - `BusMonitorHost` reusing `ReceiveViewportView` + `WaveformViewportView` (`M8.3` split mode) while omitting `SendComposer` and `ToolShelf` completely, and omitting `.bin` from Record/Export pickers in `StatusStrip`.
  - `ReceiveViewport` channel filter pill (`All | [A] | [B]`) preserving strict `SequenceId` arrival ordering (never sorting rows by `Timestamp`) and semantic Channel A / Channel B badge brushes in `ThemeTokens.xaml` (Light & Dark), with 100% `en-US` / `zh-CN` key parity.

---

## Verification Commands
```powershell
pwsh scripts/verify.ps1 -Milestone M9
pwsh scripts/verify.ps1 -Full
```

## Handoff Notes
- M9.1: Added `Transport/ReadOnlySerialTransportDecorator.cs` (plus internal factory),
  `Session/NullFrameStore.cs`, `Session/BusMonitorContracts.cs`, split
  `Session/BusMonitorSession{,.Merge,.Reconnect}.cs`, `Session/DemoBusSimulator.cs`, and
  `Session/BusMonitorServiceCollectionExtensions.cs` (`AddBusMonitorCore`). M9.2 must call
  `AddBusMonitorCore` from `CoreServiceCollectionExtensions.cs`.
- M9.1: `Storage/StorageContracts.cs`, `FileRecorderTap`, and `FrameExporter` now accept
  `ChannelAAlias`/`ChannelBAlias`; `RawBinary` with aliases throws `ArgumentException`.
  Existing `StartAsync(...)`/`ExportOptions` call sites remain source-compatible.
- M9.1 verification: `pwsh scripts/verify.ps1 -Fast` exit 0; 366 Core tests pass
  (`BusMonitorSessionTests`, `NullFrameStoreTests`, `ReadOnlySerialTransportDecoratorTests`,
  plus recorder/exporter alias coverage). M9.2 UI remains `[ ]`.
- M9.1 review fixes: `BusMonitorSession` now honors `AutoReconnectEnabled = false` on device
  removal (no degraded/connecting state; survivor is released; `DeviceRemoved` is surfaced),
  reports `Connecting` only during `StartAsync`, drains the latest `PortsChanged` snapshot while
  a slot open is in flight, awaits the reconnect runner and survivor teardown in `StopCore`,
  releases stale claims, and emits `marker:reconnected:{port}`. `FrameExporter` normalizes
  aliases like `FileRecorderTap`, which now falls back to `CH-A`/`CH-B` when only one alias is
  supplied. New coverage in `BusMonitorSessionTests.Reconnect.cs`.
- M9.2: Added the Bus Monitor tab (`BusMonitorBar`/`BusMonitorHost`/`BusMonitorWorkspace`),
  per-slot lease lifecycle, per-tab `ITabWorkspaceBase` DI, receive-viewport channel filter and
  A/B badges, status-strip bus recording/export without `.bin`, and waveform `All|A|B` source filter.
  Verification: `verify.ps1 -Milestone M9`, Debug x64 build 0 warnings/0 errors, 395 Core tests,
  `--demo` smoke launch exit 0. Manual dual-port hardware and ambiguous-dongle reconnect checks
  remain release-time manual tests.
- M9.2 review fixes: auto-selected ports now sync to the workspace (F5 start works), Bus Monitor
  close confirmation is recording-only per ADR-0008, `BusMonitorHost` registers F5/Ctrl+L/Ctrl+F/
  Ctrl+P, a first-reconnected slot is promoted from pending to leased while degraded, `.bin`
  export errors surface a banner, and demo descriptors only appear in the pickers while running.
