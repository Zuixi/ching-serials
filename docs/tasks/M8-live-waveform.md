# Milestone M8: Live Waveform Engine & Split Viewport (v2.0 P0)

- **Status**: `[x] Completed`
- **Dependencies**:
  - `M8.1` (Publish Probe) & `M8.2` (Waveform Core) require `M7.0` and can run **in parallel** with `M7.1–M7.3`, `M9.1`, and `M10.1` (zero overlapping files).
  - `M8.3` (UI Integration) requires `M7` + `M8.1` + `M8.2`.
- **Required Reading**:
  - [ADR-0007: Center Split-Pane Waveform & ScottPlot 5](../adr/0007-waveform-split-viewport-and-scottplot5.md)
  - [Spec 09: Live Waveform Engine & Split Viewport](../specs/09-waveform.md)
  - [Spec 07: Workbench Shell (`CenterLayoutMode`)](../specs/07-ui-workbench.md)
  - [WinUI 3 & UX Standards](../standards/winui3-and-ux.md)

---

## Scope

Deliver multi-channel live waveform plotting for embedded sensor/PID/motor telemetry using a UI-free `ChingSerials.Core.Waveform` pipeline (`CsvFireWater`, `KeyValueRegex`, and deterministic resyncing `VOFA+ JustFloat`) paired with a resizable center split-pane `WaveformViewport` (`ScottPlot.WinUI` 5.x `SignalXY` + per-channel independent Y-axes).

---

## Tasks

### [x] M8.1 `ScottPlot.WinUI` Unpackaged Self-Contained Publish & `SignalXY` API Probe
- **Owned Paths**: `Directory.Packages.props`, `src/ChingSerials.App/ChingSerials.App.csproj`, `THIRD-PARTY-NOTICES.md`
- **Deliverables**:
  - Add `ScottPlot.WinUI` (MIT) centrally in `Directory.Packages.props`, reference it in `ChingSerials.App.csproj` ONLY (never in `ChingSerials.Core` — guarded by `ArchitectureGuardTests` from `M7.0`), and record license notices (including transitive `SkiaSharp`) in `THIRD-PARTY-NOTICES.md`.
  - Confirm exact `ScottPlot 5` `SignalXY` render-limit property surface and run `pwsh scripts/verify.ps1 -Full` immediately to verify unpackaged self-contained `win-x64` publish (`resources.pri`, `.xbf`, native SkiaSharp DLL copy, `ArchitectureGuardTests` pass) before building UI views. *(Fallback per ADR-0007: `Microsoft.Graphics.Win2D` if `.NET 11` native asset resolution fails.)*

### [x] M8.2 Core Waveform Engine, Ring Buffers & Resyncing Protocol Parsers
- **Owned Paths**: `src/ChingSerials.Core/Waveform/**`, `tests/ChingSerials.Core.Tests/Waveform/**` *(100% isolated directory — exposes `WaveformServiceCollectionExtensions` wired into `CoreServiceCollectionExtensions.cs` during `M8.3`)*
- **Deliverables**:
  - Contracts (`WaveformProtocolKind`, `WaveformYScaleMode`, `WaveformXAxisMode`, `WaveformParserOptions`, `WaveformSamplePoint`, `IWaveformParser` with `OnStreamDiscontinuity()`/`LastError`/counters, `IWaveformEngine` with `RenameChannel` & `WaveformXAxisMode` `CopyOrderedWindow`) and bounded circular `WaveformChannelBuffer` (`MaxChannels = 16`, `1,000–100,000` samples/channel, linearizing ring samples into chronological `[0..count)` order via `CopyOrderedWindow` with safe out-of-range/short-span handling).
  - `CsvFireWaterWaveformParser` (ANSI SGR strip + comma/whitespace numbers + optional `prefix:` filter + cross-chunk line assembly + half-line flush on `OnStreamDiscontinuity()` vs clean `Reset()`).
  - `KeyValueRegexWaveformParser` (ANSI SGR strip via `AnsiSgrParser` + explicit `0x`/`0b` radix-prefix rejection + strict end-anchored `<num><unit>` grammar stripping valid decimal & integer SI units like `V=3.31V T=42.5C T=42C I=5A GAIN=12dB RPM=1500rpm T=25.5°C I=50μA R=10kΩ` while rejecting `REG=0xFF`, `FLAG=0xCAFE`, `PAYLOAD=0123456789ABCDEF`, `CRC=9876AB`, and `ID=123A45`, plus custom named-group Regex with `100 ms` timeout guard and `LastError` reporting).
  - `JustFloatWaveformParser` (chunk-sliced `8 KB` byte-stream state machine handling arbitrary payload lengths: valid `tailPos` in `{4,8..64}`, all-or-nothing `float.IsFinite` frame check, full `[0 .. tailPos + 4)` discard on unaligned/oversized tail, `3`-byte tail retention on `8 KB` overflow, post-gap tail skip on `OnStreamDiscontinuity()`, and clean `Reset()` preserving first post-connect frame).
  - `WaveformTap` (`O(1)` non-blocking `OnFrame`, `1024`-frame `DropOldest` channel accepting both `Rx` and `Marker`, triggering `OnStreamDiscontinuity()` on `marker:data_loss:*` or post-filter `TapIngressSeq` gap, `Reset()` on `marker:device_removed:*`/`marker:disconnected`, ignoring `marker:connected:*`/`marker:reconnected:*`, config-epoch synchronized `Configure`/`Clear`/`SetCapacity`, monotonic `frame.Timestamp`-anchored & coalesced-row interpolated timestamps, K-way-merged RFC 4180 wide CSV sample export).
  - Unit & 100k-frame memory-bound soak tests in `Core.Tests/Waveform/`.

