# Spec 08: Receive Viewport Block (`ChingSerials.App/Blocks/ReceiveViewport`)

- **Owned Directory**: `src/ChingSerials.App/Blocks/ReceiveViewport/`
- **Related ADR**: [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md), [ADR-0005](../adr/0005-itemsrepeater-over-richeditbox.md), [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - Top Receive Toolbar: View Mode switcher (`Text | HEX | HEX+ASCII`), Encoding dropdown (`UTF-8 | GBK | GB18030 | ASCII`), Framing Mode pill (`Auto` / `Timeout` / `Delimiter` with custom byte parser `\n`, `\r`, `\0`, `\t`, `0xHH`, ASCII char + quick presets / `Immediate`), Timestamps toggle, Show TX Frames toggle (persisted in `AppSettings.ShowTxFrames`), ANSI Colors toggle, Pause Auto-Scroll toggle (`Ctrl+P`, **freezes UI only — never stops capture or disk recording**), compact icon-only Font & Zoom flyout (`A-` / readout / `A+` / reset / open Appearance font settings), Search toggle (`Ctrl+F`), Copy Visible, Clear (`Ctrl+L`).
  - Proactive Inline Hints (`InfoBar`, dismissible):
    - **Baud-Mismatch Hint**: Triggered via `GarbledDataDetector` when `Text` mode receives a high ratio of un-decodable / non-printable bytes (*"Seeing garbled data? Check baud rate, try UTF-8/GBK/GB18030, or switch to HEX+ASCII."*).
    - **Backpressure / Trimmed-View Pill**: Displayed subtly when `IRawFrameStore.EvictedFrameCount > 0` (*"Older frames trimmed from display — disk recording stays lossless"*).
  - Search & Filter Strip (`Ctrl+F`): a toolbar-plane row between the receive toolbar and the data surface (never a floating overlay, so nothing covers received bytes); substring/regex match toggle, case-sensitivity toggle, **Filter Mode** (show matching frames only) vs **Highlight Mode** (jump Prev/Next with match count).
  - `FrameViewProjector`: pure C# projector (unit-testable!) converting `DataFrame` + `DisplayOptions` -> `RenderedFrameItem` (using `EncodingRegistry.DecodeWithHexEscape` so invalid bytes render as `\xHH`, never `U+FFFD`). In `Text` mode, strips at most **one** trailing line break (`\r\n`, `\n`, or `\r`, including across ANSI SGR run boundaries) from the rendered projection so WinUI `TextBlock` never adds a phantom blank line per frame and multi-row copy never doubles newlines — while keeping `RawFrameStore`, `HEX`, `HEX+ASCII`, export, and disk recording byte-exact. For `TX` frames only, non-printable C0/DEL control bytes (other than `\t`, `\r`, `\n`) are rendered as `\xHH` after line-break trimming so sent control keys (such as `Ctrl+C` / `0x03`) stay visible without altering RX rendering or `GarbledDataDetector` counters.
  - **TX Provenance Badge (`[MCP]`)**: TX rows and Marker rows (agent notes written via `serial_log(action="note")`, rendered as `[MCP] note: ...`) set `RenderedFrameItem.ShowMcpBadge` when `DataFrame.Origin == FrameOrigin.Mcp` (read directly from the frame, zero per-tab lookup tables). RX frames never show an origin badge; manual Quick Command clicks/hotkeys are `User` and never badged.
  - `UiFrameBatcher`: 33 ms `DispatcherQueueTimer` polling delta frames from `IRawFrameStore`.
  - Virtualized `ItemsRepeater` + WinUI 3 `ScrollView` (`ScrollPresenter`) with smart sticky-bottom auto-scroll + a floating jump-to-latest control (32 px accent circle, icon only) when scrolled up; the unread count rides in its tooltip and accessible name so the data plane never grows a label. Timestamp, direction badge, and payload columns inherit `FramesScrollView.FontSize` and `FramesScrollView.FontFamily` directly so font size and family changes apply in `O(1)` without re-projecting frames or wrapping `ItemsRepeater`. Viewport zoom (`Ctrl+Wheel` / `Ctrl+=` / `Ctrl+-` / `Ctrl+0` / Font flyout) updates the active tab immediately and debounces persistence to `AppSettings.ViewportFontSize` (200 ms) so sibling tabs stay synchronized and the size persists across restarts.
  - Row wrapping policy: `Text` mode wraps prose payloads; `HEX` / `HEX+ASCII` keep fixed byte columns (`NoWrap`) and hand overflow to horizontal scrolling so columns never shift. `RenderedFrameItem.WrapsPayload` carries the decision (UI-free, unit-testable) and `BoolToTextWrappingConverter` maps it in XAML.
   - Ergonomic copy support: per-row copy button revealed on row hover, row selection, or keyboard focus (quiet by default), multi-row selection + `Ctrl+C`, and "Copy Visible" action. The reveal is an opacity fade (`BoolToOpacityConverter`), never `Visibility`: collapsing the button would drop it out of the tab order and reflow the payload column on every hover. Enforced by `UiStyleGuardTests.AppXaml_HoverRevealedRowActionsStayFocusable`.
- **Does NOT own**: Raw frame buffering (owned by `RawFrameStore` in Core) or disk recording (owned by `FileRecorderTap`).

---

## 2. Internal Architecture & Contracts

```csharp
// DisplayOptions is defined in ChingSerials.App.Shell so blocks stay decoupled.
namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed record SearchFilterOptions(
    string Query = "",
    bool IsFilterMode = false, // true = hide non-matching frames; false = highlight & jump
    bool CaseSensitive = false,
    bool UseRegex = false);

public sealed class RenderedFrameItem
{
    public long SequenceId { get; init; }
    public FrameDirection Direction { get; init; }
    public byte ChannelId { get; init; }                        // v2.0 (M9): 0 = Default, 1 = Channel A, 2 = Channel B
    public string TimestampText { get; init; } = string.Empty;  // "10:15:01.024"
    public bool ShowTimestamp { get; init; } = true;
    public string DirectionBadge { get; init; } = string.Empty; // "RX" / "TX" / "SYS" (or custom AliasA / AliasB in Bus Monitor)
    public bool ShowMcpBadge { get; init; }                     // v2.1 (M11): (Direction is Tx or Marker) && DataFrame.Origin == FrameOrigin.Mcp
    public string PlainText { get; init; } = string.Empty;      // Used for render fast-path, copy & search matching (Text mode trims single trailing line break)
    public IReadOnlyList<AnsiTextRun>? AnsiRuns { get; init; }  // Non-null only in Text mode with ANSI
    public bool IsSearchMatch { get; set; }
    public bool IsSelected { get; set; }
}
```

---

## 3. Core Flows

### 3.1 33 ms Batch Pump (`UiFrameBatcher`)
1. `DispatcherQueueTimer` ticks every **33 ms** (`~30 Hz`) ONLY while the session has unread frames or is connected.
2. Compares `store.LatestSequenceId` against `_lastRenderedSeq`:
   - If equal -> immediate no-op (zero UI work while idle!).
   - If `store.Count == 0` or `store.OldestSequenceId > _lastRenderedSeq` -> session cleared or wrapped completely; reset viewport collection and rebuild from `store.SnapshotAll()`.
   - Otherwise -> pull up to `500` delta frames via `store.CopySince(_lastRenderedSeq, _scratchList, maxCount: 500)`.
3. Project each delta frame via `FrameViewProjector.Project(frame, displayOptions, searchOptions)`.
4. Append matching `RenderedFrameItem`s **strictly in `SequenceId` (host arrival) order** to `BulkObservableCollection`, and trim head items when count exceeds `MaxBufferedFrames` (e.g., 10,000). **Ordering invariant**: `ReceiveViewport` MUST NEVER sort or reorder items by `Timestamp` (in Dual-Port Bus Monitor tabs, Channel A and Channel B read completions may exhibit sub-millisecond `Timestamp` inversions while `SequenceId` stays strictly monotonic for `CopySince(_lastRenderedSeq)`).
5. **Auto-Scroll**:
   - Owned by `Controls/AutoScrollController` (backed by the unit-tested, UI-free `Controls/AutoScrollStateMachine`), an **intent-driven** three-state machine over WinUI 3 `ScrollView`: `Following` (pinned to the newest frame), `Anchored` (user parked elsewhere, jump control visible), `Frozen` (explicit Pause). Distance-to-bottom geometry alone MUST NOT drive the state, because a batch append grows `ScrollableHeight` under a stationary viewport and would otherwise read as "the user scrolled up" — that race is what silently disabled auto-follow at high throughput.
   - Ground-truth interaction intent comes directly from `ScrollView.State` (`Idle` / `Interaction` / `Inertia` / `Animation`), `IScrollController.IsScrollingWithMouseChanged` on `ScrollPresenter.VerticalScrollController` (mouse scrollbar thumb/track/button drags), `ScrollView.ScrollTo` `CorrelationId`s paired with `ScrollView.ScrollCompleted`, and `ScrollView.ExtentChanged` (plus `SizeChanged` for viewport resizes). `_lastObservedOffset` only records actual observed offsets (never future `ScrollTo` targets). Layout-induced offset shifts (ring-buffer head eviction paired with tail append, collection reset/reproject, or window shrink) are absorbed rather than mistaken for upward user scroll, while any upward user gesture immediately transitions `Following` -> `Anchored`.
   - While `Anchored`, only a **downward** gesture returning within the sticky threshold of the bottom (`max(24, ViewportFontSize * 2.5)` DIPs) latches during `Interaction` / `IsScrollingWithMouse` / `Inertia` / `Animation` and transitions `Anchored` -> `Following` + pin when the gesture settles (or immediately on downward wheel / `End` when already clamped at the bottom), so a gentle upward scroll (< threshold) never snaps back down, pinning never fights an active scrollbar drag, and streaming growth before release does not defeat re-locking. Clicking the jump control cancels inertia and pins immediately.
   - While `Following`, each 33 ms batch that appended frames pins to the bottom via `ScrollView.ScrollTo(..., ScrollingAnimationMode.Disabled)`, coalesced onto a `Low`-priority `DispatcherQueue` pass (no forced `UpdateLayout()` at 30 Hz), with a constant bottom inset on `FramesRepeater` so toggling the jump control never shifts the scrollbar track. Explicit user pins (`RequestPin` / resuming from `Frozen`) enqueue at `Normal` priority and arm bounded layout-mutation protection so `ItemsRepeater` `Reset` / head-eviction offset shifts under high-throughput floods cannot immediately revert `Following` back to `Anchored`, while real user upward gestures still cancel immediately.
   - `Anchored` and `Frozen` both show the floating jump-to-latest control, whose tooltip and accessible name read `"Jump to latest (N new frames)"`; `Frozen` accumulates `N` without rendering new frames into view. Pause freezes UI only — capture and disk recording continue (see ADR-0005). Resuming Pause -> `Following` + pin.

### 3.2 Lossless Mode / Encoding / Filter Switch
- Whenever `DisplayOptions` or `SearchFilterOptions` changes (debounced 150 ms for search typing):
  1. Take `store.SnapshotAll()`.
  2. Re-project all frames on a background `Task.Run` (keeps UI snappy even with 10,000 frames!).
  3. Swap into the virtualized `ItemsRepeater` items source on the UI thread and preserve scroll anchor / bottom lock.
- Switching `Text <-> HEX` also calls `session.UpdateFraming(session.FramingOptions, newViewMode)` so **Smart Default Framing** adapts automatically when `FramingMode == Auto`!

### 3.3 ANSI & Search Highlight Rendering
- Use a lightweight attached behavior on the row's `TextBlock` (`Inlines`) that renders `AnsiTextRun`s + search highlight spans only when the item is realized by `ItemsRepeater` (and clears/reuses `Inlines` cleanly on element recycling!).
- When `AnsiRuns == null` (HEX mode, HEX+ASCII mode, or plain ASCII lines with no `\x1b`), bind `Text="{x:Bind PlainText}"` directly with **zero `Run` allocations** — massive performance win for 95% of frames!

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **921600 baud continuous flood (thousands of frames/sec)** | Batcher caps pull at 500 frames per 33 ms tick; if `RawFrameStore` jumps ahead of `_lastRenderedSeq`, skips already-evicted frames cleanly so UI never falls behind permanently. |
| **Invalid Regex typed into Search box** | Catch `RegexParseException`, highlight Search box border subtly with inline error tooltip, keep previous valid results without crashing. |
| **Single huge frame (4096 bytes) in HEX+ASCII mode** | Renders cleanly with monospace 16-byte rows (`0000: 48 65 ... | He...`) without wrapping; the viewport scrolls horizontally and `ItemsRepeater` virtualizes height smoothly. |
| **Copying selected rows in Text vs HEX mode** | Copies `PlainText` (or `[Timestamp] [Dir] PlainText` when timestamps are enabled) joined by `Environment.NewLine`; strips ANSI escape sequences and single trailing line breaks on copy so multi-row copies never insert double blank lines. |
| **NUL bytes (`0x00`) in Text mode** | `EncodingRegistry.DecodeWithHexEscape` replaces `0x00` with `\x00` so `TextBlock` never truncates the rest of the frame. |
| **Clear viewport while File Recording is active** | Clears `RawFrameStore` and UI rows, displays a subtle toast/status hint confirming recording continues uninterrupted. |

---

## 5. Threading & Performance Budget

- **Frame rate**: Maintain `>= 30 FPS` interactive responsiveness under a sustained 921600 baud loopback flood.
- **Memory**: Flat plateau after 10,000 buffered frames (zero leaked `TextBlock` `Run` references or event subscriptions on `ItemsRepeater` element recycling).
- **Zero per-frame UI dispatch**: Strictly pull-based on the 33 ms timer.

---

## 6. Acceptance Criteria & Tests

- **Unit Tests (`Core.Tests` or Projector tests)**:
  - `FrameViewProjector` accurately projects `Text` (UTF-8 & GBK), `HEX`, `HEX+ASCII`, ANSI parsed vs stripped, and search/filter matching (plain, case-sensitive, regex, invalid regex).
- **Prototype / Soak Verification (M3 Gate)**:
  - Drive `ReceiveViewport` with `LoopbackSerialTransport` pumping `92 KB/s` for 60 seconds:
    - UI scrolls smoothly, pause-scroll works immediately, `Ctrl+F` filter stays responsive, switching `Text -> HEX -> HEX+ASCII -> GBK` re-renders existing frames losslessly, memory stabilizes once ring buffer fills.
