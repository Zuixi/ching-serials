---
version: alpha
name: Ching Serials
description: >
  Design language for Ching Serials, a Windows serial-port bench instrument built
  with WinUI 3. It describes an instrument-grade Fluent interface: opaque data
  surfaces, a single fixed green accent reserved for primary actions and live
  connection state, and monospaced, contrast-checked rendering of every byte that
  crosses the wire. Tokens are expressed for both the dark (reference) and light
  themes; the `-light` suffix marks the light-theme value.
colors:
  primary: "#6CCB5F"
  primary-hover: "#7ED172"
  primary-light: "#0F7B0F"
  primary-light-hover: "#0C6B0C"
  on-primary: "#000000"
  on-primary-light: "#FFFFFF"
  surface-data: "#1C1C1C"
  surface-data-light: "#F9FAFB"
  surface-low: "#272727"
  surface-low-light: "#F5F5F5"
  surface-chrome: "#2B2B2B"
  surface-chrome-light: "#FBFBFB"
  surface-control: "#2D2D2D"
  surface-control-light: "#FBFBFB"
  surface-selected: "#292929"
  surface-selected-light: "#F0F1F2"
  surface-hover: "#323232"
  surface-hover-light: "#F6F6F6"
  surface-toggle-on: "#343434"
  surface-toggle-on-light: "#ECECEC"
  surface-chip: "#373737"
  surface-chip-light: "#F2F2F2"
  surface-disabled: "#434343"
  surface-disabled-light: "#BFBFBF"
  on-surface: "#FFFFFF"
  on-surface-light: "#1A1A1B"
  on-surface-secondary: "#CBCBCB"
  on-surface-secondary-light: "#5F5F5F"
  on-surface-tertiary: "#949494"
  on-surface-tertiary-light: "#8A8A8B"
  outline-divider: "#393939"
  outline-divider-light: "#E7E7E7"
  outline-card: "#272727"
  outline-card-light: "#ECECEC"
  signal-rx: "#38BDF8"
  signal-rx-light: "#0E7490"
  signal-tx: "#FB923C"
  signal-tx-light: "#C2410C"
  signal-marker: "#94A3B8"
  signal-marker-light: "#5C6C82"
  signal-error: "#FF99A4"
  signal-error-light: "#C42B1C"
  signal-caution: "#FCE100"
  signal-caution-light: "#9D5D00"
  led-active: "#4ADE80"
  led-active-light: "#15803D"
  led-inactive: "#3F3F46"
  led-inactive-light: "#CBD5E1"
  recording: "#F87171"
  recording-light: "#C81E1E"
  search-highlight: "#362311"
  search-highlight-light: "#FEF08A"
  on-search-highlight: "#FFFFFF"
  on-search-highlight-light: "#1A1A1B"
typography:
  chrome-micro:
    fontFamily: Segoe UI Variable Text
    fontSize: 10px
    fontWeight: 600
    lineHeight: 1.2
    letterSpacing: 0.3px
  chrome-caption:
    fontFamily: Segoe UI Variable Text
    fontSize: 11px
    fontWeight: 400
    lineHeight: 1.27
  chrome-body:
    fontFamily: Segoe UI Variable Text
    fontSize: 12px
    fontWeight: 400
    lineHeight: 1.33
  chrome-subhead:
    fontFamily: Segoe UI Variable Text
    fontSize: 13px
    fontWeight: 600
    lineHeight: 1.23
  chrome-title:
    fontFamily: Segoe UI Variable Text
    fontSize: 14px
    fontWeight: 600
    lineHeight: 1.29
  page-subtitle:
    fontFamily: Segoe UI Variable Text
    fontSize: 20px
    fontWeight: 600
    lineHeight: 1.2
  page-title:
    fontFamily: Segoe UI Variable Text
    fontSize: 28px
    fontWeight: 600
    lineHeight: 1.14
  data:
    fontFamily: Cascadia Mono, Consolas, Courier New
    fontSize: 13px
    fontWeight: 400
    lineHeight: 1.38
  data-small:
    fontFamily: Cascadia Mono, Consolas, Courier New
    fontSize: 11px
    fontWeight: 400
    lineHeight: 1.27
rounded:
  none: 0px
  chip: 3px
  control: 4px
  card: 6px
  flyout: 8px
  pill: 16px
  full: 9999px
spacing:
  space-1: 2px
  space-2: 4px
  space-3: 6px
  space-4: 8px
  space-5: 10px
  space-6: 12px
  space-7: 14px
  space-8: 16px