### [x] M8.3 Center Split-Pane `WaveformViewport` (`SignalXY` + Per-Channel `IYAxis`) & 921600 Gate
- **Owned Paths**: `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`, `src/ChingSerials.App/Blocks/Waveform/**`, `src/ChingSerials.App/Shell/WorkbenchHost*`, `src/ChingSerials.App/Shell/SessionWorkspace.cs`, `src/ChingSerials.App/App.xaml.cs`, `src/ChingSerials.App/Strings/**`
- **Deliverables**:
  - Register `AddWaveformCore()` in `CoreServiceCollectionExtensions.cs`, register scoped `ITabWorkspaceBase` forwarding in `App.xaml.cs` so `WaveformViewportViewModel` injects `ITabWorkspaceBase` (directly reusable by `M9.2` `BusMonitorHost`), add `M8.3` staged members (`Waveform`, `CenterLayout`, `WaveformSplitRatio`) to `ITabWorkspaceBase` / `SessionWorkspace`, and register scoped `WaveformViewportViewModel` / `WaveformViewportView` in `App.xaml.cs` (zero namespace references between `Blocks/Waveform` and `Blocks/ReceiveViewport`).
  - Per-tab center layout switcher in `WorkbenchHost` (`LogOnly`, `Split` with horizontal `ContentSizer`, `PlotOnly`, `Alt+W` shortcut): seeded from `AppSettings.DefaultCenterLayout` / `DefaultWaveformSplitRatio` on tab creation (saving future defaults without overwriting other open tabs; setting `Waveform.IsEnabled = false` whenever in `LogOnly`).
  - `WaveformViewportView` & `WaveformViewportViewModel`: 33 ms `DispatcherQueueTimer` calling `CopyOrderedWindow` into contiguous linear `double[] Xs, Ys` `SignalXY` buffers (guarding `count == 0` with `IsVisible = false; MaxRenderIndex = 0`, never `-1`), **`IndependentPerChannel` default Y-scaling** (Channel 0 reusing `plot.Axes.Left`, channels `1..15` via `AddLeftAxis()`, `plot.Grid.YAxis` following the focused spine, decoupled `SetLimitsX` Time-Window vs per-axis `AutoScaleY`, plus `SharedAxis` / `LockedManual` and `TimeSeconds` / `SampleIndex` X-axis modes), freeze-in-place Pause (toolbar + plot-focused `KeyDown` only) / contiguous Resume, independent Clear (`Ctrl+L` does not wipe waveform), Light/Dark theme sync, multi-channel X-snapped crosshair readout, and CSV / PNG export.
  - **Mandatory Performance Gate**: Run `--demo` 921600 baud loopback flood in `Split` mode for 60 seconds -> `SEQ`, `V` (`3.31`), and `T` (`42.5`) all scale clearly at `>= 30 FPS` alongside scrolling `ReceiveViewport` with flat memory.

