# Spec 07: WinUI 3 Workbench Shell, Multi-Tab Coordinator & UI Blocks (`ChingSerials.App`)

- **Owned Directories**: `src/ChingSerials.App/Shell/`, `Blocks/ConnectionBar/`, `Blocks/BusMonitorBar/`, `Blocks/SendComposer/`, `Blocks/StatusStrip/`, `Blocks/Settings/`, `Blocks/Waveform/`, `Panels/`, `Services/`
- **Related Standards**: [WinUI 3 & UX Standards](../standards/winui3-and-ux.md), [Coding & MVVM Standards](../standards/coding-and-mvvm.md), [Localization](../standards/localization.md), [ADR-0001](../adr/0001-winui3-unpackaged.md), [ADR-0006](../adr/0006-multi-tab-per-session-di-scope.md), [ADR-0007](../adr/0007-waveform-split-viewport-and-scottplot5.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - **`MainWindow` & `ITabShellCoordinator` (`v2.0 M7`)**: Title-bar integrated `TabView` (`ExtendsContentIntoTitleBar = true`) hosting isolated per-tab `AsyncServiceScope` instances for two tab kinds:
    1. **Serial Session Tab (`WorkbenchHost`)**: 4 primary regions (`ConnectionBar`, center `ReceiveViewport` + optional split `WaveformViewport` in `M8`, `SendComposer`, `StatusStrip`) + collapsible right-hand `ToolShelf` (`IToolPanel` plugins).
    2. **Passive Bus Monitor Tab (`BusMonitorHost`, `v2.0 M9`)**: 3 read-only regions (`BusMonitorBar`, center `ReceiveViewport` + optional split `WaveformViewport`, `StatusStrip`) — strictly omits `SendComposer` and `ToolShelf`.
  - **Per-Tab Workspace Facades (`ISessionWorkspace` & `IBusMonitorWorkspace`)**: Scoped coordinators exposing session engines, port-lease lifecycle, TX arbitration, `DisplayOptions`, per-tab `CenterLayoutMode`, and `HasActiveWorkForCloseConfirmation` so UI blocks never reference each other directly.
  - **`IToolPanel` Plugin Registry** (scoped per Serial Session tab, lazy-created views): `QuickCommandsPanel`, `PeriodicSendPanel`, `LineSignalsPanel`, `AutoReplyPanel` (`v1.1`), and `SequenceRunnerPanel` (`v2.0 M10`).
  - `ConnectionBar`, `BusMonitorBar` (`v2.0`), `SendComposer`, `StatusStrip`, and process-wide `SettingsWindow` (`SettingsViewModel` bound via `ITabShellCoordinator`).
  - Window-wide tab shortcuts (`Ctrl+T`, `Ctrl+Shift+T`, `Ctrl+W`, `Ctrl+Tab`, `Ctrl+Shift+Tab`) and active-tab shortcuts (`F5`, `Ctrl+K`, `Ctrl+L`, `Ctrl+F`, `Ctrl+P`, `Ctrl+E`, `Ctrl+1..9`, `Alt+W`).
- **Does NOT own**: Serial I/O, framing, codecs, `ReceiveViewport` internals ([Spec 08](08-ui-receive-viewport.md)), or `Waveform` internals ([Spec 09](09-waveform.md)).

---

## 2. Public App Contracts, Milestone Staging & DI Partition

### 2.1 v2.0 End-State Shell & Workspace Contracts (`M10` Complete)
> **Important Staging Note**: The C# listing below shows the **v2.0 end-state after `M7`–`M10` all land**. Because `M7.1`, `M8.2`, `M9.1`, and `M10.1` run in parallel, each milestone adds only its own members according to **§2.2 Milestone Contract Staging** so `M7` compiles cleanly before `IWaveformEngine`, `IBusMonitorSession`, or `IInteractiveSequenceRunner` exist.

```csharp
namespace ChingSerials.App.Shell;

public enum TabKind : byte
{
    SerialSession = 0,
    BusMonitor = 1, // Added in M9.2
}

public enum CenterLayoutMode : byte // Added in M8.3
{
    LogOnly = 0,   // Default on fresh install (90% Rule); seeded from AppSettings.DefaultCenterLayout for new tabs
    Split = 1,     // ReceiveViewport (top) + ContentSizer + WaveformViewport (bottom)
    PlotOnly = 2,  // Full-height WaveformViewport
}

public interface IToolPanel
{
    string Id { get; }                // "quick-commands", "periodic-send", "line-signals", "auto-reply", "sequence-runner"
    string TitleResourceKey { get; }  // e.g. "Panel_QuickCommands"
    string Glyph { get; }             // Segoe Fluent Icons glyph
    int Order { get; }
    UIElement CreateView();           // Lazy-created on first open within this tab's scope!
}

public sealed record DisplayOptions(
    ReceiveViewMode ViewMode = ReceiveViewMode.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    bool ShowTimestamps = true,
    bool ParseAnsiColors = true,
    bool ShowTxFrames = true,
    double FontSize = 13.0,
    byte BusChannelFilter = 0);       // Added in M9.2: 0 = All, 1 = Channel A only, 2 = Channel B only

public interface ITabWorkspaceBase : IAsyncDisposable
{
    Guid TabId { get; }
    TabKind Kind { get; }
    string TabTitle { get; }
    IRawFrameStore Frames { get; }
    IFileRecorder Recorder { get; }
    DisplayOptions DisplayOptions { get; }
    bool HasActiveWorkForCloseConfirmation { get; }

    // --- Added in M8.3 (Live Waveform) ---
    IWaveformEngine Waveform { get; }
    CenterLayoutMode CenterLayout { get; }
    double WaveformSplitRatio { get; set; }
    event EventHandler<CenterLayoutMode>? CenterLayoutChanged;
    void SetCenterLayout(CenterLayoutMode mode);

    event EventHandler? TabMetadataChanged;
    event EventHandler<DisplayOptions>? DisplayOptionsChanged;

    void UpdateDisplayOptions(Func<DisplayOptions, DisplayOptions> updater);
}

public interface ISessionWorkspace : ITabWorkspaceBase
{
    IPortSession Session { get; }
    IPeriodicSender PeriodicSender { get; }
    IQuickCommandSequenceRunner SequenceRunner { get; }           // v1.0 QuickCommands group delay runner
    IAutoReplyEngine AutoReply { get; }
    PortDescriptor? SelectedPort { get; set; }
    SerialConfig PendingConfig { get; set; }
    bool EnterSends { get; set; }
    bool IsDemoMode { get; set; }
    bool IsLoopbackFloodRunning { get; }

    // --- Added in M10.2 (Interactive Sequence Runner) ---
    IInteractiveSequenceRunner InteractiveSequenceRunner { get; }
    bool IsManualTxBlocked { get; } // True while InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle
    event EventHandler<bool>? ManualTxBlockedChanged;

    event EventHandler<bool>? DemoModeChanged;
    event EventHandler<bool>? LoopbackFloodChanged;

    Task ConnectSelectedAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    Task ToggleLoopbackFloodAsync();
    Task StopLoopbackFloodAsync();
    Task PersistActiveProfileAsync(CancellationToken ct = default);
}

// Added in M9.2 (Dual-Port Bus Monitor)
public interface IBusMonitorWorkspace : ITabWorkspaceBase
{
    IBusMonitorSession MonitorSession { get; }
    PortDescriptor? SelectedPortA { get; set; }
    PortDescriptor? SelectedPortB { get; set; }
    SerialConfig SharedOrChannelAConfig { get; set; }
    SerialConfig? IndependentChannelBConfig { get; set; }
    bool UseIndependentChannelBConfig { get; set; }
    string AliasA { get; set; }       // Added in M9.2: editable channel alias (max 8 chars)
    string AliasB { get; set; }       // Added in M9.2
    bool IsDemoBusRunning { get; }

    Task StartMonitoringAsync(CancellationToken ct = default);
    Task StopMonitoringAsync(CancellationToken ct = default);
    void SwapChannels();
    Task ToggleDemoBusAsync();
}

public interface ITabShellCoordinator
{
    IReadOnlyList<ITabWorkspaceBase> OpenTabs { get; }
    ITabWorkspaceBase? ActiveTab { get; }
    ISessionWorkspace? ActiveSerialWorkspace { get; } // Null when active tab is BusMonitor
    IMessenger? ActiveTabMessenger { get; }

    event EventHandler? ActiveTabChanged;
    event EventHandler? TabsChanged;

    Guid CreateSerialTab(bool activate = true);
    Guid CreateBusMonitorTab(bool activate = true); // Added in M9.2
    bool ActivateTab(Guid tabId);
    Task<bool> RequestCloseTabAsync(Guid tabId);
}
```

### 2.2 Milestone Contract Staging (`M7` -> `M8` -> `M9` -> `M10`)

| Milestone | Members Present on `ITabWorkspaceBase` / `ISessionWorkspace` | `HasActiveWorkForCloseConfirmation` Expression |
|---|---|---|
| **`M7`** (Multi-Tab Baseline) | `TabId`, `Kind` (`SerialSession`), `TabTitle`, `Frames`, `Recorder`, `DisplayOptions`, `Session`, `PeriodicSender`, `SequenceRunner`, `AutoReply` *(zero references to `Waveform`, `BusMonitor`, or `InteractiveSequenceRunner`)* | `Recorder.IsRecording \|\| PeriodicSender.Status.IsRunning \|\| SequenceRunner.Status.IsRunning \|\| AutoReply.Status.IsEnabled` |
| **`M8.3`** (+ Live Waveform) | Adds `Waveform` (`IWaveformEngine`), per-tab `CenterLayout`, `WaveformSplitRatio`, `SetCenterLayout(...)` | Unchanged from `M7` |
| **`M9.2`** (+ Bus Monitor) | Adds `IBusMonitorWorkspace`, `DisplayOptions.BusChannelFilter`, `CreateBusMonitorTab` | Serial Tab: unchanged; `BusMonitorWorkspace`: `Recorder.IsRecording` |
| **`M10.2`** (+ Interactive Sequence) | Adds `InteractiveSequenceRunner` (`IInteractiveSequenceRunner`), `IsManualTxBlocked`, `ManualTxBlockedChanged` | Adds `\|\| InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle` |

### 2.3 Port Lease Lifecycle Rules (`SessionWorkspace` & `BusMonitorWorkspace`)
Every workspace MUST keep `IPortLeaseRegistry` ([Spec 04](04-session.md)) 100% synchronized across open, failure, hot-plug COM migration, and close:
1. **Normalize & Virtual Bypass**: `IPortLeaseRegistry` normalizes names via `DeviceIdentityParser.NormalizePortName` and exempts `DEMO-*` virtual ports so multiple tabs can run Demo loopback/bus floods in parallel.
2. **Acquire + Failed-Open Rollback**:
   - Before `Session.ConnectAsync(port, config, ct)`, call `TryAcquire(port.PortName, TabId, TabTitle, SessionState.Connecting, out var owner)`. If `false`, abort before touching hardware and raise the *"In use in {owner.OwnerTabTitle}"* banner with **"Switch to Tab"** action.
   - Wrap `ConnectAsync` in `try/catch`: if `ConnectAsync` throws (`PortBusy`, `AccessDenied`, `InvalidConfig`, `OperationCanceledException`) and `Session.State == SessionState.Disconnected`, **immediately call `Release(port.PortName, TabId)`** so a failed open never leaves a stale lease.
   - Same-tab re-acquire (`OwnerTabId == TabId`) is idempotent and returns `true`.
3. **Pre-Open Hot-Plug Reconnect Claiming (`COM5 -> COM9`, Never Intercepted Late in `StateChanged`)**:
   - Because `PortSession.TryReconnectMatchedPortAsync` holds `_lifecycleLock` continuously across `OpenTransportAndStartLoopsLockedAsync`, calling `DisconnectAsync()` from `StateChanged` would block behind `_lifecycleLock` until the OS handle has already been opened (causing DTR/RTS glitches and a `PortBusy` retry storm). Claim **before** open, inside the claimer callback ([Spec 04](04-session.md)).
   - **Serial tab (`SessionWorkspace`)** wires `Session.ReconnectPortClaimer`. The callback runs once per reconnect **attempt**, before `TransitionState(Connecting)` and before `Open`:
     - `TryAcquire(matchedPort.PortName, TabId, TabTitle, SessionState.Connecting, out var existingOwner)`.
     - If `false`, record the *"In use in {OwnerTabTitle}"* banner and return `false`. `PortSession` aborts to `Disconnected` without opening and without further attempts.
     - If `true`, set `_pendingReconnectLeasePort = matchedPort.PortName` and return `true`.
   - Serial `Session.StateChanged` is **post-transition bookkeeping only**:
     - On `Connected(newPort)`: set `_leasedPort = newPort`, `Release` any distinct old `_leasedPort` (`COM5`), clear `_pendingReconnectLeasePort`, and `UpdateState(newPort, ...)`.
     - On fallback `Reconnecting(targetPort)`: `Release(_pendingReconnectLeasePort)` when it is distinct from `targetPort`. The next attempt must `TryAcquire` again; the released pending lease does not cover that later `Open`.
     - On `Disconnected`: `ReleaseAllForTab(TabId)` and clear `_leasedPort` / `_pendingReconnectLeasePort`.
   - **Bus Monitor tab (`BusMonitorWorkspace`) does not reuse this single-port state machine.** It has two leases (`_leasedPortA` / `_leasedPortB` plus `_pendingPortA` / `_pendingPortB`) wired to `IBusMonitorSession.ReconnectPortClaimer(channelId, candidate)` and `IBusMonitorSession.ReconnectPortReleaser(channelId, portName)`. Inner `SessionA` / `SessionB` keep `AutoReconnectEnabled = false` ([Spec 10](10-bus-monitor.md)); only `BusMonitorSession` reconnects.
     - A failed `TryAcquire` for `channelId` records the conflict, leaves that slot in `DegradedReconnecting`, and does **not** `Release` the surviving slot, `ReleaseAllForTab`, or disconnect the surviving session.
     - If `TryAcquire` succeeded for `channelId` and `BusMonitorSession`'s internal `ConnectAsync` subsequently throws, `BusMonitorSession` catches the error and invokes `ReconnectPortReleaser(channelId, candidate.PortName)`, releasing **only** that slot's pending name (inner `ConnectAsync` failure transitions that `PortSession` to `Disconnected`, which is **not** the serial `Reconnecting` path).
     - When that slot reaches `Connected`: promote only that slot's `_leasedPortX`, `Release` only that slot's old name, clear only that slot's pending, and `UpdateState` the new name.
     - `ReleaseAllForTab` runs only when the whole monitor stops (user Stop, ambiguous dual-unplug abort to `Disconnected`, or tab dispose).
4. **Tab Disposal Safety Net**: `DisposeAsync` calls `IPortLeaseRegistry.ReleaseAllForTab(TabId)` in `finally`.

### 2.4 Mandatory Process-Wide vs. Tab-Scoped Communication Partition (`M7`)
`WeakReferenceMessenger.Default` is **forbidden** inside tab-scoped ViewModels and Views:

| Signal / Action | Channel | Scoping & Propagation Rule |
|---|---|---|
| `F5`, `Ctrl+K/L/F/P/E`, `Ctrl+1..9`, `Alt+W`, `ZoomViewportMessage`, intra-tab composer/panel/banner messages | **Tab's Scoped `IMessenger`** | Strictly isolated to the target tab |
| `Language`, `Theme` | **Root Singleton Events** | `ILocalizationService.LanguageChanged`, `IThemeService` -> all tabs & `SettingsWindow` |
| `MaxBufferedFrames`, `ViewportFontSize`, `EnterSends`, `AutoReconnect` | **`IAppSettingsStore.Changed` (Root Singleton Event)** | Updates apply live to all open tabs |
| `DefaultCenterLayout`, `DefaultWaveformSplitRatio`, `IsToolShelfOpen`, `ActiveToolPanelId` | **Seed-on-Tab-Creation ONLY (`AppSettings`)** | Changing layout or ToolShelf in Tab A updates Tab A's live state and saves `AppSettings` as the **default seed for future tabs / next launch** — `IAppSettingsStore.Changed` handlers **MUST NOT** overwrite `CenterLayout` or `IsToolShelfOpen` on other already-open tabs! |
| Open / Close `SettingsWindow` (`Ctrl+,`) | **`ISettingsWindowService` (Root Singleton)** | Direct method call (`Toggle()` / `CloseIfOpen()`) |
| Developer Demo / 921600 Flood in `SettingsWindow` | **`ITabShellCoordinator.ActiveSerialWorkspace`** | Re-syncs on `ActiveTabChanged`; disabled when active tab is Bus Monitor |
| Shared Stores (`QuickCommands`, `AutoReplyRules`, `SendHistory`, `Sequences`, `DeviceProfiles`) | **Root Singleton Store `.Changed` Events** | Edits in Tab 1 refresh Tab 2 immediately |
| Unhandled Exception Banner (`App.xaml.cs`) | **`ITabShellCoordinator.ActiveTabMessenger`** | Routes error banner to currently visible tab |

### 2.5 Mandatory Pre-Feature File-Size Refactor Rule (700-Line Ceiling)
- `ReceiveViewportViewModel.cs` (`1,086` lines) -> split into `.cs`, `.Framing.cs`, `.Search.cs`, and `.Selection.cs` in `M7.0`.
- `ConnectionBarViewModel.cs` (`698` lines) -> split into `.cs` and `.ConfigFlyout.cs` in `M7.0`.
- `PortSession.cs` (`1,226` lines) -> widen **both** `private readonly IRawFrameStore _frames;` field and `internal PortSession(..., IRawFrameStore frameStore, ...)` parameter in `M7.0`; add zero Bus Monitor business logic to `PortSession.cs`.

---

## 3. UI Block Specifications

### 3.1 `ConnectionBar` Block (Top of Serial Session Tab)
- **Port Picker ComboBox (`Ctrl+K`)**: Shows `COM5 · USB-SERIAL CH340`, `VID:PID`, and cross-tab *"In use in {OwnerTabTitle}"* badges from `IPortLeaseRegistry` (virtual `DEMO-*` ports never show in-use badges).
- **Compact Config Pill (`115200 · 8N1`)**: Flyout for preset/custom Baud (`110–4,000,000`), Data/Parity/Stop/Flow, explicit Initial DTR & RTS, and Auto-reconnect.
- **Primary Action (`F5`)**: Open / Close / Cancel-Reconnect integrated with `IPortLeaseRegistry`.
- **Right Controls**: Center Waveform Layout pill (`Log | Split | Plot`, `Alt+W`, added in `M8.3`), ToolShelf toggle, Settings gear.

### 3.2 `SendComposer` Block (Serial Session Tab Only)
- `Text` | `HEX` | `MIX` input (`Ctrl+E`), `Up`/`Down` Send History, Line Ending & Checksum pills, Periodic toggle, and "Save to Quick Commands".
- **Sequence Lockout (`M10.2`)**: Disabled with inline status pill while `ISessionWorkspace.IsManualTxBlocked == true`.

### 3.3 `ToolShelf` & Lazy `IToolPanel` Plugins (Serial Session Tab Only)
1. `QuickCommandsPanel` (`Order = 10`)
2. `PeriodicSendPanel` (`Order = 20`)
3. `LineSignalsPanel` (`Order = 30`)
4. `AutoReplyPanel` (`Order = 40`, v1.1)
5. `SequenceRunnerPanel` (`Order = 50`, v2.0 `M10.2`)

### 3.4 `StatusStrip` Block (Footer)
- Connection state + TX/RX (or CH-A/CH-B) activity LEDs, byte/rate counters, Streaming Record (`.bin` omitted in Bus Monitor), Export, and `Portable` badge.

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Two tabs click Open on `COM5` simultaneously** | `IPortLeaseRegistry.TryAcquire` serializes acquisition atomically; loser shows *"In use in Tab X"* banner with **"Switch to Tab"** without touching the OS handle. |
| **Tab 1 opens `DEMO-LOOPBACK` flood while Tab 2 also opens `DEMO-LOOPBACK` or `COM3`** | Both succeed concurrently: `SwitchableSerialTransport` creates per-call `LoopbackSerialTransport` instances inside `OpenAsync`, and `IPortLeaseRegistry` exempts `DEMO-*` ports. |
| **Tab 1 unplugs from `COM5` and replugs onto `COM9` while Tab 2 already holds `COM9`** | `PortSession` invokes `ReconnectPortClaimer("COM9")` **before** opening the OS handle; `TryAcquire` returns `false`, so `PortSession` aborts reconnect immediately with zero DTR/RTS pulse and zero `PortBusy` retry storm, releasing `COM5` and alerting the user. |
| **Tab 1 switches `CenterLayout` to `Split` while Tab 2 is in `LogOnly`** | Tab 2 stays in `LogOnly`; `AppSettings.DefaultCenterLayout` only seeds newly opened Tab 3 (and next app launch). |
| **User cancels close confirmation dialog on `Alt+F4` / window `X`** | `MainWindow` resets `_isShuttingDown = false` so subsequent close clicks work normally. |
| **Closing the last remaining tab via `Ctrl+W`** | Opens 1 fresh disconnected Serial Session tab rather than exiting the app (`Alt+F4` / window `X` exits). |

---

## 5. Acceptance Criteria

- `BuildServiceProvider(ValidateScopes = true, ValidateOnBuild = true)` succeeds in `DEBUG`.
- Zero `WeakReferenceMessenger.Default` usages in tab-scoped `Blocks/**` (excluding `Settings`), `Panels/**`, and `WorkbenchHost*` (`ArchitectureGuardTests`).
- Full parity across `en-US` and `zh-CN` in both Light and Dark themes.
