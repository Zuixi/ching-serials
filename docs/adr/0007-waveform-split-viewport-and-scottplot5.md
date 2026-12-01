# ADR-0007: Center Split-Pane Waveform Viewport & ScottPlot 5 Rendering Engine

- **Status**: Accepted
- **Date**: 2026-12-01

## Context

Early architecture notes ([architecture.md](../architecture.md)) tentatively listed `WaveformPanel` alongside `QuickCommandsPanel` inside the collapsible right-hand `ToolShelf` (`320 px` default width, `560 px` max). During v2.0 design and peer review, four constraints became clear:

1. **Horizontal Aspect Ratio & Simultaneous Log Correlation**: PID tuning, motor control, and sensor bring-up require wide horizontal time axes while simultaneously watching raw RX/TX frames and sending parameter tweaks from `SendComposer` or `QuickCommands`. Squeezing a multi-channel time-series plot into a `320 px` vertical drawer degrades readability and hides `ToolShelf` controls needed during tuning.
2. **Sibling Block Isolation (`ArchitectureGuardTests`)**: `ArchitectureGuardTests.AppUiBlocksAndPanels_DoNotReferenceEachOtherDirectly` enforces that directories under `Blocks/*` and `Panels/*` never reference each other's namespaces. Embedding waveform UI inside `Blocks/ReceiveViewport` would either bloat `ReceiveViewport` beyond our 700-line file budget or violate block boundaries.
3. **Mixed-Magnitude Channels & Irregular Sample Timing**: Embedded telemetry mixes channels of vastly different scales (e.g., `--demo` emits `SEQ=15000`, `V=3.31V`, `T=42.5C`; FOC controllers emit `Id=0.05A` alongside `RPM=3000`) and arrives at irregular wall-clock intervals for text logs vs. uniform kHz bursts for binary frames. A single shared Y-axis squashes small signals flat, and fixed-period `DataStreamer` indexing distorts irregular text timestamps.
4. **High-Throughput Binary Framing & Stream Discontinuity**: `VOFA+ JustFloat` frames (`float32[]` terminated by `0x00, 0x00, 0x80, 0x7F`) can contain `0x0A` bytes split across `PortSession`'s text-mode `\n` framer, drop partial chunks under extreme `DropOldest` backpressure, or produce `NaN` / `±Infinity` values on baud mismatch that break chart auto-scaling.

## Decision

1. **Center Vertical Split Layout (`Blocks/Waveform` Hosted by `WorkbenchHost` / `BusMonitorHost`)**:
   - Supersedes the initial `ToolShelf` placement sketch for waveform plotting: `src/ChingSerials.App/Blocks/Waveform/` is an independent peer UI block (`ChingSerials.App.Blocks.Waveform`), **not** an `IToolPanel` in the right drawer and **not** coupled to `Blocks/ReceiveViewport`.
   - `WorkbenchHost` (and `BusMonitorHost`) arranges its center workspace into three switchable modes (`Alt+W` or toolbar segmented pill):
     - **`LogOnly` (default on fresh install — `90% Rule`)**: 100% height `ReceiveViewport` with `WaveformEngine.IsEnabled = false` (zero CPU/memory overhead).
     - **`Split`**: Resizable vertical split (`ReceiveViewport` + `CommunityToolkit.WinUI.Controls.ContentSizer` + `WaveformViewport`).
     - **`PlotOnly`**: 100% center height `WaveformViewport`.
   - **Layout Persistence (Seed-for-New-Tabs Only)**: `AppSettings.DefaultCenterLayout` and `DefaultWaveformSplitRatio` default to `"LogOnly"` (`0.45`) on fresh install (`90% Rule`) and seed newly created tabs (including Tab 1 on next launch) without overwriting active layout modes of other already-open tabs.

2. **Rendering Engine: `ScottPlot.WinUI` 5.x (`SignalXY` Over Contiguous Time-Ordered Arrays + Per-Channel `IYAxis`)**:
   - Adopt `ScottPlot.WinUI` (MIT license, registered centrally in `Directory.Packages.props` and attributed in `THIRD-PARTY-NOTICES.md`) inside `ChingSerials.App` only (`ChingSerials.Core` keeps zero UI/Skia references).
   - **Mandatory Early Publish & API Probe (`M8.1`)**: Run `pwsh scripts/verify.ps1 -Full` immediately after adding `ScottPlot.WinUI` to verify unpackaged self-contained `win-x64` `.pri`/`.xbf` generation, native SkiaSharp DLL resolution, and exact `ScottPlot 5` `SignalXY` API surface (`Microsoft.Graphics.Win2D` is the pre-approved fallback if native asset resolution regresses).
   - **Plottable & Axis Model**:
     - `WaveformChannelBuffer` linearizes its internal ring into **contiguous chronologically-ordered `double[] Xs, Ys` `[0..count)`** via two fast `Span.CopyTo` slices (`< 15 µs` for `10,000` points) — **never** passing wrap-around circular indices to `SignalXY`!
     - Default Y-axis mode is **`IndependentPerChannel`**: each channel binds to its own `ScottPlot.IYAxis` (`plot.Axes.AddLeftAxis()`, showing spine ticks for the focused channel and hiding secondary spines) so `SEQ`, `V`, and `T` each auto-scale cleanly in native units; users can toggle **`SharedAxis`** or **`LockedManual`**.

3. **Decoupled Core `Waveform` Pipeline, Discontinuity Resync & Pause Freeze**:
   - Introduce `src/ChingSerials.Core/Waveform/` owning `IWaveformParser`, `WaveformTap` (`IWaveformEngine : ISessionTap`), and bounded `WaveformChannelBuffer` (`MaxChannels = 16`, configurable `1,000–100,000` samples/channel, default `10,000`).
   - `WaveformTap.OnFrame` obeys Spec 00 Invariant #5 (`O(1)` non-blocking `TryWrite` into a `1024`-entry `DropOldest` channel). Discontinuity resynchronization (`_activeParser.OnStreamDiscontinuity()`) triggers whenever **either** a `FrameDirection.Marker` frame arrives (`marker:data_loss:*` / `marker:device_removed:*` from `PortSession` or `BusMonitorSession`) **or** `WaveformTap`'s own post-filter ingress counter jumps due to `DropOldest`.
   - Ship three built-in `IWaveformParser` implementations in v2.0 (`CsvFireWaterWaveformParser`, `KeyValueRegexWaveformParser` with strict end-anchored unit/hex token grammar, and `JustFloatWaveformParser`), rejecting all non-finite (`NaN`/`±Infinity`) floats before buffer insertion.
   - **Pause Semantics**: Pausing stops copying into the UI's linear `Xs`/`Ys` arrays so the visible plot freezes in place for zoom/crosshair inspection while `WaveformTap` keeps updating its ring buffer; resuming copies the latest contiguous window from `CopyOrderedWindow` cleanly.

## Consequences

- **Positive**: Wide oscilloscope canvas alongside live logs and `ToolShelf` controls; mixed-scale telemetry (`--demo` `SEQ` + `V` + `T`) is readable immediately out of the box; irregular text logs and 5 kHz binary `JustFloat` streams plot on accurate time axes; passes `ArchitectureGuardTests` cleanly.
- **Negative / Trade-offs**: Adding `ScottPlot.WinUI` increases the self-contained portable ZIP size by ~10–15 MB — an acceptable trade-off for mature zoom/pan, multi-axis scaling, crosshair inspection, and PNG export.
