# Spec 07: WinUI 3 Workbench Shell, Multi-Tab Coordinator & UI Blocks (`ChingSerials.App`)

- **Owned Directories**: `src/ChingSerials.App/Shell/`, `Blocks/ConnectionBar/`, `Blocks/BusMonitorBar/`, `Blocks/SendComposer/`, `Blocks/StatusStrip/`, `Blocks/Settings/`, `Blocks/Waveform/`, `Panels/`, `Services/`
- **Related Standards**: [WinUI 3 & UX Standards](../standards/winui3-and-ux.md), [Coding & MVVM Standards](../standards/coding-and-mvvm.md), [Localization](../standards/localization.md), [ADR-0001](../adr/0001-winui3-unpackaged.md), [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md), [ADR-0007](../adr/0007-waveform-split-viewport-and-scottplot5.md), [ADR-0014](../adr/0014-auto-update-and-global-menu.md), [Spec 14 Updates](14-updates.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - **`MainWindow` & `ITabShellCoordinator` (`v2.0 M7`)**: Title-bar integrated `TabView` (`ExtendsContentIntoTitleBar = true`) hosting isolated per-tab `AsyncServiceScope` instances for two tab kinds:
    1. **Serial Session Tab (`WorkbenchHost`)**: 4 primary regions (`ConnectionBar`, center `ReceiveViewport` + optional split `WaveformViewport` in `M8`, `SendComposer`, `StatusStrip`) + collapsible right-hand `ToolShelf` (`IToolPanel` plugins).
    2. **Passive Bus Monitor Tab (`BusMonitorHost`, `v2.0 M9`)**: 3 read-only regions (`BusMonitorBar`, center `ReceiveViewport` + optional split `WaveformViewport`, `StatusStrip`) — strictly omits `SendComposer` and `ToolShelf`.
  - **Per-Tab Workspace Facades (`ISessionWorkspace` & `IBusMonitorWorkspace`)**: Scoped coordinators exposing session engines, port-lease lifecycle, TX arbitration, `DisplayOptions`, per-tab `CenterLayoutMode`, and `HasActiveWorkForCloseConfirmation` so UI blocks never reference each other directly.
  - **`IToolPanel` Plugin Registry** (scoped per Serial Session tab, lazy-created views): `QuickCommandsPanel`, `PeriodicSendPanel`, `LineSignalsPanel`, `AutoReplyPanel` (`v1.1`), `SequenceRunnerPanel` (`v2.0 M10`), and `NetworkForwardPanel` (`v2.1 M12.2`, `Order = 60`).
  - `ConnectionBar`, `BusMonitorBar` (`v2.0`), `SendComposer`, `StatusStrip`, unified title-bar `∨` global menu + window-scoped non-blocking `UpdateBanner` (`v2.3 M14`, [Spec 14](14-updates.md)), and process-wide `SettingsWindow` (`SettingsViewModel` bound via `ITabShellCoordinator`, including `SettingsSectionKind.About` for About & Updates).
  - Window-wide tab/window shortcuts (`Ctrl+T`, `Ctrl+Shift+T`, `Ctrl+Shift+N`, `Ctrl+W`, `Ctrl+Tab`, `Ctrl+Shift+Tab`) and active-tab shortcuts (`F5`, `Ctrl+K`, `Ctrl+L`, `Ctrl+F`, `Ctrl+P`, `Ctrl+E`, `Ctrl+1..9`, `Alt+W`), `Ctrl+,` (Settings toggle), and `F1` (keyboard shortcuts dialog).
- **Does NOT own**: Serial I/O, framing, codecs, `ReceiveViewport` internals ([Spec 08](08-ui-receive-viewport.md)), or `Waveform` internals ([Spec 09](09-waveform.md)).

---

## 2. Public App Contracts, Milestone Staging & DI Partition

### 2.1 v2.0 End-State Shell & Workspace Contracts (`M10` Complete)
> **Important Staging Note**: The C# listing below shows the **v2.0 end-state after `M7`–`M10` all land**. Because `M7.1`, `M8.2`, `M9.1`, and `M10.1` run in parallel, each milestone adds only its own members according to **§2.2 Milestone Contract Staging** so `M7` compiles cleanly before `IWaveformEngine`, `IBusMonitorSession`, or `IInteractiveSequenceRunner` exist.
>
> **M12.2 staging note**: Serial-to-network forwarding adds `NetworkForwardPanel` (`IToolPanel`, `Order = 60`) to the Serial Session `ToolShelf` only, plus `ISessionWorkspace.Forwarder` (`IPortForwarderEngine`) and the workspace forwarding start/stop methods. See [Spec 12](12-network-forwarding.md).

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
    string Id { get; }                // "quick-commands", "periodic-send", "line-signals", "auto-reply", "sequence-runner", "network-forward"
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
    byte BusChannelFilter = 0,        // Added in M9.2: 0 = All, 1 = Channel A only, 2 = Channel B only
    string FontFamily = "");          // Empty = default monospace fallback stack; never triggers re-projection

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

    // --- Added in M11 (MCP per-tab authorization) ---
    bool IsMcpEnabled { get; }               // PerTab scope: user-toggled badge; always metadata-visible in AllPorts
    string? McpAuthorizedDeviceFingerprint { get; } // Device the user granted; a different device requires re-authorization
    event EventHandler? McpAuthorizationChanged;
    void SetMcpEnabled(bool enabled);        // Revoking cancels in-flight MCP operations for this tab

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
    IInteractiveSequenceRunner InteractiveSequenceRunner { get; } // user-owned runner; never used by MCP (Spec 12 Z7)
    // M11: computed by the single RecomputeManualTxBlocked():
    //   userRunner.Mode != Idle || mcpRunner?.Mode != Idle || _mcpWriteActive != 0
    // Plain MCP serial_send does NOT set _mcpWriteActive (parity with manual send).
    bool IsManualTxBlocked { get; }
    event EventHandler<bool>? ManualTxBlockedChanged;

    // --- Added in M11 (MCP workspace arbitration; see Spec 12 §3.2 / ADR-0010) ---
    // Lock order: _mcpWriteLock (outer) -> _txGate (inner, released before any I/O await).
    // MCP never preempts user-owned automation; user actions (start sequence/periodic/quick group,
    // enable Auto-Reply) always win and cancel the active MCP operation on this tab.
    // expect/sequence calls use a lazily created, MCP-owned runner ("mcp-interactive-sequence"),
    // disposed on tab close; the user's runner and Sequence Runner panel are never touched.
    Task<AgentResult<SendOutcome>> SendFromMcpAsync(SendRequest request, CancellationToken ct = default);
    Task<AgentResult<SequenceStepResult>> SendAndExpectFromMcpAsync(SequenceStep step, CancellationToken ct = default);
    Task<AgentResult<SequenceRunCompletion>> RunSequenceFromMcpAsync(SequenceDefinition sequence, IProgress<InteractiveSequenceStatus>? progress = null, CancellationToken ct = default);
    Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionFromMcpAsync(McpConnectionRequest request, CancellationToken ct = default);
    Task<AgentResult<PinControlResult>> ControlLineFromMcpAsync(McpLineControlRequest request, CancellationToken ct = default); // Set | PulseReset | SendBreak
    Task<AgentResult<long>> AppendMcpNoteAsync(string text, CancellationToken ct = default); // Marker frame, Origin = Mcp; returns SequenceId
    bool IsReleasedForFlash { get; }   // keeps the port lease, suppresses auto-reconnect; blocks open/TX until reconnect
    bool IsMcpOperationActive { get; } // drives the MCP-specific lockout notice + "Stop AI operation" action

    event EventHandler<bool>? DemoModeChanged;
    event EventHandler<bool>? LoopbackFloodChanged;

    Task ConnectSelectedAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    Task ToggleLoopbackFloodAsync();
    Task StopLoopbackFloodAsync();
    Task PersistActiveProfileAsync(CancellationToken ct = default);

    // --- Added in M12.2 (Serial-to-Network Forwarding) ---
    IPortForwarderEngine Forwarder { get; }
    Task StartForwardingAsync(ForwardRule rule, CancellationToken ct = default);
    Task StartAllForwardingAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct = default);
    Task StopForwardingAsync(string? ruleId = null, CancellationToken ct = default);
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
| **`M12.2`** (+ Network Forwarding) | Adds `Forwarder` (`IPortForwarderEngine`) plus `StartForwardingAsync`, `StartAllForwardingAsync`, `StopForwardingAsync`; the engine is owned by the workspace and passed to `NetworkForwardViewModel` only through this facade | Adds `\|\| Forwarder.IsRunning` |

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
     - On `Disconnected`: `ReleaseAllForTab(TabId)` and clear `_leasedPort` / `_pendingReconnectLeasePort` **unless** the tab is in `ReleasedForFlash`; in that state the lease is retained until reconnect, manual user connect, or tab close (ADR-0011 §3 / Spec 12 §6.3).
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
| `F5`, `Ctrl+K/L/F/P/E`, `Ctrl+1..9`, `Alt+W`, `Alt+C` (`SendControlKeyMessage`), intra-tab composer/panel/banner messages | **Tab's Scoped `IMessenger`** | Strictly isolated to the target tab |
| `ZoomViewportMessage` / viewport font-size buttons | **Tab's Scoped `IMessenger` -> `IAppSettingsStore.Changed`** | Updates the target tab immediately, then debounces (200 ms) persistence to `AppSettings.ViewportFontSize` so sibling tabs stay in sync and the preference survives restarts |
| `Language`, `Theme` | **Root Singleton Events** | `ILocalizationService.LanguageChanged`, `IThemeService` -> all tabs & `SettingsWindow` |
| `MaxBufferedFrames`, `ViewportFontSize`, `ViewportFontFamily`, `EnterSends`, `AutoReconnect` | **`IAppSettingsStore.Changed` (Root Singleton Event)** | Updates apply live to all open tabs |
| `DefaultCenterLayout`, `DefaultWaveformSplitRatio`, `IsToolShelfOpen`, `ActiveToolPanelId` | **Seed-on-Tab-Creation ONLY (`AppSettings`)** | Changing layout or ToolShelf in Tab A updates Tab A's live state and saves `AppSettings` as the **default seed for future tabs / next launch** — `IAppSettingsStore.Changed` handlers **MUST NOT** overwrite `CenterLayout` or `IsToolShelfOpen` on other already-open tabs! |
| Open / Close `SettingsWindow` (`Ctrl+,`) | **`ISettingsWindowService` (Root Singleton)** | Direct method call (`Toggle()` / `ShowAppearance()` / `ShowAbout(triggerUpdateCheck)` / `CloseIfOpen()`) |
| Auto-Update state, progress & apply (`M14`) | **`IUpdateCoordinator` (`IAsyncDisposable`) + `IUpdateApplyHost` (Root Singletons)** | Non-capturing `150 ms` background throttle + single-slot `IUiDispatcher.TryEnqueueLowPriority` coalescing; all `StateChanged` transitions marshaled on UI thread to `MainWindow` global menu, DI-slotted `UpdateBanner`, and `AboutSettingsViewModel`; install dialogs hosted on invoking window's `XamlRoot` via `IDialogService.ShowContentDialogAsync(dialog, XamlRoot?)` ([Spec 14](14-updates.md)) |
| Developer Demo / 921600 Flood in `SettingsWindow` | **`ITabShellCoordinator.ActiveSerialWorkspace`** | Re-syncs on `ActiveTabChanged`; disabled when active tab is Bus Monitor |
| Shared Stores (`QuickCommands`, `AutoReplyRules`, `SendHistory`, `Sequences`, `DeviceProfiles`, `ForwardRules`) | **Root Singleton Store `.Changed` Events** | Edits in Tab 1 refresh Tab 2 immediately |
| Unhandled Exception Banner (`App.xaml.cs`) | **`ITabShellCoordinator.ActiveTabMessenger`** | Routes error banner to currently visible tab |

