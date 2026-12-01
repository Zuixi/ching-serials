# ADR-0006: Title-Bar Multi-Tab Shell, Per-Tab DI Scope & Strictly-Passive Bus Monitor Tabs

- **Status**: Accepted
- **Date**: 2026-12-01

## Context

Ching Serials v1.x deliberately designed `PortSession` as an instantiable `Transient` class (`CoreServiceCollectionExtensions`) while keeping `ChingSerials.App` wired as a single-session window (`Singleton` registrations for `ISessionWorkspace`, `SettingsViewModel`, UI block ViewModels, and `WeakReferenceMessenger.Default` across 60+ call sites).

For v2.0, two headline capabilities share the window shell:
1. **Multi-Port Tabs**: Debugging multiple COM ports inside a single Windows Terminal / Edge-style window without opening separate OS processes.
2. **Dual-Port Passive Bus Monitor**: Sniffing two UART lines (`Channel A` and `Channel B`, e.g., TX and RX between two embedded devices) merged into a single session view.

A naive multi-tab refactor runs into five concrete hazards in the current WinUI 3 codebase:
1. **XAML Parameterless Construction & Singleton-Consuming-Scoped Crash (`ValidateScopes = true`)**:
   - `WorkbenchHost` and child views currently resolve ViewModels via `App.CurrentApp.Services` or XAML parameterless constructors.
   - `SettingsViewModel` (a root singleton) currently injects `ISessionWorkspace` in its constructor. Making `ISessionWorkspace` `Scoped` without refactoring `SettingsViewModel` immediately crashes `BuildServiceProvider()` under `ValidateOnBuild = true` / `ValidateScopes = true`.
2. **Cross-Tab `WeakReferenceMessenger.Default` Crosstalk vs. Dead Global Events**:
   - Shortcuts (`F5`, `Ctrl+L`, `Ctrl+F`, `Ctrl+P`, `Ctrl+E`, `Ctrl+1..9`) and intra-tab UI intents (`PopulateSendComposerMessage`, `SaveToQuickCommandMessage`) currently broadcast on `WeakReferenceMessenger.Default`. Moving tabs to scoped messengers without an explicit partition table either causes `F5` to disconnect every tab or breaks `SettingsViewModel` (`BufferCapacityChangedMessage`, `CloseSettingsMessage`) and `App.OnUnhandledException` (`ShowBannerMessage`).
3. **`SwitchableSerialTransportFactory` Mutable Singleton Race**:
   - v1.x uses a stateful `SetNextTransportLoopback(bool)` flag and single `ActiveLoopback` property on a singleton factory, which races when two tabs connect concurrently or when one tab runs a 921600 loopback flood while another opens a hardware COM port.
4. **Check-Then-Open Port Race Across Tabs**:
   - A passive port-status dictionary cannot stop two tabs from calling `ConnectAsync("COM5")` concurrently; cross-tab port ownership requires an atomic `TryAcquire` lease before opening the OS handle.
5. **Bus Monitor Hardware Safety & Triple-Buffering**:
   - Hiding `SendComposer` in XAML alone does not prevent accidental writes or pin toggles if write-capable services exist, and running two default `PortSession`s alongside a merged `RawFrameStore` would allocate three `10,000`-frame / `16 MB` ring buffers at 921600 baud.

## Decision

1. **Title-Bar Integrated `TabView` Window Shell**:
   - `MainWindow` sets `ExtendsContentIntoTitleBar = true` and hosts a top-level WinUI 3 `TabView` managed by root singleton `ITabShellCoordinator`, updating `AppWindowTitleBar.SetDragRectangles` dynamically on layout/tab count changes.
   - Startup opens **1 disconnected Serial Session tab** by default (preserving the MCU-reset / flasher-friendly zero-auto-open rule). v2.0 defers intra-tab split panes (multi-instance windows remain supported for side-by-side comparison).
   - The `+` new-tab split button creates either a **Serial Session Tab** (`Ctrl+T`, default click) or a **Bus Monitor Tab** (`Ctrl+Shift+T`).