components:
  button-primary:
    backgroundColor: "{colors.primary}"
    textColor: "{colors.on-primary}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    padding: "6px 12px"
    height: 28px
  button-primary-light:
    backgroundColor: "{colors.primary-light}"
    textColor: "{colors.on-primary-light}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    padding: "6px 12px"
    height: 28px
  button-primary-hover:
    backgroundColor: "{colors.primary-hover}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.control}"
    height: 28px
  button-primary-hover-light:
    backgroundColor: "{colors.primary-light-hover}"
    textColor: "{colors.on-primary-light}"
    rounded: "{rounded.control}"
    height: 28px
  button-primary-disabled:
    backgroundColor: "{colors.surface-disabled}"
    rounded: "{rounded.control}"
    height: 28px
  button-primary-disabled-light:
    backgroundColor: "{colors.surface-disabled-light}"
    rounded: "{rounded.control}"
    height: 28px
  button-secondary:
    backgroundColor: "{colors.surface-control}"
    textColor: "{colors.on-surface}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 28px
  button-secondary-light:
    backgroundColor: "{colors.surface-control-light}"
    textColor: "{colors.on-surface-light}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 28px
  button-icon:
    rounded: "{rounded.control}"
    size: 28px
    height: 28px
  toggle-on:
    backgroundColor: "{colors.surface-toggle-on}"
    textColor: "{colors.on-surface}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 28px
  toggle-on-light:
    backgroundColor: "{colors.surface-toggle-on-light}"
    textColor: "{colors.on-surface-light}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 28px
  frame-row:
    backgroundColor: "{colors.surface-data}"
    textColor: "{colors.on-surface}"
    typography: "{typography.data}"
    height: 22px
  frame-row-light:
    backgroundColor: "{colors.surface-data-light}"
    textColor: "{colors.on-surface-light}"
    typography: "{typography.data}"
    height: 22px
  frame-row-selected:
    backgroundColor: "{colors.surface-selected}"
    textColor: "{colors.on-surface}"
    typography: "{typography.data}"
    height: 22px
  frame-row-selected-light:
    backgroundColor: "{colors.surface-selected-light}"
    textColor: "{colors.on-surface-light}"
    typography: "{typography.data}"
    height: 22px
  row-hover:
    backgroundColor: "{colors.surface-hover}"
    textColor: "{colors.on-surface}"
  row-hover-light:
    backgroundColor: "{colors.surface-hover-light}"
    textColor: "{colors.on-surface-light}"
  timestamp:
    textColor: "{colors.on-surface-secondary}"
    typography: "{typography.data-small}"
  timestamp-light:
    textColor: "{colors.on-surface-secondary-light}"
    typography: "{typography.data-small}"
  badge-rx:
    textColor: "{colors.signal-rx}"
    typography: "{typography.data-small}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 18px
  badge-rx-light:
    textColor: "{colors.signal-rx-light}"
    typography: "{typography.data-small}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 18px
  badge-tx:
    textColor: "{colors.signal-tx}"
    typography: "{typography.data-small}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 18px
  badge-tx-light:
    textColor: "{colors.signal-tx-light}"
    typography: "{typography.data-small}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 18px
  badge-marker:
    textColor: "{colors.signal-marker}"
    typography: "{typography.data-small}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 18px
  badge-marker-light:
    textColor: "{colors.signal-marker-light}"
    typography: "{typography.data-small}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 18px
  config-pill:
    backgroundColor: "{colors.surface-low}"
    textColor: "{colors.on-surface-secondary}"
    typography: "{typography.chrome-caption}"
    rounded: "{rounded.full}"
    padding: "2px 8px"
    height: 22px
  config-pill-light:
    backgroundColor: "{colors.surface-low-light}"
    textColor: "{colors.on-surface-secondary-light}"
    typography: "{typography.chrome-caption}"
    rounded: "{rounded.full}"
    padding: "2px 8px"
    height: 22px
  connection-readout:
    backgroundColor: "{colors.surface-chrome}"
    textColor: "{colors.on-surface}"
    typography: "{typography.data}"
    height: 32px
  connection-readout-light:
    backgroundColor: "{colors.surface-chrome-light}"
    textColor: "{colors.on-surface-light}"
    typography: "{typography.data}"
    height: 32px
  status-strip:
    backgroundColor: "{colors.surface-low}"
    textColor: "{colors.on-surface-secondary}"
    typography: "{typography.chrome-caption}"
    height: 32px
  status-strip-light:
    backgroundColor: "{colors.surface-low-light}"
    textColor: "{colors.on-surface-secondary-light}"
    typography: "{typography.chrome-caption}"
    height: 32px
  status-led-active:
    backgroundColor: "{colors.led-active}"
    rounded: "{rounded.full}"
    size: 9px
  status-led-active-light:
    backgroundColor: "{colors.led-active-light}"
    rounded: "{rounded.full}"
    size: 9px
  status-led-inactive:
    backgroundColor: "{colors.led-inactive}"
    rounded: "{rounded.full}"
    size: 9px
  status-led-inactive-light:
    backgroundColor: "{colors.led-inactive-light}"
    rounded: "{rounded.full}"
    size: 9px
  recording-indicator:
    backgroundColor: "{colors.surface-low}"
    textColor: "{colors.recording}"
    typography: "{typography.chrome-caption}"
  recording-indicator-light:
    backgroundColor: "{colors.surface-low-light}"
    textColor: "{colors.recording-light}"
    typography: "{typography.chrome-caption}"
  alert-error:
    backgroundColor: "{colors.surface-low}"
    textColor: "{colors.signal-error}"
    typography: "{typography.chrome-body}"
  alert-error-light:
    backgroundColor: "{colors.surface-low-light}"
    textColor: "{colors.signal-error-light}"
    typography: "{typography.chrome-body}"
  alert-caution:
    backgroundColor: "{colors.surface-low}"
    textColor: "{colors.signal-caution}"
    typography: "{typography.chrome-body}"
  alert-caution-light:
    backgroundColor: "{colors.surface-low-light}"
    textColor: "{colors.signal-caution-light}"
    typography: "{typography.chrome-body}"
  toolbar-strip:
    backgroundColor: "{colors.surface-chrome}"
    rounded: "{rounded.none}"
    height: 40px
  toolbar-strip-light:
    backgroundColor: "{colors.surface-chrome-light}"
    rounded: "{rounded.none}"
    height: 40px
  toolbar-icon-button:
    rounded: "{rounded.control}"
    size: 28px
  tool-shelf:
    backgroundColor: "{colors.surface-low}"
    textColor: "{colors.on-surface}"
    rounded: "{rounded.card}"
    width: 320px
  tool-shelf-light:
    backgroundColor: "{colors.surface-low-light}"
    textColor: "{colors.on-surface-light}"
    rounded: "{rounded.card}"
    width: 320px
  field-input:
    backgroundColor: "{colors.surface-control}"
    textColor: "{colors.on-surface}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 32px
  field-input-light:
    backgroundColor: "{colors.surface-control-light}"
    textColor: "{colors.on-surface-light}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 32px
  chip:
    backgroundColor: "{colors.surface-chip}"
    textColor: "{colors.on-surface-secondary}"
    typography: "{typography.chrome-micro}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 20px
  chip-light:
    backgroundColor: "{colors.surface-chip-light}"
    textColor: "{colors.on-surface-secondary-light}"
    typography: "{typography.chrome-micro}"
    rounded: "{rounded.chip}"
    padding: "1px 4px"
    height: 20px
  search-bar:
    backgroundColor: "{colors.surface-control}"
    textColor: "{colors.on-surface}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 28px
  search-bar-light:
    backgroundColor: "{colors.surface-control-light}"
    textColor: "{colors.on-surface-light}"
    typography: "{typography.chrome-body}"
    rounded: "{rounded.control}"
    height: 28px
  search-match:
    backgroundColor: "{colors.search-highlight}"
    textColor: "{colors.on-search-highlight}"
  search-match-light:
    backgroundColor: "{colors.search-highlight-light}"
    textColor: "{colors.on-search-highlight-light}"
  jump-to-bottom:
    backgroundColor: "{colors.primary}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.full}"
    width: 32px
    height: 32px
  jump-to-bottom-light:
    backgroundColor: "{colors.primary-light}"
    textColor: "{colors.on-primary-light}"
    rounded: "{rounded.full}"
    width: 32px
    height: 32px
  card:
    backgroundColor: "{colors.surface-chrome}"
    textColor: "{colors.on-surface}"
    rounded: "{rounded.card}"
    padding: "8px 5px"
  card-light:
    backgroundColor: "{colors.surface-chrome-light}"
    textColor: "{colors.on-surface-light}"
    rounded: "{rounded.card}"
    padding: "8px 5px"
  card-title:
    textColor: "{colors.on-surface}"
    typography: "{typography.chrome-subhead}"
  card-title-light:
    textColor: "{colors.on-surface-light}"
    typography: "{typography.chrome-subhead}"
  panel-header:
    textColor: "{colors.on-surface}"
    typography: "{typography.chrome-title}"
  panel-header-light:
    textColor: "{colors.on-surface-light}"
    typography: "{typography.chrome-title}"
  page-header:
    textColor: "{colors.on-surface}"
    typography: "{typography.page-title}"
  page-header-light:
    textColor: "{colors.on-surface-light}"
    typography: "{typography.page-title}"
  empty-state:
    textColor: "{colors.on-surface-tertiary}"
    typography: "{typography.page-subtitle}"
  empty-state-light:
    textColor: "{colors.on-surface-tertiary-light}"
    typography: "{typography.page-subtitle}"
  flyout-surface:
    backgroundColor: "{colors.surface-chrome}"
    textColor: "{colors.on-surface}"
    rounded: "{rounded.flyout}"
    padding: "8px"
  flyout-surface-light:
    backgroundColor: "{colors.surface-chrome-light}"
    textColor: "{colors.on-surface-light}"
    rounded: "{rounded.flyout}"
    padding: "8px"
  hairline:
    backgroundColor: "{colors.outline-divider}"
    height: 1px
  hairline-light:
    backgroundColor: "{colors.outline-divider-light}"
    height: 1px
  card-outline:
    backgroundColor: "{colors.outline-card}"
    height: 1px
  card-outline-light:
    backgroundColor: "{colors.outline-card-light}"
    height: 1px