### 2.5 Mandatory Pre-Feature File-Size Refactor Rule (700-Line Ceiling)
- `ReceiveViewportViewModel.cs` (`1,086` lines) -> split into `.cs`, `.Framing.cs`, `.Search.cs`, and `.Selection.cs` in `M7.0`.
- `ConnectionBarViewModel.cs` (`698` lines) -> split into `.cs` and `.ConfigFlyout.cs` in `M7.0`.
- `PortSession.cs` (`1,226` lines) -> widen **both** `private readonly IRawFrameStore _frames;` field and `internal PortSession(..., IRawFrameStore frameStore, ...)` parameter in `M7.0`; add zero Bus Monitor business logic to `PortSession.cs`.

---

## 3. UI Block Specifications

### 3.1 `ConnectionBar` Block (Top of Serial Session Tab)
- **Port Picker ComboBox** (`Ctrl+K`):
  - Displays `COM5 · USB-SERIAL CH340` with subtle `VID:PID` secondary line in dropdown items, plus cross-tab *"In use in {OwnerTabTitle}"* badges from `IPortLeaseRegistry` (virtual `DEMO-*` ports never show in-use badges).
  - Shows clear empty state ("No serial ports detected — plug in a USB device") when no ports exist.
  - Selecting a port loads its saved `DeviceProfile` (if found by `DeviceIdentity.Fingerprint`) and updates `SerialConfig` + `DisplayOptions`.
  - Refresh button for manual fallback (though `CfgMgr32` hot-plug refreshes automatically).
