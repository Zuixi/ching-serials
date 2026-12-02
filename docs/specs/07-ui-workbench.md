# Spec 07: WinUI 3 Workbench Shell & UI Blocks (`ChingSerials.App`)

- **Owned Directories**: `src/ChingSerials.App/Shell/`, `Blocks/ConnectionBar/`, `Blocks/SendComposer/`, `Blocks/StatusStrip/`, `Panels/`, `Services/`
- **Related Standards**: [WinUI 3 & UX Standards](../standards/winui3-and-ux.md), [Localization](../standards/localization.md), [ADR-0001](../adr/0001-winui3-unpackaged.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - `MainWindow` & `WorkbenchHost` (thin WinUI 3 layout shell hosting 4 fixed blocks + 1 collapsible `ToolShelf`).
  - `ISessionWorkspace` (shared App-level facade exposing active `IPortSession`, active `IFileRecorder`, `IPeriodicSender`, and reactive `DisplayOptions` so UI blocks never reference each other directly).
  - `IToolPanel` plugin registry (lazy-loaded panels: `QuickCommandsPanel`, `PeriodicSendPanel`, `LineSignalsPanel`, `AutoReplyPanel`).
  - `ConnectionBar`, `SendComposer`, `StatusStrip`, and App `Settings` window (`Ctrl+,`).
  - Window-wide keyboard shortcuts (`F5`, `Ctrl+K`, `Ctrl+L`, `Ctrl+F`, `Ctrl+P`, `Ctrl+E`, `Ctrl+,`, `Ctrl+1..9`).
- **Does NOT own**: Serial I/O, framing, codecs, or `ReceiveViewport` internals (see [Spec 08](08-ui-receive-viewport.md)).

---

## 2. Public App Contracts

```csharp
namespace ChingSerials.App.Shell;

public interface IToolPanel
{
    string Id { get; }                // "quick-commands", "periodic-send", "line-signals", "auto-reply"
    string TitleResourceKey { get; }  // e.g. "Panel_QuickCommands"
    string Glyph { get; }             // Segoe Fluent Icons glyph
    int Order { get; }
    UIElement CreateView();           // Lazy-created on first open!
}

public sealed record DisplayOptions(
    ReceiveViewMode ViewMode = ReceiveViewMode.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    bool ShowTimestamps = true,
    bool ParseAnsiColors = true,
    bool ShowTxFrames = true,
    double FontSize = 13.0);

public interface ISessionWorkspace : IAsyncDisposable
{
    IPortSession Session { get; }
    IFileRecorder Recorder { get; }
    IPeriodicSender PeriodicSender { get; }
    IQuickCommandSequenceRunner SequenceRunner { get; }
    IAutoReplyEngine AutoReply { get; }
    DisplayOptions DisplayOptions { get; }
    PortDescriptor? SelectedPort { get; set; }
    SerialConfig PendingConfig { get; set; }
    bool EnterSends { get; set; }
    bool IsDemoMode { get; set; }
    bool IsLoopbackFloodRunning { get; }

    event EventHandler<DisplayOptions>? DisplayOptionsChanged;
    event EventHandler<bool>? DemoModeChanged;
    event EventHandler<bool>? LoopbackFloodChanged;

    void UpdateDisplayOptions(Func<DisplayOptions, DisplayOptions> updater);
    Task ConnectSelectedAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    Task ToggleLoopbackFloodAsync();
    Task StopLoopbackFloodAsync();
    Task PersistActiveProfileAsync(CancellationToken ct = default);
}

public interface IUiDispatcher
{
    bool HasThreadAccess { get; }
    void Enqueue(Action action);
    Task EnqueueAsync(Func<Task> action);
}
```

---

## 3. UI Block Specifications

### 3.1 `ConnectionBar` Block (Top)
- **Port Picker ComboBox** (`Ctrl+K`):
  - Displays `COM5 · USB-SERIAL CH340` with subtle `VID:PID` secondary line in dropdown items.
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
- **Right Controls**: ToolShelf toggle button, Settings gear button (Theme, Language, Font size, Enter-to-send behavior, Portable status, Demo/Loopback mode).

### 3.2 `SendComposer` Block (Bottom)
- **Layout**: a **single-row command bar** (`~56` DIP tall including padding): format pills, input box, then the inline options cluster and `Send`. The composer never grows a second row; the input auto-grows from one line (`HeightInputLine` = 32) to at most two (`HeightInputMax` = 64) and scrolls internally beyond that.
- **Format Toggle**: `Text` | `HEX` | `MIX` segmented toggle pills.
- **Input Box (`Ctrl+E`)**:
  - Monospace font; supports `Enter` to send / `Shift+Enter` for newline (configurable in Settings).
  - `Up` / `Down` cycles persisted Send History (`ISendHistoryStore`, up to 100 unpinned + unlimited pinned commands), restoring format, line ending, and checksum.
  - In `HEX` and `MIX` modes: live inline validation via `HexCodec.TryParse` / `MixedPayloadCodec.TryParse`; **never rewrite text in-place while typing in ways that jump the caret to the end** (`Serial-Studio #229`). Validation state renders as an **overlay chip inside the input's right edge** (non-hit-testable, with the input's right padding reserving room for it): subtle byte count (`6 B`) when valid, or a concise localized error chip (full text in its tooltip) when invalid, which disables Send without modal popups. The two states are mutually exclusive and share the same slot.
