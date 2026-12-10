---
version: "1.0"
name: Ching Serials
description: >
  Design language for Ching Serials, a Windows serial-port bench instrument built
  with WinUI 3. It defines an instrument-grade Fluent interface: opaque data
  surfaces, a single fixed green accent reserved for primary actions and live
  connection state, and monospaced, contrast-checked rendering of every byte that
  crosses the wire.
themes:
  dark: # Reference theme (WinUI ResourceDictionary x:Key="Default")
    primary: "#6CCB5F"
    primary-hover: "#7ED172"
    primary-pressed: "#56A24C"
    on-primary: "#000000"
    surface-data: "#1C1C1C"
    surface-low: "#272727"
    surface-chrome: "#2B2B2B"
    surface-control: "#2D2D2D"
    surface-selected: "#292929"
    surface-hover: "#323232"
    surface-toggle-on: "#343434"
    surface-chip: "#373737"
    surface-disabled: "#434343"
    on-surface: "#FFFFFF"
    on-surface-secondary: "#CBCBCB"
    on-surface-tertiary: "#949494"
    outline-divider: "#393939"
    outline-card: "#272727"
    signal-rx: "#38BDF8"
    signal-tx: "#FB923C"
    signal-marker: "#94A3B8"
    signal-error: "#FF99A4"
    signal-caution: "#FCE100"
    led-active: "#4ADE80"
    led-inactive: "#3F3F46"
    recording: "#F87171"
    search-highlight: "#362311"
    on-search-highlight: "#FFFFFF"
  light: # First-class parity theme (WinUI ResourceDictionary x:Key="Light")
    primary: "#0F7B0F"
    primary-hover: "#0C6B0C"
    primary-pressed: "#0A5C0A"
    on-primary: "#FFFFFF"
    surface-data: "#F9FAFB"
    surface-low: "#F5F5F5"
    surface-chrome: "#FBFBFB"
    surface-control: "#FBFBFB"
    surface-selected: "#F0F1F2"
    surface-hover: "#F6F6F6"
    surface-toggle-on: "#ECECEC"
    surface-chip: "#F2F2F2"
    surface-disabled: "#BFBFBF"
    on-surface: "#1A1A1B"
    on-surface-secondary: "#5F5F5F"
    on-surface-tertiary: "#6E6E70"
    outline-divider: "#E7E7E7"
    outline-card: "#ECECEC"
    signal-rx: "#0E7490"
    signal-tx: "#C2410C"
    signal-marker: "#5C6C82"
    signal-error: "#C42B1C"
    signal-caution: "#9D5D00"
    led-active: "#15803D"
    led-inactive: "#CBD5E1"
    recording: "#C81E1E"
    search-highlight: "#FEF08A"
    on-search-highlight: "#1A1A1B"
typography:
  chrome-micro:
    xamlKey: FontMicro
    fontFamily: Segoe UI Variable Text
    fontSize: 10
    fontWeight: 600
    lineHeight: 1.2
  chrome-caption:
    xamlKey: FontCaption
    fontFamily: Segoe UI Variable Text
    fontSize: 11
    fontWeight: 400
    lineHeight: 1.27
  chrome-body:
    xamlKey: FontBody
    fontFamily: Segoe UI Variable Text
    fontSize: 12
    fontWeight: 400
    lineHeight: 1.33
  chrome-subhead:
    xamlKey: FontSubhead
    fontFamily: Segoe UI Variable Text
    fontSize: 13
    fontWeight: 600
    lineHeight: 1.23
  chrome-title:
    xamlKey: FontTitle
    fontFamily: Segoe UI Variable Text
    fontSize: 14
    fontWeight: 600
    lineHeight: 1.29
  page-subtitle:
    xamlKey: SubtitleTextBlockStyle
    fontFamily: Segoe UI Variable Text
    fontSize: 20
    fontWeight: 600
    lineHeight: 1.2
  page-title:
    xamlKey: TitleTextBlockStyle
    fontFamily: Segoe UI Variable Text
    fontSize: 28
    fontWeight: 600
    lineHeight: 1.14
  data:
    xamlKey: MonospaceFontFamily
    fontFamily: Cascadia Mono, Consolas, Courier New
    fontSize: 13 # Default viewport size; zoomable 10..24 DIP
    fontWeight: 400
    lineHeight: 1.38
  data-small:
    xamlKey: FontCaption
    fontFamily: Cascadia Mono, Consolas, Courier New
    fontSize: 11
    fontWeight: 400
    lineHeight: 1.27
rounded:
  none: 0       # RadiusNone
  chip: 3       # RadiusChip
  control: 4    # RadiusControl
  card: 6       # RadiusCard
  flyout: 8     # System OverlayCornerRadius (not re-declared)
  floating: 16  # RadiusFloating (full circle on 32 DIP controls)
spacing:
  space-1: 2    # Space1
  space-2: 4    # Space2
  space-3: 6    # Space3
  space-4: 8    # Space4
  space-5: 10   # Space5
  space-6: 12   # Space6
  space-7: 14   # Space7
  space-8: 16   # Space8
metrics:
  row: 22             # HeightRow
  card-action: 24     # HeightCardAction
  compact-control: 28 # HeightCompactControl
  toolbar: 32         # HeightToolbar
  input-line: 32      # HeightInputLine
  input-max: 64       # HeightInputMax
  shelf-row: 32       # MinHeight for dense shelf list rows
  shelf-default: 320
  shelf-docked-min: 240
  shelf-docked-max: 560
  shelf-overlay-min: 240
  shelf-overlay-max: 520
  responsive-breakpoint: 900
  window-default: "1080x700"
  window-min: "720x480"
