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
   - Respect custom title bar (`ExtendsContentIntoTitleBar = true`) with proper drag region and caption buttons, or clean standard title bar if layout is tighter.
4. **Typography**:
   - UI chrome: `Segoe UI Variable` (WinUI default).
   - Receive viewport, Hex input, timestamps, byte counters: **Monospace font** (`Cascadia Mono`, fallback `Consolas`), with `Ctrl + MouseWheel` / `Ctrl + (+/-)` zoom (10pt–24pt) and `Ctrl + 0` reset.
5. **Semantic Color Tokens** (defined in `App/Styles/ThemeTokens.xaml` for both Light & Dark):
   - `RxBadgeBrush` (cool teal/blue), `TxBadgeBrush` (amber/orange), `MarkerBadgeBrush` (neutral subtle gray), `ErrorStatusBrush` (semantic red), `ConnectedStatusBrush` (semantic green), `ReconnectingStatusBrush` (semantic gold).

---

## 2. XAML Engineering Standards

- **Prefer `{x:Bind}` over `{Binding}`** everywhere for compile-time validation and zero reflection overhead (especially inside `ItemsRepeater` item templates!).
- **Avoid heavy visual trees in list items**: Each row in `ReceiveViewport` must use a minimal layout container (`Grid` with fixed columns, no nested `Border` + `StackPanel` + `DropShadow` stacks).
- **Lazy creation for `IToolPanel`**: Panels must NOT be instantiated in XAML during `MainWindow` construction. Call `IToolPanel.CreateView()` only on first selection.
- **Responsive layout**: Minimum window size `720 × 480` DIPs. At narrow widths (`< 900` DIPs), secondary toolbar labels collapse to icon-only with `ToolTipService.ToolTip`, and `ToolShelf` overlays or auto-collapses cleanly.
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
| `Ctrl+=` / `Ctrl+-` / `Ctrl+0` | Zoom viewport font in / out / reset | Receive Viewport |
| `Ctrl+T` | Open new Serial Session tab (v2.0 `M7`) | Window-wide |
| `Ctrl+Shift+T` | Open new Passive Bus Monitor tab (v2.0 `M9`) | Window-wide |
| `Ctrl+W` | Close active tab (prompts if recording or automation active, v2.0 `M7`) | Window-wide |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Switch to next / previous tab (v2.0 `M7`) | Window-wide |
| `Alt+W` | Cycle center waveform layout (`LogOnly` -> `Split` -> `PlotOnly`, v2.0 `M8`) | Active Tab |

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
- **F1** (and the new-tab dropdown) opens a localized keyboard-shortcuts dialog (``Shortcuts_Body``: one ``key<TAB>description`` row per line). Any new accelerator MUST be added to that list in both locales.
- UI fire-and-forget calls MUST use ``Task.Forget()`` (``ChingSerials.App.TaskExtensions``) instead of ``_ = task`` so faults are traced, never unobserved.