---

# Ching Serials Design Language

## Overview

Ching Serials is a bench instrument for serial ports, not a dashboard. Someone uses it
with a board on the desk, a cable in one hand and a protocol note in the other. The
window has to answer three questions in the order they are asked:

1. **Is it connected?** — port, chip, line settings, and link health, always visible.
2. **What is flowing?** — the received stream, dense, aligned, and searchable.
3. **What do I send?** — one composer, one send action, history one keystroke away.

Everything in the interface serves those three questions. Anything that does not serve
them is decoration and is removed.

### Personality

**Instrument-grade Fluent.** Native Windows 11 material and typography, but arranged
with the discipline of a logic analyser: flat opaque surfaces, hairline rules, tight
data rows, a single lamp that means "live". The reference look is Windows Terminal
plus the reliability cues of a hardware front panel — not a consumer dashboard, not a
web console, not a chatbot.

### Principles

1. **State is the loudest element.** Connection state outranks every feature on screen.
2. **The data area is a surface, not a card.** Received bytes sit on the flattest,
   most opaque region of the window. Nothing floats over it except the caret, the
   selection, and the search highlight.
3. **The accent means "act" or "live".** Green marks the primary action and the active
   link. It never marks decoration, headings, or a second action in the same region.
4. **Information is never carried by color alone.** Every signal color is paired with a
   glyph, a label, or a position.
5. **Density with rhythm.** Rows are 22 px and monospaced; the space between groups is
   deliberate. Dense does not mean cramped.
6. **No invention at the edges.** New UI reuses a token or a component from this file
   before adding a value.

### Platform contract

- WinUI 3 / Windows App SDK 1.7, standard system title bar, Mica backdrop on the window
  frame only.
- Follows the Windows theme by default; dark and light are both first-class. **Dark is
  the reference theme** for this document: bench work happens in long sessions, and
  the data surface must stay quieter than the chrome.