components: # Theme-agnostic semantic bindings (resolve via active theme dictionary)
  button-primary:
    xamlStyle: ToolbarAccentButtonStyle / AccentButtonStyle
    backgroundColor: "{theme.primary}"
    hoverColor: "{theme.primary-hover}"
    pressedColor: "{theme.primary-pressed}"
    disabledColor: "{theme.surface-disabled}"
    textColor: "{theme.on-primary}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: "{metrics.compact-control}"
  button-secondary:
    xamlStyle: ToolbarPillButtonStyle / DefaultButtonStyle
    backgroundColor: "{theme.surface-control}"
    textColor: "{theme.on-surface}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: "{metrics.compact-control}"
  button-icon:
    xamlStyle: ToolbarIconButtonStyle
    rounded: "{rounded.control}"
    size: "{metrics.compact-control}"
  segmented-toggle:
    xamlStyle: SegmentedToggleStyle
    checkedBackground: "{theme.surface-toggle-on}"
    hoverBackground: "{theme.surface-hover}"
    textColor: "{theme.on-surface}"
    uncheckedTextColor: "{theme.on-surface-secondary}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: "{metrics.compact-control}"
  frame-row:
    backgroundColor: "{theme.surface-data}"
    selectedBackground: "{theme.surface-selected}"
    hoverBackground: "{theme.surface-hover}"
    searchMatchBackground: "{theme.search-highlight}"
    textColor: "{theme.on-surface}"
    typography: "{typography.data}"
    minHeight: "{metrics.row}"
  direction-badge:
    rxColor: "{theme.signal-rx}"
    txColor: "{theme.signal-tx}"
    markerColor: "{theme.signal-marker}"
    typography: "{typography.data}"
    minColumnWidth: 34
  chip:
    xamlStyle: ChipBorderStyle / ChipTextStyle
    backgroundColor: "{theme.surface-chip}"
    textColor: "{theme.on-surface-secondary}"
    typography: "{typography.chrome-micro}"
    rounded: "{rounded.chip}"
    padding: "4,1"
  card:
    xamlStyle: CardBorderStyle
    backgroundColor: "{theme.surface-chrome}"
    borderColor: "{theme.outline-card}"
    textColor: "{theme.on-surface}"
    rounded: "{rounded.card}"
  jump-to-bottom:
    xamlStyle: FloatingPillButtonStyle
    backgroundColor: "{theme.primary}"
    textColor: "{theme.on-primary}"
    rounded: "{rounded.floating}"
    size: 32
  toolbar-strip:
    xamlStyle: ToolbarStripStyle
    backgroundColor: "{theme.surface-low}"
    borderColor: "{theme.outline-divider}"
    rounded: "{rounded.none}"
  tool-shelf:
    backgroundColor: "{theme.surface-low}"
    borderColor: "{theme.outline-divider}"
    width: "{metrics.shelf-default}"
  status-strip:
    backgroundColor: "{theme.surface-low}"
    borderColor: "{theme.outline-divider}"
    textColor: "{theme.on-surface-secondary}"
    typography: "{typography.chrome-caption}"
---

# Ching Serials Design Language

## Overview

Ching Serials is a bench instrument for serial ports, not a dashboard. Someone uses it
with a board on the desk, a cable in one hand and a protocol note in the other. The
window has to answer three questions in the order they are asked:

1. **Is it connected?** — port, line settings, and link health, always visible.
2. **What is flowing?** — the received stream, dense, aligned, and searchable.
3. **What do I send?** — one single-row composer, one send action, history one keystroke away.

Everything in the interface serves those three questions. Anything that does not serve
them is decoration and is removed.

### Personality

**Instrument-grade Fluent.** Native Windows 11 material and typography arranged with
the discipline of a logic analyzer: flat opaque surfaces, 1 px hairline dividers, tight
data rows, and a single status capsule that owns live connection state. The reference
look is Windows Terminal plus the reliability cues of a hardware front panel — not a
consumer dashboard, not a web console, not a chatbot.

### Principles

1. **State is the loudest element.** Connection state outranks every feature on screen
   and is single-sourced in the ConnectionBar capsule.
2. **The data area is a surface, not a card.** Received bytes sit on the flattest,
   most opaque region of the window. Nothing floats over it except selection, search
   highlights, and the bottom-right jump-to-latest circle when scrolled away from the tail.
3. **The accent means "act" or "live".** Fixed green marks primary actions and live
   navigation/link indicators. It never marks decoration, headings, toggles, or a second
   action in the same region.
4. **Information is never carried by color alone.** Every signal color is paired with a
   badge, glyph, text label, or fixed column position.
5. **Density with rhythm.** Data rows sit on a 22 DIP rhythm; interactive shelf rows sit
   on 32 DIP. Dense does not mean cramped.
6. **No invention at the edges.** New UI reuses a token in `DesignTokens.xaml` /
   `ThemeTokens.xaml` and a shared style in `ControlStyles.xaml` before adding a new value.

### Platform contract

- WinUI 3 / Windows App SDK 1.7 (unpackaged, self-contained), title-bar integrated
  `TabView` (`ExtendsContentIntoTitleBar = true`, [ADR-0008](docs/adr/0008-multi-tab-per-session-di-scope.md))
  with dynamic drag rectangles and unified `∨` application menu ([ADR-0014](docs/adr/0014-auto-update-and-global-menu.md)),
  Mica backdrop on the window frame only.
- Follows the Windows theme by default; Dark and Light are both first-class. **Dark is
  the reference theme** (`Default` dictionary): bench work happens in long sessions, and
  the data surface must stay quieter than the chrome.
- Values defined here are the source of truth for *visual values*; interaction,
  keyboard, and XAML engineering rules live in
  [docs/standards/winui3-and-ux.md](docs/standards/winui3-and-ux.md), and block behavior
  lives in [Spec 07](docs/specs/07-ui-workbench.md) and
  [Spec 08](docs/specs/08-ui-receive-viewport.md). Where documents disagree, this file
  wins on color, type, radius, and spacing; the standards and specs win on behavior and
  architecture.

### Deliberately absent

This system has no gradients, no drop shadows inside the client area, no translucent
acrylic/Mica over the data plane, no illustration or mascot artwork, no user-selectable
accent hue, and no comfortable/compact density toggle. If a proposal needs one of these,
the proposal changes — not the tokens.

---

## Colors

### Structure

Color comes from three groups, in ascending order of visual loudness:

| Group | Tokens | Job |
| --- | --- | --- |
| Surfaces | `surface-*` | Separate the data plane, tool chrome, and interactive controls. |
| Text | `on-surface*`, `on-primary` | Three levels of reading emphasis, plus text on filled accent. |
| Signals | `signal-*`, `led-*`, `recording`, `search-*`, ANSI 16 | Direction, markers, faults, live capture, search hits, and terminal SGR spans. |

Surfaces are flat and opaque by design. The plane steps are deliberately close (≈2%
luminance in dark, ≈1% in light): separation is felt rather than shouted. The data
surface is the darkest plane in Dark theme and the coolest-recessed plane in Light
theme so the byte stream reads as recessed behind chrome.