- **Compact Config Pill (`115200 · 8N1`)**:
  - Click opens a `Flyout` containing:
    - Editable `ComboBox` for Baud Rate: recently used rates (top 5, persisted) first, then the standard presets from `BaudRateRules` (`110` … `4,000,000`), plus arbitrary custom integers within `110–4,000,000`. Inline validation message when out of range; invalid input blocks Open without interrupting typing.
    - Data bits (`5/6/7/8`), Parity (`None/Odd/Even/Mark/Space`), Stop bits (`1/1.5/2`), Flow control (`None/RTS-CTS/XON-XOFF`).
    - Initial DTR & RTS toggles labeled High/Low (clearly marked "Never toggled automatically on open").
    - Auto-reconnect toggle.
  - Disabled/read-only fields that cannot change mid-connection while `Connected` (or clearly labeled "Applies on next open" — v1.0 locks config while open for reliability).
- **Primary Action Button (`F5`)**:
  - `Disconnected` -> Accent primary button **"Open (F5)"**.
  - `Connected` -> Tinted/clear button **"Close (F5)"** (fast release for firmware flashing).
  - `Reconnecting` -> Amber spinning indicator **"Reconnecting (#N)… (Cancel)"** showing live retry attempt count.
- **Live State Capsule**: a compact LED + label sits beside the primary action and is **always visible** (`Connected · COM5` / `Connecting…` / `Reconnecting (#N)…` / `Disconnected`), so session state is single-sourced in the top strip; the LED uses `LedActiveBrush` / `ReconnectingStatusBrush` / `LedInactiveBrush` and the label truncates before the primary action or right controls are squeezed.
- **Right Controls**: Center Waveform Layout pill (`Log | Split | Plot`, `Alt+W`, added in `M8.3`; sits beside the state capsule in the same grid cell), ToolShelf toggle button, Settings gear button (Theme, Language, Font size, Enter-to-send behavior, Portable status, Demo/Loopback mode).