- Values defined here are the source of truth for *values*; interaction rules remain in
  `docs/standards/winui3-and-ux.md`. Where the two disagree, this file wins on color,
  type, radius, and spacing, and the standard wins on behavior and keyboard.

### Deliberately absent

This system has no gradients, no shadows inside the client area, no illustration or
mascot artwork, no user-selectable accent hue, and no comfortable/compact density
modes. If a proposal needs one of these, the proposal changes — not the tokens.

## Colors

### Structure

Color comes from three groups, in ascending order of loudness:

| Group | Tokens | Job |
| --- | --- | --- |
| Surfaces | `surface-*` | Separate the data plane, the tool chrome, and the controls. |
| Text | `on-surface*`, `on-primary*` | Three levels of reading emphasis, and text on a filled accent. |
| Signals | `signal-*`, `led-*`, `recording`, `search-*` | Direction, markers, faults, and search hits. |

Surfaces are flat and opaque by design. The three plane values are deliberately close
(≈2% luminance in dark, ≈1% in light): the separation should be felt, not looked at.
The data surface is the darkest plane in dark theme and the lightest-cold plane in light
theme, so the stream reads as recessed.

| Token | Dark | Light | Contrast floor |
| --- | --- | --- | --- |
| `surface-data` | `#1C1C1C` | `#F9FAFB` | Base plane for the receive viewport. |
| `surface-low` | `#272727` | `#F5F5F5` | Status strip, pills, alert rows. |
| `surface-chrome` | `#2B2B2B` | `#FBFBFB` | Toolbar, shelf, cards, flyouts. |
| `surface-control` | `#2D2D2D` | `#FBFBFB` | Inputs, secondary buttons, search. |
| `surface-selected` | `#292929` | `#F0F1F2` | Selected frame row. |
| `surface-hover` | `#323232` | `#F6F6F6` | Pointer hover on interactive rows. |
| `surface-toggle-on` | `#343434` | `#ECECEC` | Subtle "on" fill for toggles and segments. |
| `surface-chip` | `#373737` | `#F2F2F2` | Badges and metadata chips. |
| `surface-disabled` | `#434343` | `#BFBFBF` | Disabled filled action. |
| `on-surface` | `#FFFFFF` | `#1A1A1B` | 13.8:1 / 15.4:1 minimum. |
| `on-surface-secondary` | `#CBCBCB` | `#5F5F5F` | 8.5:1 / 5.7:1 minimum. |
| `on-surface-tertiary` | `#949494` | `#8A8A8B` | 4.5:1 dark; **3.0–3.3:1 in light, so prose-only** (see Known Gaps). |
| `outline-divider` | `#393939` | `#E7E7E7` | Hairline between chrome regions. |
| `outline-card` | `#272727` | `#ECECEC` | 1 px card and shelf outline. |

### The fixed accent

The accent is **green**, and it does not follow the operating-system accent color. The
reason is legibility of state, not branding: on a tool whose whole job is "is the link
up", the color that means "go" must be constant across machines and screenshots.

- Dark: `primary` `#6CCB5F`, black text on it (10.35:1).
- Light: `primary-light` `#0F7B0F`, white text on it (5.44:1).
- Hover: `primary-hover` `#7ED172` / `primary-light-hover` `#0C6B0C`.

Pin it in the theme dictionaries next to `ThemeTokens.xaml` (dark = the `Default`
dictionary, light = `Light`) by overriding:

```
AccentFillColorDefaultBrush      -> primary surface
AccentFillColorSecondaryBrush    -> primary at 90% (hover/secondary emphasis)
AccentFillColorTertiaryBrush     -> primary at 80% (pressed)
AccentTextFillColorPrimaryBrush  -> primary (accent-colored text and glyphs)
TextOnAccentFillColorPrimaryBrush-> on-primary
TextOnAccentFillColorSecondaryBrush -> on-primary
```

### Accent budget

- At most **one** filled-primary element per region (header bar, composer, toolbar,
  dialog, card).
- At most **two or three** accent-colored elements visible at once, and only where they
  mean "act" or "live": connect/disconnect, send, the link lamp, the active panel tab.
- Accent-colored text is limited to the live-status readout and the primary action's
  label when it is not filled. Links do not exist in this app; do not invent an accent
  text role for prose.
- Never use the accent as a background wash, a hover tint, or a selection color.

### Signals

| Token | Dark | Light | Meaning |
| --- | --- | --- | --- |
| `signal-rx` | `#38BDF8` | `#0E7490` | Received direction (badge, left rule, legend). |
| `signal-tx` | `#FB923C` | `#C2410C` | Transmitted direction. |
| `signal-marker` | `#94A3B8` | `#5C6C82` | Protocol markers and system notes in the stream. |
| `signal-error` | `#FF99A4` | `#C42B1C` | Errors, failed writes, parity/framing faults. |
| `signal-caution` | `#FCE100` | `#9D5D00` | Reconnecting, buffer near limit, unverified settings. |
| `recording` | `#F87171` | `#C81E1E` | Capture in progress (distinct from error: it is a live mode). |
| `led-active` | `#4ADE80` | `#15803D` | Link lamp on. |
| `led-inactive` | `#3F3F46` | `#CBD5E1` | Link lamp off (hollow or flat; always accompanied by a text state). |
| `search-highlight` | `#362311` | `#FEF08A` | Current search match, painted under the glyphs. |
| `on-search-highlight` | `#FFFFFF` | `#1A1A1B` | Text over a search match. |

Measured text contrast of every signal token against all five surfaces: **5.0:1 –
12.9:1 in dark, 4.6:1 – 5.5:1 in light.** Any new signal color must clear 4.5:1 against
`surface-data`, `surface-low`, `surface-chrome`, and `surface-selected` in both themes,
and 3:1 for non-text marks.