| Token | Dark (`Default`) | Light (`Light`) | WinUI XAML Resource Key | Role / Contrast Floor |
| --- | --- | --- | --- | --- |
| `surface-data` | `#1C1C1C` | `#F9FAFB` | `WorkbenchSurfaceBrush` | Base plane for the receive viewport. |
| `surface-low` | `#272727` | `#F5F5F5` | `CardBackgroundFillColorSecondaryBrush` | Toolbar strip, search strip, shelf body, status strip. |
| `surface-chrome` | `#2B2B2B` | `#FBFBFB` | `CardBackgroundFillColorDefaultBrush` | ConnectionBar, SendComposer, cards, shelf header, flyouts. |
| `surface-control` | `#2D2D2D` | `#FBFBFB` | `ControlFillColorDefaultBrush` | Inputs, secondary buttons, dropdowns. |
| `surface-selected` | `#292929` | `#F0F1F2` | `SelectedRowBackgroundBrush` | Selected frame row in viewport. |
| `surface-hover` | `#323232` | `#F6F6F6` | `SurfaceHoverBrush` | Pointer hover on rows and segmented toggles. |
| `surface-toggle-on` | `#343434` | `#ECECEC` | `SurfaceToggleOnBrush` | Checked fill for segmented and icon toggles (never accent). |
| `surface-chip` | `#373737` | `#F2F2F2` | `SubtleFillColorSecondaryBrush` | Metadata chips, state capsule, trimmed-view pill. |
| `surface-disabled` | `#434343` | `#BFBFBF` | `ControlFillColorDisabledBrush` | Disabled filled action. |
| `on-surface` | `#FFFFFF` | `#1A1A1B` | `TextFillColorPrimaryBrush` | Primary text (13.8:1 / 15.4:1 min). |
| `on-surface-secondary` | `#CBCBCB` | `#5F5F5F` | `TextFillColorSecondaryBrush` | Secondary labels, timestamps, counters (8.5:1 / 5.7:1 min). |
| `on-surface-tertiary` | `#949494` | `#6E6E70` | `TextFillColorTertiaryBrush` / `DisconnectedStatusBrush` | 4.5:1 dark; 4.7:1–5.0:1 light (clears WCAG AA). |
| `outline-divider` | `#393939` | `#E7E7E7` | `DividerStrokeColorDefaultBrush` | 1 px hairline between chrome regions. |
| `outline-card` | `#272727` | `#ECECEC` | `CardStrokeColorDefaultBrush` | 1 px card outline. |

### The fixed accent

The accent is **green**, and it does not follow the operating-system accent color. The
reason is state legibility, not branding: on a bench tool whose primary question is "is
the link up", the hue that means "go" must stay constant across machines and screenshots.

- **Dark (`Default`)**: rest `#6CCB5F`, hover `#7ED172`, pressed `#56A24C`, text `#000000` (10.35:1).
- **Light (`Light`)**: rest `#0F7B0F`, hover `#0C6B0C`, pressed `#0A5C0A`, text `#FFFFFF` (5.44:1).

Pinned in `src/ChingSerials.App/Styles/ThemeTokens.xaml` (`Default` and `Light` theme
dictionaries) by overriding:

```text
AccentFillColorDefaultBrush         -> primary (rest)
AccentFillColorSecondaryBrush       -> primary-hover
AccentFillColorTertiaryBrush        -> primary-pressed
AccentTextFillColorPrimaryBrush     -> primary
TextOnAccentFillColorPrimaryBrush   -> on-primary
TextOnAccentFillColorSecondaryBrush -> on-primary
```

> **WinUI & High Contrast note:** Controls that read `SystemAccentColor*` directly (such
> as native `TextBox` selection highlights or `ToggleSwitch` tracks) keep system behavior
> unless explicitly templated. Windows High Contrast mode is supported via the
> `HighContrast` dictionary in `Styles/ThemeTokens.xaml`, which maps all custom surface,
> accent, and signal brushes to `SystemColor*` resources (guarded by
> `UiStyleGuardTests.ThemeTokens_DefinesHighContrastDictionary`).

### Accent budget

Enforced by `UiStyleGuardTests.AppXaml_AccentUsageStaysWithinBudget`:

- At most **one** filled-primary element per region:
  - `ConnectionBar`: Open button while disconnected (`1`; demotes to secondary `DefaultButtonStyle` when connected/connecting/reconnecting)
  - `SendComposer`: Send button (`1`)
  - `ReceiveViewport`: Jump-to-latest circle (`1`, visible only when scrolled up)
  - `WorkbenchHost`: Active ToolShelf tab 2 px indicator rule (`1`)
  - `Settings`: Active left-nav 3 px vertical indicator pill (`1`)
  - Dialogs (`ManageGroupsDialog`, etc.): at most one primary button (`1`)
- The `ToolShelf` body itself has **zero** filled primary buttons.
- Never use the accent as a background wash, hover tint, row selection fill, or checked
  toggle fill (guarded by `UiStyleGuardTests.AppXaml_ToggleButtonsUseQuietCheckedStyle`).

### Signals

| Token | Dark (`Default`) | Light (`Light`) | WinUI XAML Resource Key | Meaning |
| --- | --- | --- | --- | --- |
| `signal-rx` | `#38BDF8` | `#0E7490` | `RxBadgeBrush` | Received direction (badge, 2 px left selection rule, RX LED). |
| `signal-tx` | `#FB923C` | `#C2410C` | `TxBadgeBrush` | Transmitted direction (badge, 2 px left rule, TX LED, active sequence bar). |
| `signal-marker` | `#94A3B8` | `#5C6C82` | `MarkerBadgeBrush` | Protocol markers and system notes (`SYS`). |
| `signal-error` | `#FF99A4` | `#C42B1C` | `ErrorStatusBrush` | Errors, failed writes, regex/hex validation errors. |
| `signal-caution` | `#FCE100` | `#9D5D00` | `ReconnectingStatusBrush` | Connecting, reconnecting, buffer warning, unverified state. |
| `recording` | `#F87171` | `#C81E1E` | `RecordingBrush` | Active file capture (distinct from error: it is a live mode). |
| `led-active` | `#4ADE80` | `#15803D` | `LedActiveBrush` | Link lamp on (connected). |
| `led-inactive` | `#3F3F46` | `#CBD5E1` | `LedInactiveBrush` | Link lamp off (always paired with text state). |
| `search-highlight` | `#362311` | `#FEF08A` | `SearchMatchHighlightBrush` | Search match row fill painted behind glyphs. |
| `on-search-highlight` | `#FFFFFF` | `#1A1A1B` | `TextFillColorPrimaryBrush` | Text over a search match. |

Measured text contrast of every signal token against the data and chrome surfaces clears
**5.0:1–12.9:1 in Dark** and **4.6:1–5.5:1 in Light**. Any new signal color must clear
4.5:1 for text and 3.0:1 for non-text marks in both themes.

### ANSI 16-color stream palette

Owned by `src/ChingSerials.App/Blocks/ReceiveViewport/AnsiTextBlockBehavior.cs` and
resolved live on `ActualThemeChanged`. Standard terminal white/yellow are intentionally
darkened in Light theme so embedded device logs remain legible on `#F9FAFB`:

| ANSI SGR Color | Dark (`#1C1C1C`) | Light (`#F9FAFB`) |
| --- | --- | --- |
| Black / BrightBlack | `#52525B` / `#A1A1AA` | `#0F172A` / `#64748B` |
| Red / BrightRed | `#F87171` / `#FCA5A5` | `#B91C1C` / `#DC2626` |
| Green / BrightGreen | `#4ADE80` / `#86EFAC` | `#15803D` / `#16A34A` |
| Yellow / BrightYellow | `#FACC15` / `#FEF08A` | `#A16207` / `#CA8A04` |
| Blue / BrightBlue | `#60A5FA` / `#93C5FD` | `#1D4ED8` / `#2563EB` |
| Magenta / BrightMagenta | `#E879F9` / `#F0ABFC` | `#A21CAF` / `#C026D3` |
| Cyan / BrightCyan | `#22D3EE` / `#67E8F9` | `#0E7490` / `#0891B2` |
| White / BrightWhite | `#E5E7EB` / `#FFFFFF` | `#475569` / `#334155` |

---

## Typography

Two families, one job each:

- **Segoe UI Variable Text** (WinUI default; falls back to `Microsoft YaHei UI` for `zh-CN`) — all chrome: labels, buttons, status, settings.
- **Cascadia Mono** (`MonospaceFontFamily`: `Cascadia Mono, Consolas, Courier New` by default; user-selectable via Settings -> Appearance with automatic fallback to `Cascadia Mono, Consolas, Courier New`) — every byte, timestamp, hex/mixed payload, config summary (`115200 · 8N1`), and live traffic counter.

The split is absolute: if a character could travel on the wire or measure wire traffic,
it is monospace; if it is UI copy written for a human, it is Segoe UI Variable.

| Role | XAML Token / Style | Size / Weight | Use |
| --- | --- | --- | --- |
| `chrome-micro` | `FontMicro` | 10 / 600 | Terse ASCII chips (`TXT`, `HEX`, `MIX`, `Ctrl+1`, `6 B`), compact metadata badges. |
| `chrome-caption` | `FontCaption` | 11 / 400 | State capsule, helper text, muted chips. |
| `chrome-body` | `FontBody` | 12 / 400 | Default UI copy: buttons, segmented toggles, inputs, labels, traffic readout. |
| `chrome-subhead` | `FontSubhead` | 13 / 600 | Shelf panel titles, empty-state titles, section subheads. |
| `chrome-title` | `FontTitle` | 14 / 600 | Dialog titles, primary section headers. |
| `page-subtitle` | `SubtitleTextBlockStyle` | 20 / 600 | Viewport empty-state headline. |
| `page-title` | `TitleTextBlockStyle` | 28 / 600 | Settings window page heading. |
| `data` | `MonospaceFontFamily` | 13 / 400 (zoom 10–24 DIP) | Receive viewport payload rows (`Ctrl+Wheel` / `Ctrl+=` / `Ctrl+-` / `Ctrl+0`). |
| `data-small` | `MonospaceFontFamily` + `FontCaption` | 11 / 400 | Compact payload previews in shelf rows. |

### Rules

- **No numeric `FontSize` literals in XAML.** All sizes come from `DesignTokens.xaml`;
  enforced by `UiStyleGuardTests.AppXaml_FontSizes_ComeFromDesignTokens`.
- **Wrapping policy (aligned with [Spec 08](docs/specs/08-ui-receive-viewport.md)):**
  - `Text` mode wraps prose payloads (`TextWrapping="Wrap"`).
  - `HEX` and `HEX+ASCII` keep fixed-width byte columns (`TextWrapping="NoWrap"`) with
    horizontal scrolling so columns never shift as frames arrive.
- Hex renders uppercase pairs separated by one space (`0A FF 3C`); `HEX+ASCII` uses
  fixed 16-byte rows (`0000: 48 65 ... | He...`).
- Never use bold for app chrome emphasis inside the byte stream; ANSI SGR bold maps to
  `SemiBold` only in `Text` mode when ANSI parsing is enabled.
- **CJK (`zh-CN`) readability:** Reserve `FontMicro` (10 DIP) for short ASCII tokens
  (format chips, shortcuts, byte counts). Interactive Chinese labels and descriptions
  must use at least `FontCaption` (11 DIP) or `FontBody` (12 DIP), and never apply
  positive `letterSpacing` or uppercase casing to localized strings.

---

## Layout

### Window anatomy

```text
┌─────────────────────────────────────────────────────────────────────────┐
│ title-bar TabView  [● COM5 ×][+][∨]                        [─][□][×]   │
├─────────────────────────────────────────────────────────────────────────┤
│ ConnectionBar  [Port ▼][↻][115200 · 8N1 ▼][Open] (● State)       [▤][⚙] │
├─────────────────────────────────────────────────────┬───────────────────┤
│ Receive Toolbar [Text|HEX|HEX+ASCII][UTF-8][Auto] … │ ToolShelf (lazy   │
│ (optional Search & Filter strip — toolbar plane)    │  IToolPanel tabs) │
│ (optional InfoBar — error / garbled-data hint)      │                   │
│                                                     │ [QC][Per][Sig][AR]│
│ Data Viewport (opaque surface-data, 22 DIP rows,    │ ToolPanelChrome   │
│  auto timestamp + 34 DIP dir + payload + copy)      │  Header / Filter  │
│                                        [↓] (if up)  │  Body / Footer    │
├─────────────────────────────────────────────────────┴───────────────────┤
│ SendComposer  [Text|HEX|MIX][ Input     (6 B) ][EOL][CRC][⏱][⟳][★][Send]│
├─────────────────────────────────────────────────────────────────────────┤
│ StatusStrip   ●RX ●TX   RX 12.4 KB/s · TX 0 B/s · 2,431 frames [↺]  [Rec][Exp]│
└─────────────────────────────────────────────────────────────────────────┘
```

The vertical order is fixed: Connection above Data; Data above Composer; Counters at the
bottom; `ToolShelf` docked on the right (collapsed by default on first launch).

### Spacing scale

Declared in `src/ChingSerials.App/Styles/DesignTokens.xaml` (`Panels/**` numeric literal
guard enforced by `UiStyleGuardTests.PanelsXaml_SpacingComesFromDesignTokens`):

| Token | XAML Key | Value (DIP) | Use |
| --- | --- | --- | --- |
| `space-1` | `Space1` | 2 | Segmented button gap, chip baseline offset. |
| `space-2` | `Space2` | 4 | Icon-to-label gap, toolbar item gap, filter stack gap. |
| `space-3` | `Space3` | 6 | Compact control inner gap, composer column spacing. |
| `space-4` | `Space4` | 8 | Standard group gap, panel root padding, viewport column gap. |
| `space-5` | `Space5` | 10 | Jump-to-latest inset (`MarginJumpControl`), card block inset. |
| `space-6` | `Space6` | 12 | Major chrome horizontal padding, status strip column spacing. |
| `space-7` | `Space7` | 14 | Section rhythm. |
| `space-8` | `Space8` | 16 | Settings page margins. |

