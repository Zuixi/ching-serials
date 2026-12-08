# Spec 08: Receive Viewport Block (`ChingSerials.App/Blocks/ReceiveViewport`)

- **Owned Directory**: `src/ChingSerials.App/Blocks/ReceiveViewport/`
- **Related ADR**: [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md), [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md), [ADR-0016](../adr/0016-win2d-directwrite-virtual-log-viewport.md) (supersedes [ADR-0005](../adr/0005-itemsrepeater-over-richeditbox.md))

---

## 1. Scope & Non-Goals

- **Owns**:
  - Top Receive Toolbar: View Mode switcher (`Text | HEX | HEX+ASCII`), Encoding dropdown (`UTF-8 | GBK | GB18030 | ASCII`), Framing Mode pill (`Auto` / `Timeout` / `Delimiter` with custom byte parser `\n`, `\r`, `\0`, `\t`, `0xHH`, ASCII char + quick presets / `Immediate`), Timestamps toggle, Show TX Frames toggle (persisted in `AppSettings.ShowTxFrames`), ANSI Colors toggle, Pause Auto-Scroll toggle (`Ctrl+P`, **freezes UI only — never stops capture or disk recording**), compact icon-only Font & Zoom flyout (`A-` / readout / `A+` / reset / open Appearance font settings), Search toggle (`Ctrl+F`), Copy Visible, Clear (`Ctrl+L`).
  - Proactive Inline Hints (`InfoBar`, dismissible):
    - **Baud-Mismatch Hint**: Triggered via `GarbledDataDetector` when `Text` mode receives a high ratio of un-decodable / non-printable bytes (*"Seeing garbled data? Check baud rate, try UTF-8/GBK/GB18030, or switch to HEX+ASCII."*).
    - **CRLF Double-Prompt Hint**: Triggered via the allocation-free `LineEndingMismatchDetector` in `Text` mode whenever any single-line `\r\n` TX frame is followed by a duplicated shell prompt (`#`, `$`, `>`, `%` — either delimited line + identical timeout-flushed prompt, or bare canonical TTY concatenated prompts such as `# # ` / `# \r# `), observed idempotently by `SequenceId` after batch commit. Uses layered copy: when `ISessionWorkspace.SendLineEnding == LineEndingKind.CrLf`, offers a one-click **Switch to `\r`** button (persisted via the workspace's single snapshot owner); otherwise displays neutral diagnostic copy pointing to the command source without an action button. Dismiss state resets on new connections (`SessionState.Connected`), line-ending changes, or `ClearViewport`.
    - **Backpressure / Trimmed-View Pill**: Displayed subtly when `IRawFrameStore.EvictedFrameCount > 0` (*"Older frames trimmed from display — disk recording stays lossless"*).
  - Search & Filter Strip (`Ctrl+F`): a toolbar-plane row between the receive toolbar and the data surface (never a floating overlay, so nothing covers received bytes); substring/regex match toggle, case-sensitivity toggle, **Filter Mode** (show matching frames only) vs **Highlight Mode** (jump Prev/Next with match count).
  - `FrameViewProjector`: pure C# projector (unit-testable!) converting `DataFrame` + `DisplayOptions` -> `RenderedFrameItem` (using `EncodingRegistry.DecodeWithHexEscape` so invalid bytes render as `\xHH`, never `U+FFFD`). In `Text` mode, strips at most **one** trailing line break (`\r+\n`, `\n`, or `\r`, including across ANSI SGR run boundaries — collapsing preceding CRs before a trailing LF as a serial TTY `ONLCR` display heuristic rather than strict line-terminator semantics) from the rendered projection so DirectWrite never adds a phantom blank line per frame and multi-row copy never doubles newlines — while keeping `RawFrameStore`, `HEX`, `HEX+ASCII`, export, and disk recording byte-exact. For `TX` frames only, non-printable C0/DEL control bytes (other than `\t`, `\r`, `\n`) are rendered as `\xHH` after line-break trimming so sent control keys (such as `Ctrl+C` / `0x03`) stay visible without altering RX rendering or `GarbledDataDetector` counters.
  - **TX Provenance Badge (`[MCP]`)**: TX rows and Marker rows (agent notes written via `serial_log(action="note")`, rendered as `[MCP] note: ...`) set `RenderedFrameItem.ShowMcpBadge` when `DataFrame.Origin == FrameOrigin.Mcp` (read directly from the frame, zero per-tab lookup tables). RX frames never show an origin badge; manual Quick Command clicks/hotkeys are `User` and never badged.
  - `UiFrameBatcher`: 33 ms `DispatcherQueueTimer` polling delta frames from `IRawFrameStore`.
  - GPU-accelerated Direct2D / DirectWrite virtual log surface (`Rendering/LogCanvasControl` + `Rendering/LogCanvasRenderer`, backed by `Microsoft.Graphics.Win2D` `CanvasSwapChainPanel` + `CanvasSwapChain` and native WinUI vertical/horizontal `ScrollBar`s) driven by UI-free pure C# engine primitives (`Engine/LogFrameBuffer`, `Engine/LogRowHeightIndex`, `Engine/LogMatchSequenceRing`, `Engine/LogMaxWidthWindow`, `Engine/LogViewportScrollState`, `Engine/LogTextSelectionModel`, `Engine/LogColumnLayoutMetrics`, `Engine/LogFontFamilyResolver`). Renders strictly on demand via dirty-flag single-flight coalescing (`0%` idle CPU/GPU; `< 1 ms` per 50-line GPU draw), projects live 33 ms deltas off the UI thread, and releases GPU VRAM when a tab is unloaded. Viewport zoom (`Ctrl+Wheel` / `Ctrl+=` / `Ctrl+-` / `Ctrl+0` / Font flyout) scales non-wrapping buffers in `O(1)`, updates visible wrapped rows immediately while rebuilding large buffers off the UI thread, and debounces persistence to `AppSettings.ViewportFontSize` (200 ms).
  - Row wrapping policy: `Text` mode wraps prose payloads via DirectWrite `CanvasWordWrapping.Wrap` with lazy exact-height refinement in a 256-row block-sum ring deque (`LogRowHeightIndex`); `HEX` / `HEX+ASCII` keep fixed byte columns (`NoWrap`) and hand overflow to the horizontal `ScrollBar` so columns never shift.
  - First-class terminal/editor selection & copy support: arbitrary cross-row character drag selection, double-click word / triple-click line selection, `Shift+Click`, `Ctrl+A` select-all (`O(1)`), `Alt+Drag` rectangular column block selection (ideal for `HEX` and `HEX+ASCII` columns), gutter full-row selection, drag-edge auto-scrolling, right-click context menu, WYSIWYG `Ctrl+C` + metadata `Ctrl+Shift+C`, a single pooled keyboard-focusable hover-copy overlay button (`Opacity` via `BoolToOpacityConverter`, enforced by `UiStyleGuardTests.AppXaml_HoverRevealedRowActionsStayFocusable`), and "Copy Visible". Inline search match spans are highlighted directly on realized rows via DirectWrite `GetCharacterRegions`.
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
    public string TimestampText { get; init; } = string.Empty;  // "10:15:01.024" (visibility owned by LogColumnLayoutMetrics.ShowTimestamps)
    public string DirectionBadge { get; init; } = string.Empty; // "RX" / "TX" / "SYS" (or custom AliasA / AliasB in Bus Monitor)
    public bool ShowMcpBadge { get; init; }                     // v2.1 (M11): (Direction is Tx or Marker) && DataFrame.Origin == FrameOrigin.Mcp
    public string PlainText { get; init; } = string.Empty;      // Used for render fast-path, copy & search matching (Text mode trims single trailing line break)
    public bool WrapsPayload { get; init; } = true;
    public IReadOnlyList<AnsiTextRun>? AnsiRuns { get; init; }  // Non-null only in Text mode with ANSI
    public bool IsSearchMatch { get; init; }
}