## Typography

Two families, one job each:

- **Segoe UI Variable Text** — all chrome: labels, buttons, status, settings.
- **Cascadia Mono** — every byte, every timestamp, every port name, every hex value.

The split is absolute. If a character could appear on the wire, it is mono. If it is
something a person wrote for another person, it is Segoe.

| Role | Size / weight | Use |
| --- | --- | --- |
| `chrome-micro` | 10 / 600, +0.3 tracking | Metadata chips, uppercase overlines, unit suffixes. |
| `chrome-caption` | 11 / 400 | Status strip, pills, timestamps in chrome, helper text. |
| `chrome-body` | 12 / 400 | Buttons, fields, menu items, body copy — the default. |
| `chrome-subhead` | 13 / 600 | Card titles, group labels inside panels. |
| `chrome-title` | 14 / 600 | Panel headers, dialog titles, section headers. |
| `page-subtitle` | 20 / 600 | Empty-state headline. |
| `page-title` | 28 / 600 | Settings page title, welcome heading. |
| `data` | 13 / 400 mono | Frame rows, connection readout. |
| `data-small` | 11 / 400 mono | Badges, timestamps in the stream, dense metadata. |

Rules:

- **No font size may be written in XAML.** Sizes come from `DesignTokens.xaml`; the
  guard test `UiStyleGuardTests.AppXaml_FontSizes_ComeFromDesignTokens` enforces it.
- Row content is a single line by default. Wrapping only in the details drawer.
- Hex mode renders fixed-width uppercased pairs (`0A FF 3C`), separated by one space;
  ASCII mode renders a fixed-width column. Column positions never shift as data arrives.
- Never use bold to emphasize a value inside the data stream. Use color (signal
  tokens), selection, or a badge. Bold in mono destroys the column rhythm.
- Numbers in chrome that change rapidly (rates, counters) use tabular figures.

## Layout

### Window anatomy

```
┌──────────────────────────────────────────────────────────────┐
│ system title bar                                             │
├──────────────────────────────────────────────────────────────┤
│ connection bar   ● COM7 · CH340 · 115200 8N1      [Connect]  │  status + primary action
├──────────────────────────────────────────────────────────────┤
│ toolbar   [mode][encoding] [filters] [tools] [search]        │  view controls
├───────────────────────────────────────────────────┬──────────┤
│                                                   │          │
│  data viewport (opaque, 22 px rows, 34 px gutter) │  shelf   │  tool panel, collapsible
│                                                   │          │
├───────────────────────────────────────────────────┴──────────┤
│ composer   [text or hex input                    ] [Send]    │
├──────────────────────────────────────────────────────────────┤
│ status strip  RX 12.4 KB/s · TX 0 B/s · 2,431 frames · ...   │
└──────────────────────────────────────────────────────────────┘
```

The order is fixed. Connection above data; data above composer; counters at the bottom.
A user never has to hunt for the port they are on or the box they type into.

### Spacing scale

| Token | Value | Use |
| --- | --- | --- |
| `space-1` | 2px | Baseline of a chip; hairline offsets. |
| `space-2` | 4px | Icon-to-label gap, badge padding. |
| `space-3` | 6px | Inner padding of compact controls. |
| `space-4` | 8px | Standard control padding, gap between chrome groups. |
| `space-5` | 10px | Card padding, viewport inset. |
| `space-6` | 12px | Gap between panels, dialog padding. |
| `space-7` | 14px | Section rhythm. |
| `space-8` | 16px | Page margins in settings. |

Spacing values may only appear as literals in `Panels/` via these tokens; the guard
test `PanelsXaml_SpacingComesFromDesignTokens` enforces it.

### Metrics

| Metric | Value |
| --- | --- |
| Frame row height | 22 px, row padding 6 × 1, column gap 8 |
| Timestamp column | Auto width, mono, `on-surface-secondary` |
| Direction column | Fixed 34 px, badge inside as text |
| Compact control | 28 px (toolbar buttons, toggles, pills) |
| Standard input | 32 px |
| Composer input | 32–64 px (grows to two lines, then scrolls) |
| Toolbar strip | 40 px |
| Status strip | padding 12 × 4 (≈26 px tall) |
| Tool shelf | 320 px default, resizable 240–560 px |
| Window default | 1476 × 1000 DIP |
| Window minimum | 720 × 480 DIP |

### Responsive behavior

- **≤ 900 DIP:** the tool shelf collapses into a flyout opened from the toolbar; the
  connection bar drops the chip name (keeps port and baud); the status strip keeps only
  RX/TX rates and the frame count.
- **≤ 720 DIP wide:** the toolbar's view-mode control becomes icon-only; search collapses
  to an icon that expands inline.
- The data viewport is always the element that keeps its size. Chrome yields first.
- Never introduce horizontal scrolling in chrome; the viewport owns all horizontal
  overflow (and wraps in text mode when wrap is on).

## Elevation & Depth

There is no shadow inside the client area. Depth is expressed by three things only:

1. **Plane value** — data (darkest/lightest-cold) < low < chrome < control. Adjacent
   planes may differ by as little as 2%; do not "help" them with borders or shadows.
2. **Hairlines** — `outline-divider` (1 px) separates chrome regions: under the
   connection bar, above the status strip, between the viewport and the shelf.
3. **Outlines** — `outline-card` (1 px) around cards and the shelf when they sit on a
   matching plane.

