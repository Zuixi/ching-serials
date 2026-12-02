# Milestone M7: Multi-Port Tabs & Per-Tab DI Scope Foundation (v2.0 P0)

- **Status**: `[x] Completed`
- **Dependencies**: `M6` complete (v1.1 baseline)
- **Parallelism**:
  - Complete **`M7.0`** first (~15 min shared-seam & file-split commit).
  - Once `M7.0` lands, **`M7.1–M7.3` (`App/**`)**, **`M8.2` (`Core/Waveform/**`)**, **`M9.1` (`Core/Session/BusMonitor*` + `ReadOnlySerialTransportDecorator`)**, and **`M10.1` (`Core/Automation/InteractiveSequence*`)** have **100% disjoint `Owned Paths`** and can run in parallel.
- **Required Reading**:
  - [ADR-0008: Multi-Tab Shell & Per-Tab DI Scope](../adr/0008-multi-tab-per-session-di-scope.md)
  - [Spec 02: Transport](../specs/02-transport.md)
  - [Spec 04: Session (`IPortLeaseRegistry`)](../specs/04-session.md)
  - [Spec 06: Storage (`IAppSettingsStore.Changed`)](../specs/06-storage.md)
  - [Spec 07: WinUI 3 Workbench Shell & Routing Partition](../specs/07-ui-workbench.md)
  - [Coding & MVVM Standards (700-Line Ceiling)](../standards/coding-and-mvvm.md)

---

## Scope

Split existing oversized ViewModels, land the minimal v2.0 shared Core contracts (`PortLeaseRegistry`, `IAppSettingsStore.Changed`, `DataFrame.ChannelId`), and upgrade `ChingSerials.App` to a Windows Terminal / Edge-style **title-bar `TabView`** with per-tab `AsyncServiceScope`, isolated `IMessenger`, per-instance `OpenAsync(portName)` transport routing, atomic cross-tab port leasing, and accurate `.Status`-based close protection.

---

## Tasks

### [x] M7.0 Pre-Flight File Splits & v2.0 Shared Core Seams
- **Owned Paths**:
  - `src/ChingSerials.App/Blocks/ReceiveViewport/ReceiveViewportViewModel*.cs`
  - `src/ChingSerials.App/Blocks/ConnectionBar/ConnectionBarViewModel*.cs`
  - `src/ChingSerials.Core/DataFrame.cs`
  - `src/ChingSerials.Core/Session/PortSession.cs`
  - `src/ChingSerials.Core/Session/ReconnectCoordinator.cs`
  - `src/ChingSerials.Core/Session/SessionContracts.cs`
  - `src/ChingSerials.Core/Session/PortLeaseRegistry.cs`
  - `src/ChingSerials.Core/Storage/StorageContracts.cs`
  - `src/ChingSerials.Core/Storage/StoragePaths.cs`
  - `src/ChingSerials.Core/Storage/SettingsAndProfileStores.cs`
  - `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`
  - `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`
  - `tests/ChingSerials.Core.Tests/Session/PortLeaseRegistryTests.cs`
  - `tests/ChingSerials.Core.Tests/Session/PortSessionTests.cs`