### Metrics

| Metric | XAML Token | Value (DIP) |
| --- | --- | --- |
| Frame row baseline | `HeightRow` | 22 (padding `6 × 1`, column gap `8`) |
| Timestamp column | — | Auto width, mono, `TextFillColorSecondaryBrush` |
| Direction column | — | Min 34 (scales with viewport font), text-only signal badge |
| Card / row action button | `HeightCardAction` | 24 (also `SegmentedChipToggleStyle`) |
| Compact control | `HeightCompactControl` | 28 (toolbar buttons, toggles, search box) |
| Standard input / toolbar | `HeightInputLine` / `HeightToolbar` | 32 |
| Composer input | `HeightInputLine`..`HeightInputMax` | 32–64 (auto-grows to 2 lines, then scrolls) |
| Dense shelf row (Quick Commands) | `HeightInputLine` | 32 min height |
| ToolShelf width (docked) | — | 320 default, resizable 240–560 (clamped to keep viewport wide) |
| ToolShelf width (overlay `< 900`) | — | Opens at `clamp(width - 440, 240, 320)`, resizable 240–520; scrim keeps `>= 120` DIP exposed |
| Window default | — | 1080 × 700 |
| Window minimum | — | 720 × 480 |

### Responsive behavior

Aligned with `WorkbenchHost.xaml.cs`, `SendComposerView.xaml`, and [Spec 07](docs/specs/07-ui-workbench.md):

- **`< 900 DIP` width:**
  - `ToolShelf` switches from docked split to a right-edge overlay (opens at
    `clamp(width - 440, 240, 320)`, resizable `240–520` DIP, `8,0,0,8` corner radius)
    with a click-to-dismiss scrim (`SmokeFillColorDefaultBrush`) that keeps at least a
    `120` DIP strip exposed (`190` DIP at the `720` DIP minimum width). The `>= 440` DIP
    viewport guarantee applies to docked mode only.
  - `SendComposer` collapses inline Line Ending and Checksum dropdowns into a top-aligned
    **Send Options** flyout behind an ellipsis button (`ComposerOptionsButton`), keeping
    the payload input wide and single-row.
- **Down to `720 DIP` minimum width:**
  - `ConnectionBar` stays one line: Port Picker (`180–300` DIP) and the Live State
    Capsule (`MaxWidth 230`) ellipsize before squeezing the primary Open/Close button or
    right controls.
  - `StatusStrip` shows live rates + frame count only (cumulative byte totals live in its
    tooltip).
- The data viewport always retains priority; chrome yields first and never scrolls
  horizontally (except the ToolShelf tab strip if many panels exist).

---

## Elevation & Depth

There are no drop shadows inside the client area. Depth is communicated by three
mechanisms only:

1. **Plane value** — `surface-data` < `surface-low` < `surface-chrome` < `surface-control`.
   Adjacent planes stay quiet; do not add shadows or heavy borders to exaggerate them.
2. **Hairlines** — `DividerStrokeColorDefaultBrush` (1 px) separates ConnectionBar,
   Receive Toolbar, Search Strip, ToolShelf, SendComposer, and StatusStrip.
3. **Card outlines** — `CardStrokeColorDefaultBrush` (1 px) frames secondary cards inside
   panels (`CardBorderStyle`).

True overlays (flyouts, menus, combobox popups, dialogs, and the narrow-mode ToolShelf
overlay) are the only elevated layers, using WinUI's system `OverlayCornerRadius` (8 DIP)
and elevation. `MicaBackdrop` belongs to the window frame only and never appears behind
`Blocks/**` data planes (enforced by `UiStyleGuardTests.BlocksXaml_DataPlaneStaysOpaque`).

The floating jump-to-latest button is a flat 32 DIP accent circle pinned at
`MarginJumpControl` (`0,0,10,10`) inside the bottom-right corner of the viewport,
disappearing entirely while `AutoScrollController` is `Following`.

---

## Shapes

Every `CornerRadius` token declared in `DesignTokens.xaml` must have at least one active
consumer (enforced by `UiStyleGuardTests.DesignTokens_RadiusTokensAreConsumed`):

| Radius | XAML Token | Applied to |
| --- | --- | --- |
| `0` | `RadiusNone` | Data viewport, search match & row selection layers, toolbar/status strips, docked shelf. |
| `3` | `RadiusChip` | Metadata chips (`ChipBorderStyle`), byte-count & validation overlay chips, active tab backing. |
| `4` | `RadiusControl` | Buttons, segmented toggles, inputs, dense shelf row hover surface. |
| `6` | `RadiusCard` | Secondary setting/rule cards (`CardBorderStyle`). |
| `8` | *(system `OverlayCornerRadius`)* | Flyouts, menus, dialogs, and left edge of narrow-mode overlay shelf (`8,0,0,8`). |
| `16` | `RadiusFloating` | Floating jump-to-latest circle (`FloatingPillButtonStyle` on 32 DIP button). |

Rules:
- The data viewport is square (`RadiusNone`). Rounding it weakens the wire-instrument
  metaphor.
- Circles are reserved for status/traffic LEDs and the 32 DIP jump-to-latest control.
- Borders are 1 px theme resources, except the 2 px left directional selection/execution
  rule and the 2 px active shelf-tab indicator rule.

---

## Components

### Connection bar