True overlays are the only exception: flyouts, menus, combobox popups, and dialogs get
the system's overlay elevation (WinUI `OverlayCornerRadius` 8 px + system shadow) because
they can appear over any plane. Mica belongs to the window frame and the title bar area
only; it never appears behind the data viewport or under cards.

The floating "jump to latest" control is not elevated. It is a filled accent circle
sitting on the data plane at `space-5` from the bottom-right of the viewport, and it
disappears entirely when the view is already at the tail.

## Shapes

| Radius | Token | Applied to |
| --- | --- | --- |
| 0 | `none` | Data viewport, toolbar strip, status strip, search highlight, selection rule. |
| 3px | `chip` | Badges, metadata chips. |
| 4px | `control` | Buttons, toggles, inputs, icon buttons. |
| 6px | `card` | Cards, shelf panel, empty-state panel. |
| 8px | `flyout` | Flyouts, menus, dialogs. |
| 16px | `pill` | Legacy floating pill (`RadiusFloating`); retires with Known-Gaps item 2. |
| full | `full` | Config pills, status LED, jump-to-latest circle, icon buttons when circular. |

Rules:

- The viewport is square. Rounding the data surface would read as a card and weaken the
  "this is the wire" metaphor.
- Circles are reserved for the status LED and the floating jump control. Everything else
  is a rounded rectangle.
- Strokes are always exactly 1 px and always a theme resource. No 2 px borders, no
  colored outlines except the 2 px directional rule on a selected row (below).

## Components

### Connection bar

The most important strip in the window. Left to right: status LED, connection readout,
config pills, primary action.

- Readout format: `● COM7 · CH340 · 115200 8N1` in `data` on `surface-chrome`.
  The port is `on-surface`; chip and line settings are `on-surface-secondary`.
- The LED is a 9 px circle using `led-active` / `led-inactive`; the text next to it
  always states the condition ("Connected", "Reconnecting…", "Disconnected"). The LED
  never carries information alone.
- Exactly one filled primary button lives here: **Connect**, which becomes **Disconnect**
  (secondary style) while a link is open, and a compact "closing…" state that disables
  the button rather than removing it.
- Reconnecting uses `signal-caution` text plus a slow pulse on the LED; it is not an
  error state and must not use `signal-error`.
- The bar is one line at any width. If space runs out, drop the chip name, then the
  line settings — never the port, never the button.

### Toolbar strip

- Flat `surface-chrome` with a bottom hairline; 40 px tall.
- Groups are separated by `space-6` and one hairline; items inside a group by `space-2`.
- A group holds a segmented control (`Text | HEX | HEX+ASCII`) where one segment is
  always selected. Selected segment: `surface-toggle-on` fill + `on-surface` text,
  24 px tall, `chip` radius. Unselected segments are `on-surface-secondary` text with no
  fill.
- Icons are 13 px, centered in 28 px hit targets, `on-surface-secondary`, becoming
  `on-surface` on hover. Tooltips are mandatory for every icon-only control.
- At most one accent element may appear in this strip, and only if it is the view's
  primary action (e.g. "Record" while capturing, which uses `recording` rather than the
  accent).

### Data viewport

- Opaque `surface-data`, square, no padding on the left so the timestamp gutter can sit
  flush.
- Each frame is a 22 px row: timestamp (auto, mono) → direction column (fixed 34 px,
  badge inside) → payload.
- Direction is shown twice: a badge (`Rx` / `Tx`) and, on the selected row only, a 2 px
  rule on the side it came from — left for RX (`signal-rx`), left for TX as well but in
  `signal-tx`. Do not use a left rule in one direction and a right rule in the other;
  left rules stay predictable when the panel narrows.
- Selection: `surface-selected` fills the row; the 2 px directional rule sits at x = 0.
  Text selection inside a row uses the system text-selection brush.
- Hover: `surface-hover`, only when the pointer is over the row and no text is selected.
- New frames are appended without animation. Auto-scroll is the default; when the user
  scrolls up, a pin state is set and the jump-to-latest control appears.
- Search matches paint `search-highlight` under the glyphs; the current match additionally
  gets a 1 px `signal-caution` outline. Non-current matches keep the fill only.
- Markers (user-inserted and protocol notes) render as a full-width row with a hairline
  above and below, marker text in `signal-marker`, left-aligned at the timestamp column.
- The viewport never shows a table header, sort affordance, or column borders.

### Composer

- One input, one send button. Input is `field-input`; the send button is the region's
  single filled primary.
- Mode indicator ("Text" / "HEX") is a `chip` at the left inside the field, not a
  separate control.
- History is a flyout (`flyout-surface`) anchored to the field, opened with `Ctrl+↑`/`↓`
  in the field or a chevron button. History rows are `chrome-body`, timestamps
  `data-small`/`on-surface-secondary`.
- Timing options (line ending, repeat, interval) live in a "Send options" flyout opened
  from a secondary icon button, never inline.
- Enter sends (configurable in settings, but the default is send and keep focus).
- While disconnected, the field stays enabled and the send button becomes disabled with
  a tooltip that says why. Fields are never hidden as a lock.

### Tool shelf

- 320 px panel on `surface-low` (resizable 240–560 px), `card` radius, 1 px
  `outline-card` when it sits on a matching plane; a single hairline on its left edge
  separates it from the viewport.
- Sections are stacking, not tabs: Quick Commands → Auto Reply → Macros/Checks.
- Section headers are `chrome-title`; a section's own add/action is an icon button on the
  header line, hidden until hover.
- The shelf has no primary button of its own. Actions inside it are secondary or, at
  most, accent-text.

### Quick commands