2. **One `AsyncServiceScope` + Isolated `IMessenger` Per Tab, Backed by an Explicit Routing Partition**:
   - **Root Singletons**: `IPortDiscoveryService`, `IPortLeaseRegistry` (UI-free Core atomic lease table), `IChecksumRegistry`, `IStoragePaths`, `IAtomicJsonStore`, `IAppSettingsStore` (with `Changed` event), `IDeviceProfileStore`, `IQuickCommandStore`, `IAutoReplyRuleStore`, `ISendHistoryStore`, `ISequenceDefinitionStore`, `ILocalizationService`, `IThemeService`, `IUiDispatcher`, `IDialogService`, `ISettingsWindowService`, `ITabShellCoordinator`, and `SettingsViewModel` (which injects `ITabShellCoordinator`, **never** scoped `ISessionWorkspace`).
   - **Per-Tab `Scoped` (`AsyncServiceScope`)**: `IMessenger` (`new WeakReferenceMessenger()` per tab), `SwitchableSerialTransportFactory` / `ISerialTransportFactory` (per-tab scoped so each tab tracks its own open `DEMO-*` `LoopbackSerialTransport` handles for `InjectRx` without cross-tab races), `ISessionWorkspace` (for Serial tabs) or `IBusMonitorWorkspace` (for Bus Monitor tabs), `IToolPanelRegistry`, `WorkbenchHostViewModel` / `BusMonitorHostViewModel`, all UI block ViewModels, `IToolPanel` plugins, and per-session `Transient` engines (`IPortSession`, `IBusMonitorSession`, `IFileRecorder`, `IPeriodicSender`, `IQuickCommandSequenceRunner`, `IInteractiveSequenceRunner`, `IAutoReplyEngine`, `IWaveformEngine`).
   - **Explicit Partition Rule** (full table in [Spec 07 §2.4](../specs/07-ui-workbench.md)):
     - Intra-tab commands/shortcuts (`F5`, `Ctrl+K/L/F/P/E`, `Ctrl+1..9`, `Alt+W`, composer/search/banner messages) use the **tab-scoped `IMessenger`** ONLY (`WeakReferenceMessenger.Default` is banned in tab-scoped classes).
     - Process-wide changes (`IAppSettingsStore.Changed`, `ILocalizationService.LanguageChanged`, `IThemeService`, shared store `Changed` events, `ISettingsWindowService.ShowOrActivate/CloseIfOpen`, and `ITabShellCoordinator.ActiveTabMessenger` for unhandled-exception banners) use strongly-typed root singleton services/events.
   - Tab host views (`WorkbenchHost`, `BusMonitorHost`) receive their tab `IServiceProvider` explicitly and push scoped ViewModels down to child block views — never calling `App.CurrentApp.Services` for scoped services.

3. **Parameterless `ISerialTransportFactory.Create()` + Per-Tab Scoped `OpenAsync(portName, ...)` Routing**:
   - `ISerialTransportFactory.Create()` keeps its existing parameterless signature ([Spec 02](../specs/02-transport.md)). Registered **per-tab `Scoped`**, `SwitchableSerialTransportFactory.Create()` returns a fresh per-connection `SwitchableSerialTransport : ISerialTransport` wrapper with zero cross-tab shared state: inside `OpenAsync(portName, config, ct)`, `DEMO-*` port names instantiate an isolated `LoopbackSerialTransport` owned by that connection and registered in the tab's scoped factory table by normalized port name (so `SessionWorkspace.ToggleLoopbackFloodAsync` and `BusMonitorWorkspace.ToggleDemoBusAsync` can invoke `InjectRx` on their own tab's loopback handle without leaking across tabs), while all other port names instantiate `SerialPortStreamTransport`.