### 3.2 `SendComposer` Block (Bottom of Serial Session Tab Only)
- **Sequence Lockout (`M10.2`)**: Send is disabled with an inline status chip while `ISessionWorkspace.IsManualTxBlocked == true`.
- **Layout**: a **single-row command bar** (`~56` DIP tall including padding): format pills, input box, then the inline options cluster and `Send`. The composer never grows a second row; the input auto-grows from one line (`HeightInputLine` = 32) to at most two (`HeightInputMax` = 64) and scrolls internally beyond that.
- **Format Toggle**: `Text` | `HEX` | `MIX` segmented toggle pills.
- **Input Box (`Ctrl+E`)**:
  - Follows the configured viewport font family (`ViewportFontFamily`, defaulting to `MonospaceFontFamily`); supports `Enter` to send / `Shift+Enter` for newline (configurable in Settings).
  - In `Text` and `MIX` modes when a non-`None` line ending is active and no checksum is selected, an empty input may send a bare line ending (e.g. `\r` to wake an embedded shell prompt) with an accurate byte-count badge and without recording blank rows in Send History.
  - `Up` / `Down` cycles persisted Send History (`ISendHistoryStore`, up to 100 unpinned + unlimited pinned commands), restoring payload, format, and checksum while preserving the connected device's active line ending (`ISessionWorkspace.SendLineEnding`).
  - In `HEX` and `MIX` modes: live inline validation via `HexCodec.TryParse` / `MixedPayloadCodec.TryParse`; **never rewrite text in-place while typing in ways that jump the caret to the end** (`Serial-Studio #229`). Validation state renders as an **overlay chip inside the input's right edge** (non-hit-testable, with the input's right padding reserving room for it): subtle byte count (`6 B`) when valid, or a concise localized error chip (full text in its tooltip) when invalid, which disables Send without modal popups. The two states are mutually exclusive and share the same slot.