- **Inline Options Cluster** (same row, right of the input; icon-first with labels moved to tooltips so the row stays narrow):
  - Line Ending pill (`None`, `\n`, `\r`, `\r\n`) — automatically muted/optional in HEX mode.
  - Checksum pill (`None`, `CRC16-Modbus`, `CRC16-CCITT`, `CRC32`, `CRC8`, `LRC8`, `Fletcher-16`, `Adler-32`, `XOR-8`, `Sum-8`) — shows appended byte preview tooltip.
  - Below `900` DIP, both pills collapse into a top-aligned **Send Options** flyout behind an ellipsis button so the input keeps a usable width.
  - Searchable History Flyout with format badges, pin/unpin toggle, per-item delete, and clear-unpinned action.
  - Quick toggle pill for Periodic Send status (clicks jump to/open `PeriodicSendPanel`).
  - Quick-save button ("Save to Quick Commands") posting `SaveToQuickCommandMessage` via `WeakReferenceMessenger` (opens `QuickCommandsPanel` and prefills the add dialog with zero direct coupling).

### 3.3 `ToolShelf` & Lazy `IToolPanel` Plugins (Collapsible Right Drawer)
- **Shared chrome**: every panel view is hosted in `Controls/ToolPanelChrome` and fills its `Header` / `Filter` / `Body` / `EmptyState` / `Footer` slots. Panels must not re-implement panel scaffolding, spacing, empty states, or footer dividers — that is what keeps the drawers visually identical.
- **v1.0 Panels**:
  1. **`QuickCommandsPanel` (`Order = 10`)**:
     - Slot layout: `Header` = group switcher dropdown with item counts + `+ Add` + `...` menu (Manage Groups, Import JSON / SSCOM `.ini`, Export Current Group, Export All); `Filter` = search box over a four-way segmented format filter (`All` / `TXT` / `HEX` / `MIX`); `Body` = virtualized 32 px row list supporting drag-and-drop reorder within a group; `EmptyState` = icon + hint + `Reset filters`; `Footer` = sequential group send bar (localized `Delay` label + `ms`, configurable delay, `Send Group (N)` / `Stop (i/N)` with active-item indicator), visible only while a single group is selected.
     - **Row layout (single 32 px line)**: drag grip (when reorderable) + Alias + format chip (`TXT`/`HEX`/`MIX`) + shortcut chip (`Ctrl+1..9`, when assigned) + monospace payload preview (truncated) + group tag chip (only in the All Groups view) + Send / `...` overflow revealed on hover or keyboard focus. The reveal is an opacity fade (`BoolToOpacityConverter`), never `Visibility`, so the row never reflows and the buttons stay reachable from the keyboard. Tapping a row loads it into the composer; the `...` overflow and the right-click menu keep edit/duplicate/move/delete. Checksum and line-ending details live in the row's full-details tooltip and the edit dialog rather than competing badges; the active sequential item keeps its left `signal-tx` bar.
     - `...` / right-click context menu: `Load into Composer`, `Edit`, `Duplicate`, `Move to Group`, `Delete`.
     - Clicking "Load into Composer" posts `PopulateSendComposerMessage` via `WeakReferenceMessenger` (no direct coupling to `SendComposer`).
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

