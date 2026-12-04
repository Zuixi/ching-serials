# ADR-0012: Off-Thread ScottPlot 5 Waveform Host & Explicit `ScottPlot`/`SkiaSharp` Dependencies

- **Status**: Accepted (amends [ADR-0007](0007-waveform-split-viewport-and-scottplot5.md) §2)
- **Date**: 2026-12-04

## Context

[ADR-0007](0007-waveform-split-viewport-and-scottplot5.md) adopted `ScottPlot.WinUI` (`WinUIPlot`) for the center split-pane waveform viewport. Profiling high-frequency serial telemetry under issue #7 (`[WinUI] Drag-and-drop (tab/split-view) lag and unresponsive during high-frequency serial log streaming`) revealed three architectural defects in `ScottPlot.WinUI.WinUIPlot` and its underlying `SkiaSharp.Views.Windows.SKXamlCanvas`:

1. **Synchronous UI-Thread Rasterization Without Coalescing**: `SKXamlCanvas.Invalidate()` enqueues a `DispatcherQueuePriority.Normal` paint callback with zero single-flight coalescing and runs CPU Skia rasterization directly on the WinUI UI thread. With 16 auto-discovered channels at 10,000 samples/channel, a single paint takes 15–40 ms; combined with 33 ms live ticks, raw 125–1000 Hz `PointerMoved` crosshair refreshes, and 60 Hz `WaveformSplitter` resizes, Skia saturates the UI thread (826–1,057 ms/s), drops UI rendering to 7–29 FPS, and starves `DispatcherQueuePriority.Low` work for 2–8+ seconds.
2. **Synchronous `WriteableBitmap` Reallocation on Every Layout Resize**: `SKXamlCanvas.OnSizeChanged` synchronously reallocates its backing `WriteableBitmap` and redraws on every `GridSplitter` `ManipulationDelta`, compounding UI-thread stalls during split-view drags.
3. **Unused WinUI Wrapper Dependencies**: Once `WinUIPlot` is replaced by a purpose-built off-thread host, `ScottPlot.WinUI` only pulls unused wrapper assemblies (`ScottPlot.WinUI.dll` and `SkiaSharp.Views.WinUI`, including `SKXamlCanvas`) while `ScottPlot` itself already provides the plotting engine (`Plot`, `Multiplot`, `SignalXY`, `UserInputProcessor`) and `SkiaSharp` provides `SKSurface` + `SkiaSharp.NativeAssets.Win32`.

## Decision

1. **Replace `ScottPlot.WinUI.WinUIPlot` With an Off-Thread Single-Flight Host (`AsyncWaveformPlotControl` + `WaveformRenderWorker`)**:
   - Keep `ScottPlot` 5's `Plot`, `Multiplot`, `SignalXY`, per-channel `IYAxis` model, and `UserInputProcessor` (preserving all core plotting semantics settled in [ADR-0007](0007-waveform-split-viewport-and-scottplot5.md)).
   - Exclusively own `ScottPlot.Plot`, `UserInputProcessor`, `WaveformPlotSurfaceState`, and `SKSurface` on a single dedicated background render worker (`WaveformRenderWorker`) per waveform control. All data copies (`IWaveformEngine.CopyOrderedWindow`), axis updates, pan/zoom input actions, PNG exports, crosshair binary searches, and Skia rasterization execute off the UI thread with single-flight coalescing.
   - Present completed BGRA8888 frames to a reused WinUI `WriteableBitmap` via a worker-owned double buffer, deferring bitmap reallocation during active `WaveformSplitter` drags while letting GPU `Image Stretch="Fill"` keep 60 FPS visual continuity.
   - Render the hover crosshair as a GPU-composited XAML `Line` overlay mapped from an immutable `PlotFrameSnapshot` published after each frame, performing zero Skia repaints and acquiring zero locks on the UI thread during hover.
2. **Replace Dead `ScottPlot.WinUI` Reference With Explicit Direct Dependencies (`ScottPlot` + `SkiaSharp`)**:
   - Remove `ScottPlot.WinUI` from `Directory.Packages.props` and `src/ChingSerials.App/ChingSerials.App.csproj`.
   - Declare explicit direct CPM references to `ScottPlot` (`5.1.59`, MIT) and `SkiaSharp` (`3.119.0`, MIT) in `ChingSerials.App` (and `ChingSerials.App.Tests` for direct worker/surface unit tests). `ChingSerials.Core` and `ChingSerials.Core.Tests` remain strictly free of `ScottPlot` and `SkiaSharp` (`ArchitectureGuardTests`).

## Consequences

- **Positive**: UI thread stays locked at 60 FPS (~0.5–2 ms normal/low dispatcher latency, zero `Low`-priority starvation) during 16-channel streaming, continuous split-view dragging, tab reordering, and 125 Hz pointer sweeps; removes dead `ScottPlot.WinUI` / `SkiaSharp.Views.WinUI` payload; eliminates the uninitialized `WinUIPlotMenu.AppWindow` null-reference crash by providing a localized right-click `MenuFlyout`; makes the render worker and surface state directly unit-testable.
- **Negative / Trade-offs**: `ChingSerials.App/Blocks/Waveform/` owns ~1,200 lines of WinUI plot-host and worker orchestration code rather than delegating to `ScottPlot.WinUI`; PNG export excludes the transient hover crosshair overlay; pan/zoom carries ~1 frame (~16 ms) of async pipeline latency.