- A vertical list, one 32 px row per command: name (`chrome-body`, `on-surface`), payload
  preview (`data-small`, `on-surface-secondary`, truncated), and a send icon that appears
  on hover or keyboard focus.
- Clicking the row's name loads it into the composer; clicking the send icon transmits
  immediately (with the confirmation rule in the settings).
- **Suggested migration:** replace the card grid with this row list. Cards make ten
  commands consume the whole shelf and hide the payload; rows scan faster and align with
  the rest of the instrument.

### Cards

- Cards group secondary settings and reference content only. Never wrap the viewport or
  the composer in a card.
- `card` radius, `surface-chrome`, `card` padding (8 × 5 px), optional 1 px `outline-card`.
- Title `card-title`; description `chrome-caption`/`on-surface-secondary`; the card's own
  action is a text button at the bottom-right, or an icon in the header.
- A card gets at most one filled button. If it needs two actions of equal weight, the
  design is wrong — split it.

### Badges, chips, pills

- Badges (RX/TX/marker) are text-only labels in the signal hue, in a fixed-width column
  of the row so the payload never shifts. They never get a filled background or a border:
  a chip fill on every row would stripe the stream and compete with selection.
- Metadata chips (encoding, line ending, frame count) are `chip` at 20 px, `chrome-micro`,
  uppercase only for the unit suffix.
- Config pills in the connection bar are `pill` at 22 px with `on-surface-secondary`
  text — quiet enough to sit beside the readout.
- Never let a badge or chip become a button. If it can be clicked, it becomes a control.

### Empty states

- One icon (22–32 px, `on-surface-tertiary`), one `page-subtitle` headline, one
  `chrome-caption` hint, and at most one primary action.
- Empty states live inside the region they describe (viewport, shelf). They are never
  full-window overlays.
- Copy is a next step, not an apology: "No data yet. Connect a port or press F5 to start
  the demo feed." Never "Oops" or "Nothing here".

### Flyouts and dialogs

- Flyouts anchor to their trigger, use `flyout` radius, `surface-chrome`, and system
  elevation. 8 px padding; rows 28 px.
- Dialogs are used only for destructive or blocking decisions (clear buffer, overwrite
  capture file, burst duration). Everything else is a flyout or inline.
- Dialog buttons: primary on the right, cancel to its left; the destructive action uses
  `signal-error` text on a secondary button, not a filled red button.

## Do's and Don'ts

**Do**

- Do put connection state at the top and counters at the bottom, always in that order.
- Do use Cascadia Mono for anything that could travel over the wire.
- Do keep exactly one filled primary action per region and let everything else be
  secondary or icon-level.
- Do pair every signal color with a badge, glyph, or text label.
- Do use hairlines and plane changes to separate regions; both are already enough.
- Do keep the viewport opaque, square, and free of overlays except selection, search,
  and the jump-to-latest control.
- Do verify new colors against all five surfaces in both themes (text ≥ 4.5:1).
- Do add a tooltip to every icon-only control and a keyboard path to every action.

**Don't**

- Don't let the accent follow the OS accent color, and don't introduce a second accent
  hue.
- Don't fill toggles, segments, or badges with the accent or a signal color.
- Don't use gradients, glows, inner shadows, or colored focus rings.
- Don't wrap dense content in cards or add table headers to the data viewport.
- Don't animate incoming frames, counters, or anything that updates more than once a
  second.
- Don't set font sizes, paddings, or corner radii as literals in XAML — use the tokens.
- Don't use `x:Uid`; use `res:Res.*` keys so the file stays readable and localizable.
- Don't hide controls to convey a disabled state; disable them with a tooltip reason.
- Don't put a second primary-colored button in the composer, toolbar, or a card.

## Window & Responsive Behavior

- Standard title bar. `ExtendsContentIntoTitleBar` stays off: the tool needs the system
  caption buttons and snap layouts to look native, and custom chrome would compete with
  the connection bar for the top edge.
- Mica (`MicaBackdrop`) is applied when `MicaController.IsSupported()`; on Windows 10 the
  window falls back to `SolidBackgroundFillColorBase`. The fallback is a supported state,
  not a broken one: verify both themes with Mica off.
- Theme: system by default, with explicit Light/Dark overrides in Settings. Theme changes
  apply live without relaunching and without losing buffer content.
- Minimum size 720 × 480 keeps the connection bar on one line and the composer usable.
- The app restores window size and position, panel widths, and the last tool shelf state.
- Snap layouts and full-screen must not break the anatomy: the composer stays at the
  bottom, the status strip stays visible, and the shelf remains docked (never floating
  into the viewport).

## Motion

Motion confirms a state change; it never decorates. Budget: 120 ms for chrome, 180 ms
for flyouts, 0 ms for data.

- Theme and accent changes: instant.
- Toggle, tab, and segment changes: 120 ms ease-out on fill and text color.
- Flyout open/close: system default (about 180 ms).
- The link LED pulse while reconnecting: 1.2 s period, opacity 1.0 → 0.4, stopped the
  moment the link settles.
- Recording indicator: steady, no pulse (a blinking record dot is a distraction next to
  live data).
- New frames: no animation, no fade-in, no slide. Scrolling is the only motion in the
  viewport.
- Honor "Animation effects: off" — replace all non-essential transitions with cuts.

## Accessibility & Input

- Target size: 28 px for toolbar controls, 32 px for primary actions and inputs, 22 px
  only for rows that are read, not pressed (rows become 32 px if they gain a click
  target).
- Focus is visible and rectangular: a 2 px system focus ring inset by 1 px on controls;
  never remove it, never recolor it.