- **Inline Options Cluster** (same row, right of the input; icon-first with labels moved to tooltips so the row stays narrow):
  - Line Ending pill (`None`, `\n`, `\r`, `\r\n`) — defaults to `AppSettings.DefaultSendLineEnding` (`\r`), persisted per device in `DeviceProfile.SendLineEnding`, automatically muted/optional in HEX mode, and kept visible across all window widths so the active terminator is never hidden.
  - Checksum pill (`None`, `CRC16-Modbus`, `CRC16-CCITT`, `CRC32`, `CRC8`, `LRC8`, `Fletcher-16`, `Adler-32`, `XOR-8`, `Sum-8`) — shows appended byte preview tooltip.
  - Below `900` DIP, the Checksum pill collapses into a top-aligned **Send Options** flyout behind an ellipsis button so the input and Line Ending pill keep usable widths.
  - **Control Keys Flyout (`Alt+C` sends `Ctrl+C` / `0x03`)**: quiet icon button exposing `Ctrl+C (0x03)`, `Ctrl+D (0x04)`, `Ctrl+Z (0x1A)`, and `ESC (0x1B)` via `SendRawAsync` without altering the composer draft or polluting text history, gated by `IsConnected && !IsManualTxBlocked` and never overriding Windows clipboard `Ctrl+C`.
  - Searchable History Flyout with format badges, pin/unpin toggle, per-item delete, and clear-unpinned action.
  - Quick toggle pill for Periodic Send status (clicks jump to/open `PeriodicSendPanel`).
  - Quick-save button ("Save to Quick Commands") posting `SaveToQuickCommandMessage` via `WeakReferenceMessenger` (opens `QuickCommandsPanel` and prefills the add dialog with zero direct coupling).

### 3.3 `ToolShelf` & Lazy `IToolPanel` Plugins (Collapsible Right Drawer, Serial Session Tab Only)
- **Shared chrome**: every panel view is hosted in `Controls/ToolPanelChrome` and fills its `Header` / `Filter` / `Body` / `EmptyState` / `Footer` slots. Panels must not re-implement panel scaffolding, spacing, empty states, or footer dividers — that is what keeps the drawers visually identical.
- **Panels** (`SequenceRunnerPanel`, `Order = 50`, is added in v2.0 `M10.2` and follows the same chrome contract; see [Spec 11](11-sequence-runner.md)):
  1. **`QuickCommandsPanel` (`Order = 10`)**:
     - Slot layout: `Header` = group switcher dropdown with item counts + `+ Add` + `...` menu (Manage Groups, Import JSON / SSCOM `.ini`, Export Current Group, Export All); `Filter` = search box over a four-way segmented format filter (`All` / `TXT` / `HEX` / `MIX`); `Body` = virtualized 32 px row list supporting drag-and-drop reorder within a group; `EmptyState` = icon + hint + `Reset filters`; `Footer` = sequential group send bar (localized `Delay` label + `ms`, configurable delay, `Send Group (N)` / `Stop (i/N)` with active-item indicator), visible only while a single group is selected.
     - **Row layout (single 32 px line)**: drag grip (when reorderable) + Alias + format chip (`TXT`/`HEX`/`MIX`) + shortcut chip (`Ctrl+1..9`, when assigned) + monospace payload preview (truncated) + group tag chip (only in the All Groups view) + Send / `...` overflow revealed on hover or keyboard focus. The reveal is an opacity fade (`BoolToOpacityConverter`), never `Visibility`, so the row never reflows and the buttons stay reachable from the keyboard. Tapping a row loads it into the composer; the `...` overflow and the right-click menu keep edit/duplicate/move/delete. Checksum and line-ending details live in the row's full-details tooltip and the edit dialog rather than competing badges; the active sequential item keeps its left `signal-tx` bar.
     - `...` / right-click context menu: `Load into Composer`, `Edit`, `Duplicate`, `Move to Group`, `Delete`.
     - Clicking "Load into Composer" posts `PopulateSendComposerMessage` via `WeakReferenceMessenger` (no direct coupling to `SendComposer`), restoring payload, format, and checksum while preserving the connected device's active `ISessionWorkspace.SendLineEnding`.
     - Dedicated `ManageGroupsDialog` for creating, inline renaming, setting default sequence delay, reordering, and deleting groups (with choice to move commands to Default or delete them).
  2. **`PeriodicSendPanel` (`Order = 20`)**:
     - Payload input (or button "Use current Send Composer text"), format/line-ending/checksum, interval (`ms`, min 10 ms), optional repeat limit, Start/Stop toggle, live sent counter.
  3. **`LineSignalsPanel` (`Order = 30`)**:
     - Interactive DTR / RTS switches (enabled when `Connected`; RTS disabled with tooltip if `FlowControl == RtsCts`) + **Send Break** action button (250 ms pulse).
     - Live LED indicators for `CTS`, `DSR`, `CD`, `RI` updated from `IPortSession.PinChanged`.
     - Helpful inline tip if connected to a USB CDC device with `DTR = false` and `RxBytes == 0`.
  4. **`AutoReplyPanel` (`Order = 40`, v1.1)**:
     - Master **Arm** toggle card with live `ARMED` / `DISARMED` indicator badge (auto-disarms on disconnect, defaults OFF on every launch) and throttled Sent / Suppressed / Last counters.
     - Collapsible **Dry-run tester** (`Text`/`HEX`/`MIX` sample input) previewing matched enabled rules and exact wire + checksum bytes via `AutoReplyMatcher.EvaluateDryRun` with zero hardware side effects; overflow menu provides JSON rule Import/Export and Counter Reset.
     - Drag-reorderable rule cards with inline enable checkbox, match-mode and reply-format (`TXT`/`HEX`/`MIX`) badges, metadata summary (delay/cooldown/max/EOL/checksum), double-tap edit, and overflow actions (Edit, Duplicate, Move Up/Down, Delete).
     - `AutoReplyRuleEditDialog` adapts inputs by mode/format, renders live byte-count and checksum preview, and validates via `AutoReplyMatcher.Validate` with localized position-aware errors.

