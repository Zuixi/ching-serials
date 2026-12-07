# ADR-0005: Virtualized `ItemsRepeater` + 33 ms Batch Pump Over `RichEditBox`

- **Status**: Superseded by [ADR-0016](0016-win2d-directwrite-virtual-log-viewport.md)
- **Date**: 2026-11-28

## Context
Rendering 921600 baud serial traffic (~90 KB/s) with RX/TX colors, timestamps, ANSI SGR colors, search highlighting, and top-of-buffer eviction causes `TextBox` and `RichEditBox` in WinUI 3 to stutter, leak layout time, flicker on top-line trimming, and stall the UI thread.

## Decision
- Render frames in `ReceiveViewport` using a virtualized **`ItemsRepeater`** inside a `ScrollViewer` (paired with a lightweight `StackLayout` and `{x:Bind}` row template).
- Never push per-frame UI updates from background threads. Instead, run a **33 ms `DispatcherQueueTimer`** (`UiFrameBatcher`) that pulls delta frames `(LastRenderedSeq .. CurrentSeq]` from `IRawFrameStore` in one batch and applies bounded additions/evictions to the observable viewport collection.
- Provide first-class copy ergonomics to compensate for list virtualization: single-frame copy action, multi-frame selection + `Ctrl+C`, and "Copy all visible" command.

## Consequences
- **Positive**: Stable 30–60 FPS under 921600 baud floods, O(1) top eviction, trivial per-frame timestamps, RX/TX badges, ANSI color spans, and instant search filtering.
- **Negative / Trade-offs**: Free-form cross-row mouse-drag text selection across arbitrary half-lines is replaced by row-level selection + full-view/single-frame copy. Validate the prototype early in M3 against a 921600 loopback flood.
