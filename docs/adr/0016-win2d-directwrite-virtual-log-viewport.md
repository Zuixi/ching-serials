# ADR-0016: GPU-Accelerated Direct2D / DirectWrite Virtual Log Viewport (Win2D)

- **Status**: Accepted (supersedes [ADR-0005](0005-itemsrepeater-over-richeditbox.md))
- **Date**: 2026-12-07

## Context

[ADR-0005](0005-itemsrepeater-over-richeditbox.md) selected a virtualized WinUI 3 `ItemsRepeater` + `ScrollView` over `RichEditBox` so 921600 baud serial streams would not stall the UI thread. Production usage and four rounds of stabilization exposed two structural ceilings in the `ItemsRepeater` approach:

1. **Broken cross-row text selection**: Each row rendered its payload inside an isolated `<TextBlock IsTextSelectionEnabled="True">`. WinUI `TextBlock` selection cannot cross row boundaries, and `TextBlock` consumed `PointerPressed` before the row container received it, breaking multi-row selection across the payload column as well.
2. **XAML visual-tree churn & scroll-anchor contention under burst traffic**: Above 48 frames per 33 ms tick (~1,450 lines/sec), `BulkObservableCollection` fell back to `CollectionChangedAction.Reset`, tearing down and re-binding ~50 realized rows (~600–800 XAML elements) while `ScrollView` and `StackLayout` adjusted offsets independently of ring-buffer head eviction. Supporting up to `100,000` buffered frames magnified layout estimation drift and scroll-thumb latency.

## Decision

1. **Replace `ItemsRepeater` + `ScrollView` in `ReceiveViewport` with a GPU-accelerated Direct2D / DirectWrite virtual log viewport (`LogCanvasControl` + `LogCanvasRenderer`) backed by `Microsoft.Graphics.Win2D` (`1.3.2`, MIT)**:
   - Host a single `CanvasSwapChainPanel` + `CanvasSwapChain` paired with native WinUI vertical and horizontal `ScrollBar`s and one pooled, keyboard-focusable hover-copy overlay `Button`.
   - Render strictly on demand via single-flight dirty-flag coalescing (0% CPU/GPU when idle; `< 1 ms` per 50-line GPU frame under 921600 baud / USB-CDC bursts), with a dynamic 256–512 entry `CanvasTextLayout` LRU cache (scaled to `3x` visible rows so 4K/high-density monitors never thrash) and pre-cached DirectWrite layouts for standard `RX`/`TX`/`SYS`/`[MCP]` badges.
   - Re-entrantly detach GPU resources (`CanvasSwapChain`, `CanvasTextLayout` LRU cache, `CanvasTextFormat` descriptors, and the process-shared `CanvasDevice.DeviceLost` subscription) on `Unloaded`, and dispose deterministically when the per-tab DI scope disposes `ReceiveViewportView` (`IDisposable`), so inactive and closed tabs hold zero GPU VRAM and zero strong references from `CanvasDevice`.
   - Expose UI Automation `ITextProvider` / `ITextRangeProvider` (`LogCanvasAutomationPeer` + `LogCanvasTextRangeProvider`, including screen-to-local `RangeFromPoint` and visible-row `GetBoundingRectangles`) directly over `LogFrameBuffer` so screen readers (Narrator, NVDA) can read visible lines, document ranges, and selections without per-row XAML trees.
   - Resolve the primary monospace font family to a single installed family name via `CanvasTextFormat.GetSystemFontFamilies()` before calling DirectWrite (avoiding XAML comma-separated font-stack fallback failures), while relying on Windows DirectWrite for native ClearType, DPI scaling, and CJK/Unicode glyph fallback.
2. **Move all buffering, height indexing, scrolling, search-match indexing, and selection state into UI-free pure C# engine classes** under `src/ChingSerials.App/Blocks/ReceiveViewport/Engine/` (unit-tested in `ChingSerials.Core.Tests`), and offload live 33 ms delta frame projection (decode / HEX / ANSI / regex) to a single-flight background worker so the UI thread performs zero per-frame text parsing:
   - `LogFrameBuffer`: `O(1)` ring-buffer deque + `O(log N)` `SequenceId` binary search (replaces `BulkObservableCollection`).
   - `LogRowHeightIndex`: circular 256-row block ring backed by an L1-cache-resident flat binary segment tree (`double[2*K]` + `int[2*K]`) and an exact affine height transform (`raw * scale + bias`): strict `O(1)` `GetHeight`/`Locate` and `ScaleByLineHeight` (instant `O(1)` zoom across 100,000+ non-wrapping rows, plus instant visual scale + background `Task.Run` height rebuild for large wrapped buffers); strict worst-case `O(log(N / 256))` (~9–18 tree ops, zero dirty flags, zero offset drift) for `Append`, `EvictHead`, `UpdateHeight`, `GetRowTopY`, and `FindRowAtY` plus a bounded `<= 256`-row intra-block scan.
   - `LogMatchSequenceRing`: circular `long[]` ring of matching `SequenceId`s providing `O(added + evicted)` zero-allocation incremental search tracking and `O(log M)` active-match navigation across head evictions, paired with atomic delta catch-up after background reprojection so live streams never flicker.
   - `LogViewportScrollState`: deterministic intent-driven `Following` / `Anchored` / `Frozen` state machine with exact head-eviction offset subtraction and drag-to-anchor live-stream protection.
   - `LogTextSelectionModel`: `SequenceId`-anchored logical selection supporting arbitrary cross-row stream selection, double-click word, triple-click line, `Shift+Click`, `Ctrl+A`, `Alt+Drag` rectangular column block selection (for `HEX`/`HEX+ASCII`), gutter full-row selection, eviction clamping, and WYSIWYG (`Ctrl+C`) + metadata (`Ctrl+Shift+C`) clipboard extraction.
3. **Keep `ChingSerials.Core` strictly free of Win2D**: Add `Microsoft.Graphics.Win2D` and `Microsoft.Graphics.Canvas` to `ArchitectureGuardTests` forbidden Core prefixes and record MIT attribution in `THIRD-PARTY-NOTICES.md`. Retain the 33 ms `FrameBatchPumpEngine` pull loop and `RawFrameStore` unchanged.

## Consequences

- **Positive**: Arbitrary cross-row character selection, `Alt+Drag` column block selection, inline search keyword highlighting, `< 1 ms` GPU frame draws, zero UI-thread decoding/regex stalls during floods, instant `O(1)` zoom & non-blocking async height rebuilds, strict worst-case `O(log(N / 256))` height/Y indexing up to `100,000` frames, `O(added + evicted)` search-match tracking, native DirectWrite ClearType + CJK fidelity, and full UIA `ITextProvider` screen-reader access.
- **Negative / Trade-offs**: Adds `Microsoft.Graphics.Win2D` (`1.3.2`, ~2.78 MB uncompressed native/managed payload in `win-x64` self-contained output) and moves row height indexing, scrolling, and accessibility peer (`ITextProvider`) responsibilities into `ReceiveViewport/Engine` and `ReceiveViewport/Rendering`.