### 3.4 `StatusStrip` Block (Footer)
- Left: subtle **TX / RX Activity LEDs** (brief 150 ms pulse on traffic, updated on throttled UI timer). Session state lives only in the ConnectionBar capsule (single source); the strip carries rates, counters, recording, export, and portable badge + inline non-blocking error banner trigger (`InfoBar` above viewport on errors like `PortBusy`).
- Center: `RX 12.4 KB/s` · `TX 240 B/s` · `2,431 frames` + Reset Counters button. Session byte totals (`RX total 12.4 MB · TX total 240 B`) live in the traffic text's tooltip so the strip still fits the 720 DIP minimum window (DESIGN.md anatomy shows rates + frame count only).
- Right: Active **Streaming Record** toggle pill (`● REC 4.2 MB` with click-to-stop, or `Record` button to pick file & format) + `Export` button + subtle `Portable` badge when `IStoragePaths.IsPortableMode == true`.

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Port busy on Open** | Show non-blocking dismissible `InfoBar` with localized `Error_PortBusy` message and retry button; never crash or open blocking MessageBox loops. |
| **User closes window while connected or recording** | `MainWindow.Closed` asynchronously stops `PeriodicSender`, flushes/closes `IFileRecorder`, disconnects `IPortSession`, saves `AppSettings` (including multi-monitor-clamped `MainWindowBounds`) + active `DeviceProfile`, and disposes `IPortDiscoveryService`. |
| **Saved window bounds point to a disconnected monitor** | `MainWindow` resolves the nearest active `DisplayArea.WorkArea` and clamps width, height, and `(X, Y)` before `MoveAndResize` (ignoring minimized `-32000` coordinates). |
| **Selected COM port is unplugged while `Disconnected`** | Port list updates cleanly; ComboBox clears selection or selects next available port without crashing. |
| **Invalid custom baud rate typed in Flyout** (e.g., `"abc"` or `"-1"`) | Inline validation message inside Flyout; prevents applying invalid value. |
| **Narrow window (`720 px`) with ToolShelf open** | ToolShelf switches to a resizable 240–520 DIP overlay, opening at `clamp(width - 440, 240, 320)`, and keeps at least a 120 DIP scrim strip exposed (190 DIP at the 720 DIP minimum width); the scrim closes the drawer on click. |

---

## 5. Threading & Performance Budget

- Window activates BEFORE `IPortDiscoveryService.StartWatching()` and `LoadAsync()` finish so first paint stays `< 600 ms`.
- `StatusStrip` throughput counters refresh on a lightweight `500 ms` UI timer (not per packet!).
- Zero `IToolPanel` views created until user expands `ToolShelf`.

---

## 6. Acceptance Criteria

- Launching the app shows a clean 4-region window with `ToolShelf` collapsed by default.
- Pressing `F5` connects/disconnects smoothly; `Ctrl+K`, `Ctrl+L`, `Ctrl+F`, `Ctrl+P`, `Ctrl+E` all route accurately.
- `QuickCommandsPanel`, `PeriodicSendPanel`, and `LineSignalsPanel` have zero compile-time references to `SendComposer` or `ReceiveViewport`.
- Full parity across `en-US` and `zh-CN` in both Light and Dark themes.