Single-line top strip (`ConnectionBarView.xaml`, [Spec 07 §3.1](docs/specs/07-ui-workbench.md#31-connectionbar-block-top)):

- **Left to right:** Port Picker `DropDownButton` (`Ctrl+K`, `COM5 · USB-SERIAL CH340`,
  `VID:PID` secondary line in dropdown), Refresh icon button, Compact Config Pill
  (`115200 · 8N1` mono + chevron opening config Flyout), Open/Close action button (`F5`,
  filled `AccentButtonStyle` for `Open` when disconnected, demoted to secondary
  `DefaultButtonStyle` for `Close` / `Connecting…` / `Reconnecting (#N)…`), left-aligned
  **Live State Capsule** right beside the action button, ToolShelf toggle, Settings button
  (`Ctrl+,`).
- **Live State Capsule** is the single source of session connection state across the
  entire window: a 7–9 DIP LED (`LedActiveBrush` / `ReconnectingStatusBrush` /
  `LedInactiveBrush`) paired with status text (`Connected · COM5`, `Connecting…`,
  `Reconnecting (#N)…`, `Disconnected`). The LED never appears without text.
- Reconnecting uses `ReconnectingStatusBrush` (`signal-caution`) plus a compact
  `ProgressRing` on the primary button — never `ErrorStatusBrush`.
- Config Flyout holds editable Baud Rate (top-5 recent + standard presets + custom
  `110–4,000,000` with inline validation), Data Bits, Parity, Stop Bits, Flow Control,
  explicit Initial DTR/RTS switches (never toggled implicitly), and Auto-Reconnect.
  Port-level fields disable while connected with an inline locked hint.

### Toolbar strip

Two toolbar-plane rows owned by `ReceiveViewportView.xaml` ([Spec 08 §1](docs/specs/08-ui-receive-viewport.md#1-scope--non-goals)):

- **Receive Toolbar:** `surface-low` with 1 px bottom hairline.
  - Left: segmented view-mode switcher (`Text | HEX | HEX+ASCII`) using
    `SegmentedToggleStyle` (checked segment fills `SurfaceToggleOnBrush` + primary text,
    never accent), Encoding dropdown (`UTF-8 | GBK | GB18030 | ASCII`), Framing Mode
    button + Flyout (`Auto` / `Timeout` / `Delimiter` / `Immediate`).
  - Center: subtle Trimmed-View pill when `EvictedFrameCount > 0`.
  - Right: 28 DIP icon controls (`IconSizeToolbar` = 13 DIP) for Timestamps, Show TX,
    ANSI Colors, Pause Auto-Scroll (`Ctrl+P`), Search (`Ctrl+F`), Copy Visible, and Clear
    (`Ctrl+L`). Icon toggles use `ToolbarIconToggleButtonStyle` (quiet `SurfaceToggleOnBrush`
    checked fill); Pause Auto-Scroll switches between Pause (`\uE769`, flat resting button)
    while live and Play/Resume (`\uE768`, `ReconnectingStatusBrush` border +
    `CautionToggleOnForegroundBrush` glyph) while paused, with state-specific
    tooltip/accessible labels. Every icon button carries a localized tooltip and accessible
    name (enforced by `UiStyleGuardTests.AppXaml_ButtonsCarryAccessibleNames`).
- **Search & Filter Strip (`Ctrl+F`):** Renders on the toolbar plane directly beneath
  the Receive Toolbar — **never floats over received bytes**. Contains query `TextBox`
  with inline regex error outline/icon, Case / Regex / Filter segmented toggles, mono
  match counter, and Previous / Next / Close icon buttons.

### Data viewport

Opaque `WorkbenchSurfaceBrush` (`ReceiveViewportView.xaml`, [Spec 08](docs/specs/08-ui-receive-viewport.md)):

- Each frame renders in a minimal virtualized `ItemsRepeater` row where Timestamp,
  Direction (`RX` / `TX` / `SYS` in `RxBadgeBrush` / `TxBadgeBrush` / `MarkerBadgeBrush`,
  `SemiBold`), and Payload all inherit `FramesScrollView.FontSize` and
  `FramesScrollView.FontFamily` directly so font size and family changes scale all three
  columns together in `O(1)` without re-projecting frames:
  `Timestamp` (auto, `TextFillColorSecondaryBrush`) →
  `Direction` (min 34 DIP column, text-only signal badge) →
  `Payload` (`AnsiTextBlockBehavior` fast-path with zero `Run` allocations when no
  ANSI spans exist; strips single trailing `\r\n`/`\n`/`\r` in `Text` mode to hold the
  22 DIP single-line rhythm; wraps in `Text`, `NoWrap` + horizontal scroll in `HEX` / `HEX+ASCII`) →
  per-row Copy icon button.
- **Hover/focus-revealed Copy button** fades via `Opacity` (`BoolToOpacityConverter`),
  never `Visibility=Collapsed`, preserving keyboard tab order and preventing row reflow
  (enforced by `UiStyleGuardTests.AppXaml_HoverRevealedRowActionsStayFocusable`).
- **Hover guide:** Pointer hover paints a full-width `SurfaceHoverBrush` layer
  (`RadiusNone`) behind the row to aid horizontal scanning across timestamp, badge, and
  payload without shifting text.
- **Selection:** `SelectedRowBackgroundBrush` fills the row (`RadiusNone`) with a 2 px
  left directional rule (`x = 0`) colored by `RxBadgeBrush`, `TxBadgeBrush`, or
  `MarkerBadgeBrush`.
- **Search matches:** `SearchMatchHighlightBrush` paints under matching rows (`RadiusNone`).
- **Auto-scroll:** Owned by `Controls/AutoScrollController` (`Following` / `Anchored` /
  `Frozen`). When `Anchored` or `Frozen`, the 32 DIP accent jump-to-latest circle
  appears at bottom-right (`MarginJumpControl`) with unread count in its tooltip and
  accessible name.
- No table headers, sort affordances, column borders, or frame-arrival animations.

### Send composer

Single-row bottom command bar (`SendComposerView.xaml`, [Spec 07 §3.2](docs/specs/07-ui-workbench.md#32-sendcomposer-block-bottom)):

- **Left to right:** `Text | HEX | MIX` segmented toggles (`SegmentedToggleStyle`) →
  monospace input (`HeightInputLine` 32 to `HeightInputMax` 64, wraps up to 2 lines then
  scrolls) → inline Line Ending & Checksum dropdowns (`>= 900` DIP; collapsed into top
  **Send Options** flyout `< 900` DIP) → Searchable History flyout (`Up`/`Down` in input
  cycles history; pin/delete/clear-unpinned in flyout) → Periodic Send quick pill (green
  dot + interval badge while running) → Save to Quick Commands star button → single filled
  primary **Send** button (`ToolbarAccentButtonStyle`).
- **Overlay status chip inside input:** Right-aligned, non-hit-testable chip (`RadiusChip`)
  showing mutually exclusive byte count (`6 B`, muted chip) when valid or concise error
  chip (`ErrorStatusBrush`, full message in tooltip) when invalid; invalid input disables
  Send without modal popups or adding a second composer row.
- While disconnected, the input stays editable and Send disables cleanly.

### Tool shelf & lazy `IToolPanel` drawers

Collapsible right drawer (`WorkbenchHost.xaml`, [Spec 07 §3.3](docs/specs/07-ui-workbench.md#33-toolshelf--lazy-itoolpanel-plugins-collapsible-right-drawer)):

- **Lazy tabbed plugin architecture** (never stacked): panels implement `IToolPanel` and
  instantiate only on first selection:
  1. `QuickCommands` (`Order = 10`)
  2. `PeriodicSend` (`Order = 20`)
  3. `LineSignals` (`Order = 30`)
  4. `AutoReply` (`Order = 40`)
- Active tab uses `SubtleFillColorSecondaryBrush` (`RadiusChip`) plus a 2 px bottom
  `AccentFillColorDefaultBrush` indicator rule.
- **Shared chrome:** Every drawer MUST be hosted in `Controls/ToolPanelChrome` using its
  `Header` / `Filter` / `Body` / `EmptyState` / `Footer` slots.
- **No filled primary buttons** inside shelf panels; actions use secondary pill/icon
  buttons (`ToolbarPillButtonStyle`, `ToolbarIconButtonStyle`).

### Quick commands

Reference dense-list drawer (`QuickCommandsView.xaml`):

- Hosted in `ToolPanelChrome`: `Header` (group switcher + Add + `...` menu), `Filter`
  (search box + 4-way `All | TXT | HEX | MIX` `SegmentedChipToggleStyle`), `Body`
  (drag-reorderable 32 DIP rows), `EmptyState`, and `Footer` (sequential group send bar
  with Delay `ms` + Send Group / Stop toggle, visible when a single group is selected).
- **Single 32 DIP row hierarchy:** drag grip + Alias (`CardTitleStyle`) + format chip
  (`TXT`/`HEX`/`MIX`) + optional shortcut chip (`Ctrl+1..9`) + truncated monospace
  payload preview (`CardPayloadStyle`) + optional group tag (All Groups view only) +
  Send & `...` overflow buttons revealed via `Opacity` on hover or keyboard focus.
  Active sequential-send row shows a 2 px left `TxBadgeBrush` bar.
- Clicking a row loads it into the composer; checksum and line-ending metadata stay in
  the row tooltip and edit dialog so rows stay clean.

### Status strip

Compact bottom footer (`StatusStripView.xaml`, [Spec 07 §3.4](docs/specs/07-ui-workbench.md#34-statusstrip-block-footer)):

- **Left:** RX and TX 8 DIP traffic activity LEDs (`RxBadgeBrush` / `TxBadgeBrush` over
  `LedInactiveBrush`) with mono labels. Session connection state is never duplicated here.
- **Center:** Mono traffic readout (`RX 12.4 KB/s · TX 0 B/s · 2,431 frames`; cumulative
  byte totals live in tooltip) + Reset Counters icon button.
- **Right:** Streaming Record button (`Record` / `● REC 4.2 MB`, with active recording
  text tinted `RecordingBrush` + `SemiBold`), Export button, and subtle `Portable` badge
  when portable mode is active.

### Cards, badges, chips, and pills

- **Cards (`CardBorderStyle`):** Group secondary settings, reference controls (Line
  Signals, Periodic Send, Auto-Reply arm/rule cards) — never wrap the data viewport,
  composer, or dense quick-command lists in cards.
- **Direction badges (`RX` / `TX` / `SYS`):** Text-only signal color in a min-34 DIP
  column inheriting the viewport font. No background fill or border — filled row badges
  stripe the stream and compete with selection.
- **Metadata chips (`ChipBorderStyle`):** `RadiusChip`, `PaddingChip` (`4,1`),
  `SubtleFillColorSecondaryBrush`, non-interactive. If it is clickable, make it a button
  or toggle.

### Empty states, flyouts, and dialogs

- **Empty states (`EmptyState*Style`):** Live inside the region they describe (viewport
  or `ToolPanelChrome.EmptyState`), never full-window overlays. Use one quiet icon
  (`IconSizeEmptyState` 22 or `IconSizeHero` 32), one clear headline/hint, and actionable
  next-step copy (e.g. reset filters or connect/demo), never apologies.
- **Flyouts:** Anchor to their trigger with `ShouldConstrainToRootBounds="True"` and
  system `OverlayCornerRadius` (8 DIP).
- **Dialogs (`ContentDialog`):** Reserved for structured editing (Quick Command,
  Manage Groups, Auto-Reply Rule) or destructive/blocking confirmations. Primary action on
  the right, cancel on the left; at most one filled accent button per dialog.

---

## Do's and Don'ts

**Do**
- Do keep ConnectionBar at the top, Data Viewport in the middle, SendComposer below it,
  and StatusStrip at the bottom.
- Do use `MonospaceFontFamily` for wire bytes, hex, timestamps, config summaries, and
  live counters.
- Do keep at most one filled primary action per region and use `SurfaceToggleOnBrush`
  for checked segmented toggles.
- Do pair every signal color with text, a badge, or a glyph.
- Do reveal per-row actions via `Opacity` (`BoolToOpacityConverter`), never `Visibility`.
- Do use `DesignTokens.xaml` and `ControlStyles.xaml` tokens and host every `IToolPanel`
  in `Controls/ToolPanelChrome`.
- Do verify new signal or text colors against both Dark and Light planes (>= 4.5:1 text,
  >= 3:1 marks).
- Do provide accessible names (`res:Res.Key`, `AutomationProperties.Name`, or `Content`)
  and tooltips on every icon-only control.

**Don't**
- Don't let the accent follow the OS accent color or introduce a second accent hue.
- Don't fill toggles, segments, or stream direction badges with the accent or signal hue.
- Don't use gradients, client-area shadows, acrylic/Mica on `Blocks/**`, or table headers
  in the data viewport.
- Don't animate incoming frames or high-frequency counters.
- Don't hardcode numeric `FontSize` in App XAML or numeric `Padding`/`Spacing`/`CornerRadius`
  in `Panels/**` XAML.
- Don't use `x:Uid`; use `res:Res.Key` (`Services/Res.cs`, [ADR-0006](docs/adr/0006-live-localization-via-res-key.md)).
- Don't hide disabled controls to convey state; disable them cleanly with a hint/tooltip.
- Don't float search bars or banners on top of received bytes.

---

## Window & Responsive Behavior

- **Title-bar integrated `TabView`:** `ExtendsContentIntoTitleBar = true` ([ADR-0008](docs/adr/0008-multi-tab-per-session-di-scope.md))
  with dynamic `AppWindowTitleBar.SetDragRectangles` so native caption buttons, snap
  layouts, tab headers, the unified `∨` application menu, and window dragging stay crisp
  and never compete with `ConnectionBar`.
- **Backdrop:** `MicaBackdrop` on Windows 11 when supported; graceful fallback to solid
  theme background on Windows 10 (verify both themes with Mica off).
- **Live Theme & Language Switching:** Both theme (`System` / `Light` / `Dark`) and
  language (`System` / `en-US` / `zh-CN`) apply live in-place without relaunching,
  rebuilding the visual tree, or dropping an open serial connection.
- **Bounds Persistence:** `MainWindow` persists and restores size, position, maximize
  state, and ToolShelf state, clamping restored bounds to the nearest active
  `DisplayArea.WorkArea` so disconnected monitors never trap the window off-screen.

---

## Motion

Motion confirms state changes; it never decorates. Budget: **<= 120 ms** chrome,
**system default (~180 ms)** flyouts, **0 ms** data stream.

- Theme and language switches: instant.
- Segmented toggles, hover transitions, and opacity-faded row actions: fast subtle state
  transitions (<= 120 ms) or immediate cuts when Windows "Animation effects" is off.
- Reconnecting indicator: compact `ProgressRing` while retrying; stops immediately once
  settled.
- Recording indicator: steady (no blinking dot beside live wire traffic).
- Incoming frames: zero animation — scrolling is the only motion in the viewport.

---

## Accessibility & Input

- **Target sizes:** 28 DIP (`HeightCompactControl`) for toolbar controls, 32 DIP
  (`HeightInputLine`) for primary inputs and interactive shelf rows, 24 DIP
  (`HeightCardAction`) for secondary row/card icon buttons, 22 DIP (`HeightRow`) for
  read-only data rows.
- **Focus visibility:** Never remove or recolor the WinUI system focus visual. Hover-
  revealed row actions stay in the tab order (`Opacity` fade) and track hover and focus
  independently (`IsHovered` / `IsActionFocused`).
- **Keyboard map** (canonical behavior owned by [docs/standards/winui3-and-ux.md](docs/standards/winui3-and-ux.md)):
  `F5` open/close port, `Ctrl+K` focus port picker, `Ctrl+L` clear viewport, `Ctrl+F`
  search/filter (`Esc` closes), `Ctrl+P` pause/resume auto-scroll, `Ctrl+E` focus
  composer, `Enter` send (`Shift+Enter` newline; swappable in Settings), `Up`/`Down`
  cycle send history, `Ctrl+1..9` quick command slots, `Ctrl+=` / `Ctrl+-` / `Ctrl+0`
  viewport font zoom, `Ctrl+,` open Settings.
- **Contrast floors:** 4.5:1 for text, 3:1 for non-text marks/boundaries. Only
  documented exceptions are `LedInactiveBrush` (always paired with text) and disabled
  controls.
- **Text scaling:** Support 100–200% Windows text scale; chrome grows cleanly and the
  viewport preserves wrapping (`Text`) or horizontal scroll (`HEX` / `HEX+ASCII`).

---

## Content & Localization

- **Single-track live localization ([ADR-0006](docs/adr/0006-live-localization-via-res-key.md)):**
  All XAML copy uses `res:Res.Key` (`Services/Res.cs`); ViewModels use
  `ILocalizationService.GetString` / `Format`. `x:Uid` is forbidden and guarded by
  `UiStyleGuardTests.AppXaml_UsesResKeyInsteadOfXamlUid`. Full parity between
  `en-US/Resources.resw` and `zh-CN/Resources.resw` is enforced by
  `LocalizationGuardTests` and `LocalizationParityTests`.
- **Tone:** Terse, factual, present tense. *"Connected"*, not *"Successfully connected!"*.
  *"Port COM5 is in use by another app. Close it and retry."*, never *"Oops"*.
- **Protocol tokens:** Keep technical tokens untranslated across locales (`COM5`,
  `115200`, `8N1`, `HEX`, `ASCII`, `UTF-8`, `GBK`, `CRC16`, `DTR`, `RTS`, `CTS`, `DSR`,
  `RX`, `TX`).
- **Numbers & timestamps:** Monospace tabular rhythm, `HH:mm:ss.fff` timestamps, binary
  byte units (`B`, `KB`, `MB`), uppercase space-separated hex pairs.

---

## Implementation Map

| Concern | Owner |
| --- | --- |
| Theme colors, fixed green accent, mono font | `src/ChingSerials.App/Styles/ThemeTokens.xaml` |
| Spacing, type scale, heights, radii, icon & padding presets | `src/ChingSerials.App/Styles/DesignTokens.xaml` |
| Shared toolbar, toggle, chip, card, empty-state & floating styles | `src/ChingSerials.App/Styles/ControlStyles.xaml` |
| ANSI 16-color Dark/Light palettes & fast-path text rendering | `src/ChingSerials.App/Blocks/ReceiveViewport/AnsiTextBlockBehavior.cs` |
| Shared `IToolPanel` slot chrome | `src/ChingSerials.App/Controls/ToolPanelChrome.xaml` |
| Intent-driven log auto-scroll state machine | `src/ChingSerials.App/Controls/AutoScrollController.cs` |
| Live XAML localization (`res:Res.Key`) | `src/ChingSerials.App/Services/Res.cs` + [ADR-0006](docs/adr/0006-live-localization-via-res-key.md) |
| Automated anti-drift style guards (11 tests) | `tests/ChingSerials.Core.Tests/UiStyleGuardTests.cs` |
| Interaction, keyboard & startup budget standards | [docs/standards/winui3-and-ux.md](docs/standards/winui3-and-ux.md) |
| Workbench & Viewport behavioral specs | [Spec 07](docs/specs/07-ui-workbench.md), [Spec 08](docs/specs/08-ui-receive-viewport.md) |

### Active Automated Guards (`UiStyleGuardTests`)

1. `AppXaml_FontSizes_ComeFromDesignTokens` — zero numeric `FontSize` in App XAML.
2. `AppXaml_UsesResKeyInsteadOfXamlUid` — zero `x:Uid` in App XAML.
3. `PanelsXaml_SpacingComesFromDesignTokens` — zero numeric spacing/padding/radius in `Panels/**`.
4. `AppXaml_ButtonsCarryAccessibleNames` — every button exposes an accessible name.
5. `ThemeTokens_MatchDesignLanguageValues` — pins accent and contrast-checked colors against `DESIGN.md`.
6. `AppXaml_AccentUsageStaysWithinBudget` — enforces per-region accent budget.
7. `BlocksXaml_DataPlaneStaysOpaque` — forbids `AcrylicBackgroundFillColor` / `MicaBackdrop` in `Blocks/**`.
8. `AppXaml_HoverRevealedRowActionsStayFocusable` — enforces `Opacity` reveal over `Visibility`.
9. `DesignTokens_RadiusTokensAreConsumed` — prevents orphan `CornerRadius` tokens.
10. `ThemeTokens_DefinesHighContrastDictionary` — ensures `HighContrast` dictionary maps custom brushes to `SystemColor*` resources.
11. `AppXaml_ToggleButtonsUseQuietCheckedStyle` — ensures every `<ToggleButton>` uses a quiet checked style instead of WinUI's default accent fill.

---

## Known Gaps & Migration Status

This document describes the target design system while staying honest about what the code
currently does. Delete rows as each gap is closed.

| # | Gap | Today | Target |
| --- | --- | --- | --- |
| 1 | `Blocks/**` spacing & padding literals | `Panels/**` spacing is hard-guarded; some numeric `Padding`/`Spacing` literals remain in `Blocks/**` (primarily `SettingsView` and flyouts). | Migrate remaining `Blocks/**` literals to `DesignTokens.xaml` presets and extend the guard. |
| 2 | Shared segmented control in Settings | `SettingsView.xaml` repeats its custom `ItemsRepeater` segmented-control template across 4 preference rows. | Extract a lightweight reusable control or unify with `SegmentedToggleStyle`. |