4. **Strictly-Passive Bus Monitor Architecture, `NullFrameStore` & Zero-Cost `DataFrame.ChannelId`**:
   - v2.0 Bus Monitor is **strictly passive (read-only)** — transparent A↔B bridging/forwarding is excluded.
   - Defense-in-depth read-only enforcement: `BusMonitorSession` wraps both underlying transports in `ReadOnlySerialTransportDecorator` (forcing `InitialDtr = false, InitialRts = false, FlowControl = None` on open, and throwing `InvalidOperationException` on `WriteAsync`, `SendBreakAsync`, `SetDtr`, and `SetRts`). In UI, `BusMonitorHost` omits both `SendComposer` and `ToolShelf` write panels (rendering compact read-only `CTS/DSR/CD/RI` pin indicators directly in `BusMonitorBar`).
   - **Mandatory Single Buffer**: `BusMonitorSession` injects `NullFrameStore.Instance` (`IRawFrameStore` discard implementation) into internal `SessionA` and `SessionB` via `PortSession`'s `internal` constructor seam (widening both `PortSession._frames` field and parameter from `RawFrameStore` to `IRawFrameStore`). `IBusMonitorSession.Frames` is the sole `RawFrameStore` in a Bus Monitor tab.
   - `DataFrame` adds an optional trailing `byte ChannelId = 0` (`0 = Default`, `1 = ChannelA`, `2 = ChannelB`), fitting inside existing struct alignment padding after 1-byte `FrameDirection` with **0 bytes of extra memory per frame**.
   - `BusMonitorSession` performs an **arrival-order merge** under a short lock (forwarding both `Rx` and `Marker` frames, never `Tx`), assigning a single monotonic `SequenceId` while preserving each frame's true read-completion `Timestamp` without artificial clamping.

5. **Atomic Pre-Open Port Leasing (`IPortLeaseRegistry` + `ReconnectPortClaimer`) & Staged `.Status` Close Confirmation**:
   - `IPortLeaseRegistry` (`ChingSerials.Core.Session`) normalizes port names via `DeviceIdentityParser.NormalizePortName`, exempts virtual `DEMO-*` ports so multiple tabs can run Demo floods concurrently, allows idempotent re-acquire by the same `tabId`, and releases in `catch` if `OpenAsync` fails.
   - **Pre-Open Reconnect Claiming**: Because `PortSession.TryReconnectMatchedPortAsync` holds `_lifecycleLock` across `OpenTransportAndStartLoopsLockedAsync`, intercepting reconnects inside `StateChanged` is too late (the OS handle would already open and pulse DTR/RTS). `SessionWorkspace` registers `IPortSession.ReconnectPortClaimer`. Each backoff attempt invokes it **before** `TransitionState(Connecting)` and before `Open`, and a failed `Open` must claim again on the next attempt. A `false` claim aborts reconnect with no further attempts and no OS open. `StateChanged` only finalizes bookkeeping after `Connected` (releasing the old `COM5` lease once `COM9` is open) or releases the pending name on fallback `Reconnecting` / `Disconnected`.
   - **Bus Monitor leases are per slot**: inner `SessionA` / `SessionB` keep `AutoReconnectEnabled = false` (the `PortSession` default is `true`). Only `BusMonitorSession` reconnects, passing `byte channelId` to `ReconnectPortClaimer(channelId, candidate)` and calling `ReconnectPortReleaser(channelId, candidate.PortName)` if inner `ConnectAsync` throws. A failed claim or a failed `ConnectAsync` on one slot releases only that slot's pending name and leaves the surviving slot leased and open. `ReleaseAllForTab` runs only when the whole monitor stops.
   - Closing a tab or the main window prompts for confirmation **iff** `workspace.HasActiveWorkForCloseConfirmation` is `true`:
     - Serial Tab (`M7`–`M9`): `Recorder.IsRecording || PeriodicSender.Status.IsRunning || SequenceRunner.Status.IsRunning || AutoReply.Status.IsEnabled` (extended in `M10` with `|| InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle`).
     - Bus Monitor Tab (`M9+`): `Recorder.IsRecording`.
   - Canceling the close prompt inside `AppWindow.Closing` resets `_isShuttingDown = false` cleanly so subsequent close attempts always work.

## Consequences

- **Positive**: Zero `ValidateScopes` DI crashes; zero cross-tab shortcut crosstalk; `SettingsViewModel` works cleanly across all tabs; zero triple-buffering in Bus Monitor; atomic port lease prevents same-window open races and is 100% unit-testable in `ChingSerials.Core.Tests`.
- **Negative / Trade-offs**: Requires a mechanical constructor-injection pass across existing UI block ViewModels (`WeakReferenceMessenger.Default` -> injected `IMessenger`) and splitting near-limit ViewModels (`ReceiveViewportViewModel`, `ConnectionBarViewModel`) before adding v2 features.