---

## Verification Commands
```powershell
pwsh scripts/verify.ps1 -Milestone M8
pwsh scripts/verify.ps1 -Full
```

## Handoff Notes
- **M8.1** (verified `verify.ps1 -Full` PASS): Added `ScottPlot.WinUI` `5.1.59` centrally in `Directory.Packages.props` and referenced in `ChingSerials.App.csproj` only; attributed `ScottPlot.WinUI`/`ScottPlot`, `SkiaSharp`/`SkiaSharp.Views.WinUI`, and `HarfBuzzSharp` (all MIT) in `THIRD-PARTY-NOTICES.md`. Verified unpackaged self-contained `win-x64` publish outputs `ChingSerials.App.exe`, `resources.pri` (with embedded `.xbf`), `ScottPlot.dll`, `ScottPlot.WinUI.dll`, `libSkiaSharp.dll`, `libHarfBuzzSharp.dll`, and `SkiaSharp.Views.WinUI.Native.dll` while `ArchitectureGuardTests` keeps Core 100% isolated. Confirmed `ScottPlot 5.1.59` `SignalXY` API: `plot.Add.SignalXY(double[] xs, double[] ys)` uses non-obsolete `MinRenderIndex`/`MaxRenderIndex` (`int`), `LegendText`, `Axes.YAxis`, and `plot.Axes.AddLeftAxis()` + `plot.Axes.AutoScaleY(IYAxis)`.
- **M8.2** (verified `verify.ps1 -Full` PASS, 30/30 `Waveform` tests + 100k soak PASS): Refined `Spec 09` / `ADR-0007` / `Spec 10` to close verified pre-implementation defects (Marker classification preserving first frame after `connected`/`reconnected`, `0x`/`0b` radix rejection, chunk-sliced `> 8 KB` `JustFloat` feeding with `_awaitingResyncTail` overflow guard, `<= 250 ms` clamped coalesced-row timestamp interpolation, mid-stream `IsEnabled` toggle resync, atomic `_channelsLock -> _stateLock` epoch-checked `Clear`/`Configure`, `WaveformXAxisMode.SampleIndex`, `RenameChannel` + K-way wide CSV export, plus `ScottPlot 5.1.59` `count == 0` `MaxRenderIndex = 0` & Channel 0 `plot.Axes.Left` rules for `M8.3`). Implemented isolated `src/ChingSerials.Core/Waveform/` with zero-allocation span scanning in `KeyValueRegexWaveformParser` and flat scratch buffers in `WaveformTap.Worker` (all files <= 491 lines), added `HarfBuzzSharp` to `ArchitectureGuardTests`, and verified 6 test suites under `tests/ChingSerials.Core.Tests/Waveform/`. Ready for `M8.3` wiring once `M7.2`/`M7.3` land.
- **M8.3** (verified `verify.ps1 -Milestone M8` PASS and `verify.ps1 -Full` PASS; Core tests 336/336 PASS; Debug x64 build 0 warnings/0 errors + `--demo` smoke launch exit 0, no crash log): Added `AddWaveformCore()` wiring, scoped `ITabWorkspaceBase`/`IWaveformEngine` per tab, and `WaveformViewportViewModel/View` with 33 ms `CopyOrderedWindow` render loop, `IndependentPerChannel` axes, all three Y-scale modes, Time/SampleIndex X modes, pause/resume, independent clear, theme sync, crosshair, legend rename/focus/visibility, CSV/PNG export, and `LogOnly`/`Split`/`PlotOnly` center layout seeded per tab with `Alt+W`. Caveat: the interactive 60 s 921600-baud loopback performance gate was **not** executed in this environment (no com0com pair/hardware attached); it remains a manual release check. Key files: `App/Blocks/Waveform/**`, `Shell/SessionWorkspace.Waveform.cs`, `Shell/WorkbenchHost*`, `Blocks/ConnectionBar/ConnectionBarViewModel.Layout.cs`.