- **Deliverables**:
  - **Enforce 700-line file budget before feature work**:
    - Split `ReceiveViewportViewModel.cs` (`1,086` lines) into `.cs`, `.Framing.cs`, `.Search.cs`, and `.Selection.cs` `partial` files (`<= 450` lines each, zero behavioral change).
    - Split `ConnectionBarViewModel.cs` (`698` lines) into `.cs` and `.ConfigFlyout.cs` `partial` files.
  - Add `"ScottPlot"` and `"SkiaSharp"` to `ArchitectureGuardTests` forbidden Core assembly/package prefixes so `M8.1` can verify Core isolation immediately without colliding with `M7.1` on `ArchitectureGuardTests.cs`.
  - Add trailing `byte ChannelId = 0` + `BusChannelIds` to `DataFrame.cs` (`0`-byte struct growth) and widen **both** `PortSession`'s `private readonly IRawFrameStore _frames;` field and its `internal PortSession(..., IRawFrameStore frameStore, ...)` constructor parameter from `RawFrameStore` to `IRawFrameStore`.
  - Add `Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }` to `IPortSession` / `PortSession`: invoke it inside `TryReconnectMatchedPortAsync` while holding `_lifecycleLock`, **before `TransitionState(Connecting)`** and **before `OpenTransportAndStartLoopsLockedAsync`** — if it returns `false`, stop `ReconnectCoordinator` immediately (no `Connecting` flash, no OS handle open, no DTR/RTS pulse, no 3x `PortBusy` retries, and no redundant generic `ErrorOccurred(PortBusy)` overwriting the workspace's conflict banner), emit `marker:disconnected`, and transition to `Disconnected` (verified by unit test in `PortSessionTests.cs`).
  - Implement UI-free `IPortLeaseRegistry` / `PortLeaseRegistry` in `ChingSerials.Core.Session` (normalizing via `DeviceIdentityParser.NormalizePortName`, exempting `DEMO-*` virtual ports, allowing idempotent same-`tabId` re-acquire), registered `Singleton` in `AddChingSerialsCore()`, with concurrency, normalization, Demo-bypass, and conflict unit tests in `PortLeaseRegistryTests.cs`.
  - Add `event EventHandler<AppSettings>? Changed` to `IAppSettingsStore` (`AppSettingsStore`), add `DefaultCenterLayout = "LogOnly"` and `DefaultWaveformSplitRatio = 0.45` (seed-only for newly opened tabs) to `AppSettings`, and add `SequencesFilePath` (`sequences.json`) to `IStoragePaths` / `StoragePaths`.

### [x] M7.1 Per-Instance Demo Transport Routing, Scoped DI & Message Partition
- **Owned Paths**: `src/ChingSerials.App/Shell/SwitchableSerialTransport*.cs`, `src/ChingSerials.App/App.xaml.cs`, `src/ChingSerials.App/Blocks/Settings/**`, `src/ChingSerials.App/Shell/WorkbenchHost*`, `src/ChingSerials.App/Shell/WorkbenchMessages.cs`, `src/ChingSerials.App/Shell/SessionWorkspace.cs`, `src/ChingSerials.App/Blocks/{ConnectionBar,ReceiveViewport,SendComposer,StatusStrip}/**`, `src/ChingSerials.App/Panels/**`, `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`
- **Deliverables**:
  - Keep `ISerialTransportFactory.Create()` parameterless ([Spec 02](../specs/02-transport.md)): register `SwitchableSerialTransportFactory` / `ISerialTransportFactory` as **per-tab `Scoped`** returning a fresh per-call `SwitchableSerialTransport : ISerialTransport` that resolves `DEMO-*` (`LoopbackSerialTransport`, tracked in that tab's scoped factory by normalized port name for `InjectRx`) vs. hardware (`SerialPortStreamTransport`) inside `OpenAsync(portName, config, ct)`, removing singleton `_useLoopbackForNextCreate` / shared `ActiveLoopback` cross-tab races.
  - Convert tab-local services in `App.xaml.cs` from `Singleton` to **`Scoped`** (`IMessenger` -> `new WeakReferenceMessenger()`, `SwitchableSerialTransportFactory` / `ISerialTransportFactory`, `ISessionWorkspace`, `IToolPanelRegistry`, `WorkbenchHostViewModel`, block ViewModels, `IToolPanel` plugins, and panel ViewModels) while keeping `ValidateScopes = true` and `ValidateOnBuild = true` green in `DEBUG`; update `App.OnLaunched` `--demo` handling so it passes an initial demo flag into `MainWindow` / `ITabShellCoordinator` for Tab 1 instead of resolving scoped `ISessionWorkspace` from the root `ServiceProvider`.
  - Refactor root singleton `SettingsViewModel` to inject `ITabShellCoordinator` + `ISettingsWindowService` instead of scoped `ISessionWorkspace`, broadcasting global setting updates via `IAppSettingsStore.Changed` (removing `BufferCapacityChangedMessage` / `OpenSettingsMessage` / `CloseSettingsMessage`) and routing `App.OnUnhandledException` banners via `ITabShellCoordinator.ActiveTabMessenger` ([Spec 07 §2.3](../specs/07-ui-workbench.md)).
  - Refactor `WorkbenchHost` and child views to receive scoped dependencies from the tab's `IServiceProvider` (never `App.CurrentApp.Services`), replace all `WeakReferenceMessenger.Default` usages in `Blocks/**`, `Panels/**`, and `WorkbenchHost*` with injected `IMessenger`, and enforce **zero `WeakReferenceMessenger.Default` references** in those directories via `ArchitectureGuardTests`.

### [x] M7.2 Title-Bar `TabView` Chrome, `ITabShellCoordinator` & Tab Lifecycle
- **Owned Paths**: `src/ChingSerials.App/Shell/MainWindow*`, `src/ChingSerials.App/Shell/TabShellCoordinator.cs`, `src/ChingSerials.App/Strings/**`
- **Deliverables**:
  - `MainWindow` with `ExtendsContentIntoTitleBar = true`, integrated `TabView`, dynamic `AppWindowTitleBar.SetDragRectangles` calculation on tab/size changes, and `720 x 480` minimum bounds.
  - Startup opens **1 disconnected Serial Session tab** (`--demo` pre-enables Demo mode on Tab 1 without auto-opening hardware ports); closing the last remaining tab via `Ctrl+W` opens a fresh empty disconnected Serial tab rather than exiting the window.
  - Dynamic tab headers (`COM5 · 115200` / `New Session`, semantic connection/recording dot), `+` button (`Ctrl+T`), close (`Ctrl+W` / middle-click), and `Ctrl+Tab` / `Ctrl+Shift+Tab` switching.
  - Clean async tab teardown (`await tabScope.DisposeAsync()`): stops flood/automation/recording, disconnects session, calls `IPortLeaseRegistry.ReleaseAllForTab(tabId)`, and saves `DeviceProfile`.

### [x] M7.3 Cross-Tab Port Lease UX, Reconnect Lease Migration & `.Status` Close Guard
- **Owned Paths**: `src/ChingSerials.App/Blocks/ConnectionBar/**`, `src/ChingSerials.App/Shell/SessionWorkspace.cs`, `src/ChingSerials.App/Shell/MainWindow.xaml.cs`, `src/ChingSerials.App/Strings/**`
- **Deliverables**:
  - Wire `SessionWorkspace` to `IPortLeaseRegistry` following [Spec 07 §2.3](../specs/07-ui-workbench.md):
    - `TryAcquire` before `ConnectAsync` + immediate `Release` inside `catch` if `ConnectAsync` fails (`PortBusy`/`AccessDenied`/canceled).
    - Register `Session.ReconnectPortClaimer` to call `TryAcquire(matchedPort)` **once per reconnect attempt**, before `TransitionState(Connecting)` and before `Open` (a rejected claim must not flash `Connecting` or touch the OS handle). `Session.StateChanged` is post-transition bookkeeping only: release old `COM5` once `COM9` reaches `Connected`; release `_pendingReconnectLeasePort` on fallback `Reconnecting` so the **next** attempt must `TryAcquire` again. Do not loop the three opens inside one `_lifecycleLock` hold.
    - Show *"In use in {OwnerTabTitle}"* badges in `ConnectionBar` dropdown (never on `DEMO-*` ports) and a non-blocking banner with one-click **"Switch to Tab"** (`ITabShellCoordinator.ActivateTab`) on conflict.
  - Follow **Milestone Contract Staging ([Spec 07 §2.2](../specs/07-ui-workbench.md))**: `M7` `ISessionWorkspace` does **not** reference `IWaveformEngine` or `IInteractiveSequenceRunner`; `HasActiveWorkForCloseConfirmation` at `M7` is `Recorder.IsRecording || PeriodicSender.Status.IsRunning || SequenceRunner.Status.IsRunning || AutoReply.Status.IsEnabled`.
  - **Window-Close Cancel Safety**: Reset `_isShuttingDown = false` when the user cancels the close confirmation dialog in `MainWindow` / `App.OnMainWindowClosing` so subsequent close attempts never wedge.
  - Verify `en-US` / `zh-CN` 100% resource parity (`LocalizationGuardTests` + `LocalizationParityTests`).

---

## Verification Commands
```powershell
pwsh scripts/verify.ps1 -Milestone M7
pwsh scripts/verify.ps1 -Full
```

## Handoff Notes
- **M7.0** (verified `verify.ps1 -Fast` PASS): Split `ReceiveViewportViewModel` into 4 partials (`.cs`, `.Framing.cs`, `.Search.cs`, `.Selection.cs`, all 208–385 lines) and `ConnectionBarViewModel` into 2 partials (`.cs`, `.ConfigFlyout.cs`, 438 / 269 lines). Added `BusChannelIds` + `DataFrame.ChannelId`, widened `PortSession._frames` + internal ctor to `IRawFrameStore`, added `IPortSession.ReconnectPortClaimer` (invoked under `_lifecycleLock` before `TransitionState(Connecting)` and `Open`), implemented `PortLeaseRegistry` (`Singleton` in Core DI), added `AppSettingsStore.Changed` + `DefaultCenterLayout`/`DefaultWaveformSplitRatio` + `StoragePaths.SequencesFilePath`, and locked `ScottPlot`/`SkiaSharp` out of Core in `ArchitectureGuardTests`. All four parallel lanes (`M7.1–M7.3`, `M8.1–M8.2`, `M9.1`, `M10.1`) are now unblocked.
- **M7.1** (verified Debug `ValidateScopes=true`/`ValidateOnBuild=true` `--demo` launch+WM_CLOSE exit 0 & `verify.ps1 -Full` PASS): Converted `SwitchableSerialTransportFactory`/`ISerialTransportFactory` to per-tab `Scoped` returning per-connection `SwitchableSerialTransport` (routing `DEMO-*` vs hardware inside `OpenAsync` and tracking per-tab active loopbacks by normalized port name). Converted tab-local DI services (`IMessenger`, `ISessionWorkspace`, `IToolPanelRegistry`, `WorkbenchHostViewModel`, block/panel ViewModels & `IToolPanel` plugins) to `Scoped`; added `TabShellContracts.cs` (`TabKind`, `ITabWorkspaceBase`, `ITabShellCoordinator`) and root singleton `TabShellCoordinator`; refactored `SettingsViewModel`, `App.OnLaunched`/`OnUnhandledException`, `MainWindow`, `WorkbenchHost`, all `Blocks/**`, and all `Panels/**` off `WeakReferenceMessenger.Default` & `App.CurrentApp.Services` (removed `OpenSettingsMessage`/`CloseSettingsMessage`/`BufferCapacityChangedMessage`, propagating live settings via `IAppSettingsStore.Changed`). Extracted `SettingsModels.cs` & `AutoReplyItemModels.cs` to stay under the 700-line ceiling and locked zero `WeakReferenceMessenger.Default`/`App.CurrentApp.Services` in tab-scoped UI via `ArchitectureGuardTests`.
- **M7.2 & M7.3** (verified Debug `--demo` `ValidateScopes=true` launch+`WM_CLOSE` exit 0, `verify.ps1 -Milestone M7` PASS, `verify.ps1 -Full` PASS): Upgraded `MainWindow` (`MainWindow.xaml`, `MainWindow.xaml.cs`, `MainWindow.Chrome.cs`, `ShellTabHeader.cs`) to a title-bar `TabView` (`ExtendsContentIntoTitleBar=true`, dynamic `AppWindowTitleBar.SetDragRectangles` with DPI/inset awareness, semantic status + recording dots, `Ctrl+T`/`Ctrl+W`/`Ctrl+Tab`/`Ctrl+Shift+Tab`, and clean shutdown guards). Upgraded `TabShellCoordinator` with `.Status`-based single-tab & window-close confirmation dialogs, last-tab replacement (opening a fresh disconnected Serial tab instead of exiting on `Ctrl+W`), post-settings seeding for newly created tabs, and drag-reorder sync; reset `_isShuttingDown = false` in `App.xaml.cs` when window close is canceled. Wired `SessionWorkspace` (`SessionWorkspace.cs` + `SessionWorkspace.PortLease.cs`) to `IPortLeaseRegistry` (`TryAcquire` + catch rollback, pre-open `ReconnectPortClaimer` + post-transition `StateChanged` lease migration/release, `DisposeAsync` safety net), added cross-tab `"In use in {0}"` dropdown badges in `ConnectionBar` (never on `DEMO-*`), added one-click `"Switch to Tab"` conflict banner action in `WorkbenchHost`, and shipped full `en-US`/`zh-CN` localization parity.