### 3.4 `StatusStrip` Block (Footer; Bus Monitor tabs show CH-A / CH-B activity LEDs and omit the `.bin` recorder)
- Left: subtle **TX / RX Activity LEDs** (brief 150 ms pulse on traffic, updated on throttled UI timer). Session state lives only in the ConnectionBar capsule (single source); the strip carries rates, counters, recording, export, and portable badge + inline non-blocking error banner trigger (`InfoBar` above viewport on errors like `PortBusy`).
- Center: `RX 12.4 KB/s` · `TX 240 B/s` · `2,431 frames` + Reset Counters button. Session byte totals (`RX total 12.4 MB · TX total 240 B`) live in the traffic text's tooltip so the strip still fits the 720 DIP minimum window (DESIGN.md anatomy shows rates + frame count only).
- Right: Active **Streaming Record** toggle pill (`● REC 4.2 MB` with click-to-stop, or `Record` button to pick file & format) + `Export` button + subtle `Portable` badge when `IStoragePaths.IsPortableMode == true`.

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
| **Port busy on Open** | Show non-blocking dismissible `InfoBar` with localized `Error_PortBusy` message and retry button; never crash or open blocking MessageBox loops. |
| **User closes window while connected or recording** | `MainWindow.Closed` asynchronously stops `PeriodicSender`, flushes/closes `IFileRecorder`, disconnects `IPortSession`, saves `AppSettings` (including multi-monitor-clamped `MainWindowBounds`) + active `DeviceProfile`, and disposes `IPortDiscoveryService`. |
| **Saved window bounds point to a disconnected monitor** | `MainWindow` resolves the nearest active `DisplayArea.WorkArea` and clamps width, height, and `(X, Y)` before `MoveAndResize` (ignoring minimized `-32000` coordinates). |
| **Selected COM port is unplugged while `Disconnected`** | Port list updates cleanly; ComboBox clears selection or selects next available port without crashing. |
| **Invalid custom baud rate typed in Flyout** (e.g., `"abc"` or `"-1"`) | Inline validation message inside Flyout; prevents applying invalid value. |
| **Narrow window (`720 px`) with ToolShelf open** | ToolShelf switches to a resizable 240–520 DIP overlay, opening at `clamp(width - 440, 240, 320)`, and keeps at least a 120 DIP scrim strip exposed (190 DIP at the 720 DIP minimum width); the scrim closes the drawer on click. |

---

## 5. Acceptance Criteria

- `BuildServiceProvider(ValidateScopes = true, ValidateOnBuild = true)` succeeds in `DEBUG`.
- Zero `WeakReferenceMessenger.Default` usages in tab-scoped `Blocks/**` (excluding `Settings`), `Panels/**`, and `WorkbenchHost*` (`ArchitectureGuardTests`).
- Full parity across `en-US` and `zh-CN` in both Light and Dark themes.