- Keyboard: `F5` connect/disconnect, `Ctrl+K` command palette, `Ctrl+L` clear viewport,
  `Ctrl+F` search, `Ctrl+P` pause/resume stream, `Ctrl+E` export, `Ctrl+1..9` quick
  commands, `Ctrl+=`/`Ctrl+-`/`Ctrl+0` font scale, `Ctrl+↑/↓` send history, `Esc` close
  flyout/clear search.
- Screen readers: the viewport exposes rows as list items with direction, timestamp, and
  payload as text; live appends are announced only in a slow "announce" mode (off by
  default) so a fast link does not flood the reader.
- Contrast floors: 4.5:1 for text, 3:1 for marks and boundaries. The only intentional
  exceptions are the inactive LED (paired with text) and disabled controls.
- Support 100–200% text scale: chrome grows, row height may grow to 26 px, and the
  viewport keeps horizontal scroll rather than clipping payloads.

## Content & Localization

- UI copy is English in source and goes through `res:Res.*`; no string is hardcoded in
  XAML.
- Tone: terse, factual, present tense. "Connected", not "Successfully connected!".
  "Send failed", not "Oops, something went wrong".
- Numbers: thousands separators for frame counts and byte totals; binary units
  (`KB`, `MB`) for buffers; `8N1`-style setting strings are never translated or spaced.
- Hex is uppercase, byte-aligned, one space between bytes. Timestamps use
  `HH:mm:ss.fff` with a monospaced font so columns never jitter.
- Error messages state the cause and the fix: "Access denied on COM7. Close the other
  application using this port, then reconnect."

## Implementation Map

| Concern | Owner |
| --- | --- |
| Color, theme dictionaries, mono family | `src/ChingSerials.App/Styles/ThemeTokens.xaml` |
| Spacing, heights, radii, icon sizes | `src/ChingSerials.App/Styles/DesignTokens.xaml` |
| Shared control and panel styles | `src/ChingSerials.App/Styles/ControlStyles.xaml` |
| Accent pinning | Theme dictionaries (dark = `Default`, light = `Light`) overriding the `Accent*` / `TextOnAccent*` brush keys |
| Enforcement | `tests/ChingSerials.Core.Tests/UiStyleGuardTests.cs` |
| Interaction and keyboard rules | `docs/standards/winui3-and-ux.md` |

Every value proposed here either already exists as a resource or is an alias of one.
When a component needs a value that is not a token, add the token first, then the style.

## Known Gaps & Migration Status

This file describes the target system. The list below is what the code does **today**
and what must change to match. Nothing here is implied to be done.

| # | Gap | Today | Target |
| --- | --- | --- | --- |
| 1 | No accent pinning | No `Accent*` overrides in the theme dictionaries; the app follows the OS accent color in every view. | Override the six accent resource keys described in "The fixed accent". |
| 2 | Accent overuse | Roughly twenty accent-colored elements: nine filled accent buttons (connect, send, jump-to-latest, dialog primaries, quick-command actions), five solid accent selected-option chips and one accent section rule in Settings, an accent preset badge in the connection bar, accent left rules for selection/execution/active tab, and accent text in Auto-reply. `ToolbarAccentButtonStyle`, `CardActionButtonStyle`, and `FloatingPillButtonStyle` all derive from `AccentButtonStyle`. | Filled accent only for: connect/disconnect, send, and one view-level primary. Jump-to-latest becomes a 32 px accent circle with an icon only; the preset badge, card actions, and toolbar actions become neutral; the selection/execution left rules use signal colors or `on-surface`. |
| 3 | Selected options read as filled primary buttons | Settings renders the selected theme, language, font preset, and history limit as solid accent-filled chips. | `surface-toggle-on` fill + `on-surface` text at `chip`/`control` radius, matching segments and toggles. |
| 4 | Quick commands are cards | A card grid consumes the shelf and truncates payloads. | 32 px row list with name, payload preview, and hover send icon. |
| 5 | Selection color is hardcoded | `SelectedRowBackgroundBrush` is `#1A0078D4` (light) / `#2E38BDF8` (dark) — Windows blue, not a theme plane. | `surface-selected` (`#F0F1F2` / `#292929`). |
| 6 | Light-theme marker fails AA | `#64748B` on the selected row measures 4.21:1. | `#5C6C82` (5.12:1 on data, 4.73:1 on selected). |
| 7 | Light-theme recording red fails AA | `#DC2626` on the status strip measures 4.43:1. | `#C81E1E` (5.26:1 on the strip, 5.07:1 on selected). |
| 8 | Light-theme LED at 3.18:1 | `#16A34A` clears the 3:1 non-text floor but is thin for a 9 px dot. | `#15803D` (4.85:1 on chrome). |
| 9 | Light-theme timestamps use tertiary text | `on-surface-tertiary` in light measures 3.05–3.33:1 on data planes. | `on-surface-secondary` (5.65:1 minimum); tertiary stays prose-only. |
| 10 | Accent text used for prose-adjacent labels | Auto-reply labels use `AccentTextFillColorPrimaryBrush` decoratively. | Accent text only for live status and the unfilled primary label. |
| 11 | Selected frame row is marked with the accent | The selected row's 2 px left rule uses `AccentFillColorDefaultBrush`. | Signal-colored rule by direction (`signal-rx` / `signal-tx`), so selection reads as "what" and not "act". |
| 12 | Connection state sits at the bottom | The 9 px LED and the "Connected / Reconnecting / Disconnected" label live in the status strip, below the data. | LED and state label move into the connection bar beside the port readout; the status strip keeps only rates, counters, and mode indicators. |

When an item above is implemented, delete its row. When a new value is needed, add it to
the front matter and the reference tables together so the file stays lintable.