// Engine/LogColumnLayoutMetrics:
//   public bool ShowTimestamps => TimestampWidth > 0.0;
//   Single source of truth for both column geometry and timestamp drawing in LogCanvasRenderer.
```

---

## 3. Core Flows

### 3.1 33 ms Batch Pump (`UiFrameBatcher`)
1. `DispatcherQueueTimer` ticks every **33 ms** (`~30 Hz`) ONLY while the session has unread frames or is connected.
2. Compares `store.LatestSequenceId` against `_lastRenderedSeq`:
   - If `IsScrollPaused` is true -> freeze the displayed buffer (only update `PendingNewCount`; schedule **zero** delta or wrap reprojections until resumed).
   - If equal -> immediate no-op (zero UI work while idle!).
   - If `store.Count == 0` -> session cleared; perform an `O(1)` empty reset on the UI thread.
   - If `store.OldestSequenceId > _lastRenderedSeq + 1` (or a TOCTOU gap is detected on `CopySince`) -> ring buffer wrapped; never project `SnapshotAll()` synchronously on the UI thread (including on `JumpToBottom`, `TogglePauseScroll`, or tab resume). Schedule a single-flight background wrap reprojection (`Task.Run` performing `SnapshotAll()`, tail slicing when unfiltered, and `ProjectAll`) deduplicated by `_activeWrapReprojectId` so repeated 33 ms ticks never starve an in-flight wrap catch-up. User-initiated search/display reprojections do not block incremental live ticks and supersede any earlier wrap catch-up.
   - Otherwise -> pull up to `500` delta frames via `store.CopySince(_lastRenderedSeq, _scratchList, maxCount: 500)` and project off the UI thread.
3. Project each delta frame via `FrameViewProjector.Project(frame, displayOptions, searchOptions)`.
4. Append matching `RenderedFrameItem`s **strictly in `SequenceId` (host arrival) order** to `LogFrameBuffer`, and evict head items in `O(1)` when count exceeds `MaxBufferedFrames` (up to 100,000). **Ordering invariant**: `ReceiveViewport` MUST NEVER sort or reorder items by `Timestamp` (in Dual-Port Bus Monitor tabs, Channel A and Channel B read completions may exhibit sub-millisecond `Timestamp` inversions while `SequenceId` stays strictly monotonic for `CopySince(_lastRenderedSeq)`).
5. **Auto-Scroll**:
   - Owned by the deterministic, UI-free `Engine/LogViewportScrollState` (`Following` / `Anchored` / `Frozen`). Because the viewport owns its scroll offset directly, ring-buffer head eviction subtracts the exact evicted height from `VerticalOffset` atomically (zero jump, zero WinUI `ScrollPresenter` anchor contention), and above-viewport DirectWrite height refinements adjust `VerticalOffset` identically.
   - Any upward wheel, scrollbar drag up, `PageUp`/`Home`, or **starting a drag text selection** immediately transitions `Following` -> `Anchored` so incoming serial streams never slide lines out from under the user's cursor. Scrolling back down within `StickyThreshold` (`max(24, ViewportFontSize * 2.5)` DIPs) re-locks `Following` cleanly on settle.
   - `Anchored` and `Frozen` both show the floating jump-to-latest control, whose tooltip and accessible name read `"Jump to latest (N new frames)"`; `Frozen` accumulates `N` without rendering new frames into view. Pause freezes UI only — capture and disk recording continue. Resuming Pause or clicking Jump-to-latest snaps to bottom in `O(1)` and returns to `Following`.

### 3.2 Lossless Mode / Encoding / Filter Switch & 3-Tier `DisplayOptions` Dispatch
- `ReceiveViewportViewModel` follows strict unidirectional data flow over a single `_appliedDisplayOptions` snapshot (every display-option property reads `_appliedDisplayOptions` in `O(1)`; all `DisplayOptions`-backed toolbar controls — `ViewMode`, `Encoding` via `StableDropdown.ItemSelectedCommand`, `ShowTimestamps`, `ShowTxFrames`, `ParseAnsiColors`, and `BusChannelFilter` — use `Command` + `Mode=OneWay`, and programmatic setters only forward intent to `_workspace.UpdateDisplayOptions`, never mutating local state ahead of workspace confirmation). Incoming `DisplayOptionsChanged` events diff `_appliedDisplayOptions` against the latest `_workspace.DisplayOptions` and dispatch to the minimum cost tier:
  - **Tier 0 — Pure presentation (`ShowTimestamps`, `FontSize`, `FontFamily`)**: **zero** `RawFrameStore.SnapshotAll()` or buffer reprojection. Emits one `DisplayConfigurationChanged` event per multi-field `UpdateDisplayOptions` call (and coalesces multiple queued background-thread updates before UI drain) to `LogCanvasControl`:
    - `HEX`/`HEX+ASCII` (non-wrapping) updates in strict `O(1)` via payload-relative `LogMaxWidthWindow` and affine height scaling, with **100% DirectWrite layout cache hit** on gutter toggles (`ShowTimestamps` / bus alias widths).
    - `Text` (wrapping) guards height work on `typographyChanged || |Delta(PayloadWrapWidth)| >= 1.0`: `<= 2,000` rows perform a synchronous estimated height pass without flushing the DirectWrite layout cache; `> 2,000` rows schedule a deferred async height rebuild off the UI thread (with reload convergence if the tab unloads mid-rebuild). In both cases, visible rows re-wrap lazily on the next GPU frame via per-entry `MaxWidth` validation in `CanvasTextLayoutCache`.
  - **Tier 1 — Row filtering (`ShowTxFrames`, `BusChannelFilter`)**: background `Task.Run` reprojection preserving selection (`clearSelection: false`).
  - **Tier 2 — Text representation (`ViewMode`, `Encoding`, `ParseAnsiColors`)**: background `Task.Run` reprojection clearing selection (`clearSelection: true`). When `ViewMode` flips wrapping (`Text <-> HEX/HEX+ASCII`), `LogHeightRebuildPolicy` selects `ModeTransitionPendingReproject` and skips any pre-reproject synchronous height rebuild on the soon-to-be-replaced rows; heights are rebuilt once by the subsequent `NotifyBufferReplaced`.
- Whenever `SearchFilterOptions` changes (debounced 150 ms for search typing), re-projects on a background `Task.Run` (preserving selection) and swaps into `LogFrameBuffer` on the UI thread.
- Switching `Text <-> HEX` also calls `session.UpdateFraming(session.FramingOptions, newViewMode)` so **Smart Default Framing** adapts automatically when `FramingMode == Auto`.

### 3.3 GPU DirectWrite Rendering & Search/Selection Highlighting
- `LogCanvasRenderer` caches 256–512 DirectWrite `CanvasTextLayout` objects in a viewport-scaled LRU pool (disposing evicted layouts immediately), pre-caches constant `RX`/`TX`/`SYS`/`[MCP]` badge layouts, and draws strictly visible rows on demand.
- ANSI SGR styles (`SetColor`, `SetFontWeight`, `SetUnderline`) are applied once when a layout enters the LRU cache; inline search match highlights (`CompiledSearchFilter.FindMatchSpans`) and `SequenceId`-anchored stream/column/full-row selection rectangles are drawn via `CanvasTextLayout.GetCharacterRegions`.

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **921600 baud continuous flood (thousands of frames/sec)** | Batcher caps pull at 500 frames per 33 ms tick; if `RawFrameStore` jumps ahead of `_lastRenderedSeq`, skips already-evicted frames cleanly so UI never falls behind permanently. |
| **Invalid Regex typed into Search box** | Catch `RegexParseException`, highlight Search box border subtly with inline error tooltip, keep previous valid results without crashing. |
| **Single huge frame (4096 bytes) in HEX+ASCII mode** | Renders cleanly with monospace 16-byte rows (`0000: 48 65 ... | He...`) without wrapping; the viewport scrolls horizontally and `LogRowHeightIndex` virtualizes height smoothly. |
| **Copying selected rows in Text vs HEX mode** | Copies `PlainText` (or `[Timestamp] [Dir] PlainText` when timestamps are enabled) joined by `Environment.NewLine`; strips ANSI escape sequences and single trailing line breaks on copy so multi-row copies never insert double blank lines. |
| **NUL bytes (`0x00`) in Text mode** | `EncodingRegistry.DecodeWithHexEscape` replaces `0x00` with `\x00` so `TextBlock` never truncates the rest of the frame. |
| **Clear viewport while File Recording is active** | Clears `RawFrameStore` and UI rows, displays a subtle toast/status hint confirming recording continues uninterrupted. |

---

## 5. Threading & Performance Budget

- **Frame rate**: Maintain `>= 30 FPS` interactive responsiveness under a sustained 921600 baud loopback flood.
- **Memory**: Flat plateau after the configured buffer limit (zero leaked `CanvasDevice.DeviceLost` subscriptions, GPU swap chains, or `CanvasTextLayout` objects across tab unload/reload/close).
- **Zero per-frame UI dispatch**: Strictly pull-based on the 33 ms timer.

---

## 6. Acceptance Criteria & Tests

- **Unit Tests (`Core.Tests` or Projector tests)**:
  - `FrameViewProjector` accurately projects `Text` (UTF-8 & GBK), `HEX`, `HEX+ASCII`, ANSI parsed vs stripped, and search/filter matching (plain, case-sensitive, regex, invalid regex).
- **Prototype / Soak Verification (M3 Gate)**:
  - Drive `ReceiveViewport` with `LoopbackSerialTransport` pumping `92 KB/s` for 60 seconds:
    - UI scrolls smoothly, pause-scroll works immediately, `Ctrl+F` filter stays responsive, switching `Text -> HEX -> HEX+ASCII -> GBK` re-renders existing frames losslessly, memory stabilizes once ring buffer fills.
