# WinUI 3 & UX Design Standards

> Design bar: Native Windows 11 craftsmanship (Windows Terminal / DevToys grade) with **Progressive Disclosure** — effortless for a 10-second check, deep enough for 8-hour hardware bring-up.

---

## 1. Visual Language & Progressive Disclosure Rules

1. **<= 3-Step Golden Path & Zero-Save Friction**:
   - Primary user journey MUST stay **<= 3 steps**: Plug in device -> Pick port (`COM5 · CH340 (USB-SERIAL)`) -> Click Open (`115200 · 8N1` default, zero forced config).
   - **Zero explicit "Save" button**: Settings and per-device profiles persist automatically on change/close and restore on next open.
   - **Actionable, human-readable errors**: Never show raw `"Failed to open port"`. Explain the likely cause and next action (e.g., *"Port COM5 is in use by another app (such as Arduino IDE or a flasher). Close it and retry."*).
   - **Helpful empty state**: When no COM ports are detected, show clear guidance (*"Plug in a USB serial device — it will appear automatically"*) plus an optional hardware-free **Demo / Loopback** mode (`--demo` or menu toggle) for instant exploration and UI throughput testing.
2. **90% Rule (Default Cleanliness)**:
   - On launch, the main window exposes only four visual regions: `ConnectionBar` (top), `ReceiveViewport` (center), `SendComposer` (bottom), and `StatusStrip` (footer).
   - Low-frequency serial parameters (data bits, parity, stop bits, flow control, initial DTR/RTS) are **collapsed into a single clickable pill** (`115200 · 8N1`) that opens a `Flyout`. Never place 5–6 permanent ComboBoxes on the main toolbar.
   - The right-hand `ToolShelf` drawer defaults to **collapsed** on first launch (and restores the user's last state thereafter).
3. **Native Windows 11 Surface**:
   - Use **Mica** (`MicaBackdrop`) on Windows 11 with automatic graceful fallback to solid theme brush on Windows 10 (1809+).
   - Support **System / Light / Dark** themes via WinUI ThemeResources (`ApplicationPageBackgroundThemeBrush`, `CardBackgroundFillColorDefaultBrush`, `TextFillColorPrimaryBrush`). Never hardcode `#FFFFFF` or `#000000` in XAML.
   - Use the **title-bar integrated `TabView`** (`ExtendsContentIntoTitleBar = true`, [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md)) with dynamic `AppWindowTitleBar.SetDragRectangles` and Mica on the window frame only so native caption buttons, snap layouts, tabs, and the unified `∨` application menu ([ADR-0014](../adr/0014-auto-update-and-global-menu.md)) stay crisp and never compete with `ConnectionBar` (see [DESIGN.md](../../DESIGN.md)).
4. **Typography**:
   - UI chrome: `Segoe UI Variable` (WinUI default).
   - Receive viewport, Hex input, timestamps, byte counters: **Monospace font** (`Cascadia Mono`, fallback `Consolas`), with `Ctrl + MouseWheel` / `Ctrl + (+/-)` zoom (10pt–24pt) and `Ctrl + 0` reset.
5. **Semantic Color Tokens** (defined in `App/Styles/ThemeTokens.xaml` for both Light & Dark):
   - `RxBadgeBrush` (cool teal/blue), `TxBadgeBrush` (amber/orange), `MarkerBadgeBrush` (neutral subtle gray), `ErrorStatusBrush` (semantic red), `ConnectedStatusBrush` (semantic green), `ReconnectingStatusBrush` (semantic gold).
6. **Design Tokens & Shared Control Styles** (mandatory — this is what keeps Blocks and Panels visually aligned):
   - `App/Styles/DesignTokens.xaml` owns the spacing scale (`Space1..Space8`), type scale (`FontMicro` 10 / `FontCaption` 11 / `FontBody` 12 / `FontSubhead` 13 / `FontTitle` 14), icon sizes (`IconSizeChip` / `IconSizeToolbar` / `IconSizeEmptyState` / `IconSizeHero`), control metrics (`HeightRow` 22 / `HeightCardAction` 24 / `HeightCompactControl` 28 / `HeightToolbar` 32 / `HeightInputLine` 32 / `HeightInputMax` 64), corner radii, and padding presets.
   - `App/Styles/ControlStyles.xaml` owns the shared control styles: `ToolbarStripStyle`, `ToolbarIconButtonStyle`, `ToolbarIconToggleButtonStyle`, `ToolbarPillToggleStyle`, `ToolbarPillButtonStyle`, `ToolbarAccentButtonStyle`, `SegmentedToggleStyle`, `SegmentedChipToggleStyle`, `ChipBorderStyle`, `ChipTextStyle`, `CardBorderStyle`, `CardTitleStyle`, `CardPayloadStyle`, `CardActionButtonStyle`, `CardOverflowButtonStyle`, `PanelListItemStyle`, `FooterBarStyle`, `EmptyState*Style`, `FloatingPillButtonStyle`, `InlineLabelStyle`. Segmented toggles fill the checked segment with `SurfaceToggleOnBrush`, never the accent.
   - **Never hardcode a numeric `FontSize` in `Blocks/**`, `Panels/**`, `Shell/**`, or `Controls/**` XAML** — reference a token. Enforced by `UiStyleGuardTests.AppXaml_FontSizes_ComeFromDesignTokens`.
   - New UI adds a token or a shared style instead of inventing a one-off value; if two Blocks need the same rhythm, that rhythm belongs in the token layer.

---

## 2. XAML Engineering Standards

- **Prefer `{x:Bind}` over `{Binding}`** everywhere for compile-time validation and zero reflection overhead (especially inside `ItemsRepeater` item templates!).
- **Localize with `res:Res.Key`, never `x:Uid`** — `x:Uid` is resolved once at load and cannot hot-swap, so runtime language switching would leave XAML strings in the startup language. See [ADR-0006](../adr/0006-live-localization-via-res-key.md) and [localization.md](localization.md). Enforced by `UiStyleGuardTests.AppXaml_UsesResKeyInsteadOfXamlUid`.
- **Tool panels use the shared chrome**: every `IToolPanel` view MUST be hosted in `Controls/ToolPanelChrome` and fill the `Header` / `Filter` / `Body` / `EmptyState` / `Footer` slots instead of re-inventing panel scaffolding (all four v1.1 drawers — Quick Commands, Periodic Send, Line Signals, Auto Reply — are hosted; `QuickCommandsView` is the reference implementation). Slot visibility is driven by `IsEmpty` / `IsFooterVisible` and by whether a slot was supplied.
- **Never hardcode numeric `Padding` / `Spacing` / `CornerRadius` in `Panels/**` XAML** — reference a spacing/radius/padding token so shelf drawers share one rhythm. Enforced by `UiStyleGuardTests.PanelsXaml_SpacingComesFromDesignTokens`.
- **Log-style scrolling is intent-driven**: viewport auto-follow lives in `Controls/AutoScrollController`, which derives `Following` / `Anchored` / `Frozen` from user intent (offset decrease that is not caused by content growth or layout shrink), never from raw distance-to-bottom geometry. Blocks must not re-implement sticky scrolling.
- **Avoid heavy visual trees in list items**: Each row in `ReceiveViewport` must use a minimal layout container (`Grid` with fixed columns, no nested `Border` + `StackPanel` + `DropShadow` stacks).
- **Row information hierarchy**: dense shelf lists (Quick Commands) render one 32 px row per item with at most two inline chips (primary = format, secondary = shortcut or group) and hover-revealed actions. Remaining metadata (checksum, line ending, full payload) belongs in the row tooltip and the edit dialog, not in competing badges. Cards group secondary settings and reference content only - never dense lists.
- **Hover-revealed actions fade, they never collapse**: row actions that appear on hover or keyboard focus (Quick Commands send + overflow, the viewport's per-row copy button) bind `Opacity` through `Controls/BoolToOpacityConverter`. `Visibility=Collapsed` would drop the button out of the tab order — no keyboard path — and reflow the row on every hover. Hover and focus are tracked as separate flags (`IsHovered` / `IsActionFocused`) so losing focus never clears a row the pointer is still inside. Enforced by `UiStyleGuardTests.AppXaml_HoverRevealedRowActionsStayFocusable`.
- **The data plane stays opaque**: `Blocks/**` XAML must not reach for `AcrylicBackgroundFillColor` or `MicaBackdrop`; translucency belongs to true overlays (flyouts, menus, combobox popups, dialogs) only. Enforced by `UiStyleGuardTests.BlocksXaml_DataPlaneStaysOpaque`.
- **No orphan design tokens**: every `CornerRadius` token declared in `DesignTokens.xaml` must have at least one consumer, so the shape table in `DESIGN.md` stays honest. Enforced by `UiStyleGuardTests.DesignTokens_RadiusTokensAreConsumed`.
- **Lazy creation for `IToolPanel`**: Panels must NOT be instantiated in XAML during `MainWindow` construction. Call `IToolPanel.CreateView()` only on first selection.
- **Responsive layout**: Minimum window size `720 × 480` DIPs. At narrow widths (`< 900` DIPs), secondary toolbar labels collapse to icon-only with `ToolTipService.ToolTip`, and `ToolShelf` overlays or auto-collapses cleanly.
- **Compact composer**: `SendComposer` is a single-row command bar (format pills, auto-growing input capped at two lines, icon-first options cluster, Send). Validation state and byte count render as an overlay chip inside the input so the composer never grows a second row.
- **High DPI**: Never hardcode pixel bitmaps; use `FontIcon` (Segoe Fluent Icons) or vector `PathIcon`.

---

## 3. Keyboard-First Shortcuts (Mandatory v1.0 Map)

Every high-frequency embedded debugging workflow must work without leaving the keyboard:

| Shortcut | Action | Scope |
|---|---|---|
| `F5` | Toggle Connect / Disconnect (quick port release for firmware flashing) | Active Tab |
| `Ctrl+K` | Focus Port Picker dropdown | Active Tab |
| `Ctrl+L` | Clear Receive Viewport (does not stop active file recording) | Active Tab |
| `Ctrl+F` | Open & focus Receive Search/Filter bar (`Esc` closes & clears focus) | Active Tab |
| `Ctrl+P` | Toggle Pause/Resume auto-scroll | Active Tab |
| `Ctrl+E` | Focus Send Composer input | Active Tab |
| `Enter` | Send current payload (configurable: `Enter` sends, `Shift+Enter` inserts newline; or swapped in settings) | Send Composer |
| `Up` / `Down` | Cycle Send History (when single-line or at first/last line) | Send Composer |
| `Ctrl+1..9` | Trigger Quick Command #1–#9 (when enabled) | Active Tab |
| `Ctrl+,` | Open / toggle Settings window | Window-wide |
| `Ctrl+=` / `Ctrl+-` / `Ctrl+0` | Zoom viewport font in / out / reset | Receive Viewport |
| `Alt+C` | Send `Ctrl+C` (`0x03`) interrupt control byte | Active Serial Tab |
| `Ctrl+T` | Open new Serial Session tab (v2.0 `M7`) | Window-wide |
| `Ctrl+Shift+T` | Open new Passive Bus Monitor tab (v2.0 `M9`) | Window-wide |
| `Ctrl+Shift+N` | Open new Ching Serials window (multi-instance, v2.3 `M14`) | Window-wide |
| `Ctrl+W` | Close active tab (prompts if recording or automation active, v2.0 `M7`) | Window-wide |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Switch to next / previous tab (v2.0 `M7`) | Window-wide |
| `Alt+W` | Cycle center waveform layout (`LogOnly` -> `Split` -> `PlotOnly`, v2.0 `M8`) | Active Tab |
| `F1` | Open Keyboard Shortcuts dialog | Window-wide |

---

## 4. Cold-Startup Performance Budget

- **Target**: First interactive window paint `< 600 ms` on a warm OS cache, `< 1200 ms` cold.
- **Startup rules**:
  1. Do NOT run port enumeration synchronously on the UI thread before `Window.Activate()`. Activate the window first, then kick off async `IPortDiscoveryService.StartAsync()` and restore the last profile.
  2. Do NOT eagerly instantiate `IToolPanel` views or `SerialPortStream` before needed.
  3. Keep `App.xaml` merged dictionaries lean; avoid loading large third-party control libraries for trivial icons or cards.

---

## 5. Deployment & Packaging Rules (WinUI 3 Unpackaged)

Every build of `ChingSerials.App.csproj` MUST preserve these three properties together:

```xml
<WindowsPackageType>None</WindowsPackageType>
<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>
<EnableMsixTooling>true</EnableMsixTooling>
```

- **Do NOT enable `PublishSingleFile=true`** — unsupported/broken with WinUI 3 native WinRT/MRT `.pri`/`.xbf` assets.
- **Target RID**: `win-x64` for v1.0.
- Verify `dotnet publish src/ChingSerials.App -c Release -r win-x64 --self-contained` produces a runnable `ChingSerials.App.exe` that launches cleanly on a machine without .NET 11 or Windows App Runtime installed.

## 6. First-Run Affordances

- The receive-viewport empty state MUST offer a one-click **Try Demo** button (serial tabs) that enables the built-in loopback port and connects; Bus Monitor tabs show the wiring hint and the existing **Demo Bus** button.
- **F1** (and the title-bar `∨` application menu) opens a localized keyboard-shortcuts dialog (``Shortcuts_Body``: one ``key<TAB>description`` row per line). Any new accelerator (including `Ctrl+,` and `Ctrl+Shift+N`) MUST be listed in `Shortcuts_Body` in both locales.
- UI fire-and-forget calls MUST use ``Task.Forget()`` (``ChingSerials.App.TaskExtensions``) instead of ``_ = task`` so faults are traced, never unobserved.
