# Spec 09: Live Waveform Engine & Split Viewport (`ChingSerials.Core.Waveform` + `Blocks/Waveform`)

- **Owned Directories**: `src/ChingSerials.Core/Waveform/`, `src/ChingSerials.App/Blocks/Waveform/`
- **Scope Milestone**: v2.0 (`M8`)
- **Related ADRs**: [ADR-0005](../adr/0005-itemsrepeater-over-richeditbox.md), [ADR-0007](../adr/0007-waveform-split-viewport-and-scottplot5.md), [ADR-0012](../adr/0012-off-thread-scottplot5-waveform-host.md)

---

## 1. Scope & Non-Goals

- **Owns (`ChingSerials.Core.Waveform` — UI-Free)**:
  - `IWaveformParser` pluggable parser contract (including stream-discontinuity resynchronization) and three built-in protocol parsers:
    1. `CsvFireWaterWaveformParser` (ASCII CSV / VOFA+ `FireWater` lines with optional label prefix).
    2. `KeyValueRegexWaveformParser` (`key=value` / `key:value` auto-discovery with unit-suffix stripping, plus custom named-group Regex with `100 ms` timeout protection).
    3. `JustFloatWaveformParser` (VOFA+ `JustFloat` deterministic byte-stream sync over little-endian `float32[]` + `[0x00, 0x00, 0x80, 0x7F]` tail marker).
  - `WaveformChannelBuffer`: thread-safe, bounded ring buffer per channel (`MaxChannels = 16`, configurable `1,000–100,000` samples/channel, default `10,000`) with monotonic sample sequence IDs and non-decreasing `TimestampSeconds`.
  - `WaveformTap` (implements `IWaveformEngine : ISessionTap, IAsyncDisposable`): `O(1)` non-blocking frame handoff, `TapIngressSeq` + `marker:data_loss:*` discontinuity resync, `NaN`/`±Infinity` frame guard, and CSV sample export.
- **Owns (`ChingSerials.App/Blocks/Waveform` — Peer UI Block)**:
  - `WaveformViewportView` & `WaveformViewportViewModel` (injecting `ITabWorkspaceBase` so both `WorkbenchHost` and `BusMonitorHost` reuse it directly) hosting `AsyncWaveformPlotControl` backed by an off-thread single-flight `ScottPlot` 5 + `SkiaSharp` render worker (`SignalXY` plottables, per-channel independent `IYAxis` scaling, and a GPU-composited XAML crosshair overlay), driven by a **33 ms `DispatcherQueueTimer`** tick signal.
  - Protocol selector + config flyout (with inline custom-regex error reporting), X-axis mode toggle (`TimeSeconds` / `SampleIndex`), Y-scale mode toggle (`IndependentPerChannel` / `SharedAxis` / `LockedManual`), channel legend strip (focus Y-axis, visibility toggle, live numeric readout, rename via `IWaveformEngine.RenameChannel`), snapshot-freeze Pause/Resume, Time-Window depth selector, multi-channel X-snapped Crosshair cursor readout, and Export (CSV / PNG).
- **Does NOT own**:
  - Modifying `PortSession` framing or stalling serial RX.
  - Referencing `Blocks/ReceiveViewport` directly (`WorkbenchHost` and `BusMonitorHost` compose `ReceiveViewport` + `ContentSizer` + `WaveformViewport` in `LogOnly | Split | PlotOnly` modes, seeded for new tabs from `AppSettings.DefaultCenterLayout`).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Waveform;

public enum WaveformProtocolKind : byte
{
    CsvFireWater = 0,   // "1.23, 4.56\n" or "pid: 1.23, 4.56\n"
    KeyValueRegex = 1,  // "V=3.31V T=42.5C\n" or custom regex "(?<V>-?\d+(\.\d+)?)"
    JustFloat = 2       // Little-endian float32[N] + tail [0x00, 0x00, 0x80, 0x7F]
}

public enum WaveformYScaleMode : byte
{
    IndependentPerChannel = 0, // Default: each channel auto-scales on its own IYAxis (essential for mixed units like SEQ + V + T)
    SharedAxis = 1,            // All visible channels share primary left Y-axis (for comparing same-unit Setpoint vs Feedback)
    LockedManual = 2           // User-panned/zoomed Y-limits stay fixed until unlocked
}

public enum WaveformXAxisMode : byte
{
    TimeSeconds = 0,           // Default: monotonic relative capture seconds (interpolated across coalesced frames)
    SampleIndex = 1            // Monotonic emitted row sequence index (ideal for uniform high-rate binary bursts)
}

public sealed record WaveformParserOptions(
    WaveformProtocolKind Protocol = WaveformProtocolKind.KeyValueRegex,
    TextEncodingKind TextEncoding = TextEncodingKind.Utf8,
    string? CsvPrefixFilter = null,      // Optional FireWater prefix filter, e.g. "pid"
    string? CustomRegexPattern = null,   // Null/empty = built-in key=value / key:value scanner
    byte SourceChannelFilter = 0);       // 0 = All RX, 1 = Bus Channel A only, 2 = Bus Channel B only

public readonly record struct WaveformSamplePoint(
    long SampleSequenceId,
    double TimestampSeconds,             // Monotonic non-decreasing seconds relative to capture start
    double Value);

public readonly record struct ParsedChannelValue(
    string ChannelKey,                   // e.g. "CH0", "V", "T"
    double Value);

public interface IWaveformParser
{
    WaveformProtocolKind Kind { get; }
    long RejectedNonFiniteCount { get; }
    long ResyncCount { get; }
    string? LastError { get; }

    void Feed(
        ReadOnlySpan<byte> payload,
        double timestampSeconds,
        WaveformParserOptions options,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow);

    /// <summary>
    /// Called when WaveformTap detects mid-stream byte loss (marker:data_loss:* or DropOldest TapIngressSeq gap)
    /// so stateful parsers discard broken partial fragments and re-sync cleanly on the next delimiter/tail.
    /// </summary>
    void OnStreamDiscontinuity();

    void Reset();
}

public sealed record WaveformChannelInfo(
    int Index,
    string Key,
    string DisplayName,
    long LatestSampleSequenceId,
    double LatestValue,
    double MinValue,
    double MaxValue,
    int BufferedCount);

public readonly record struct WaveformEngineStatus(
    bool IsActive,
    WaveformProtocolKind ActiveProtocol,
    int ChannelCount,
    long TotalRowsParsed,
    long RejectedNonFiniteCount,
    long ResyncCount,
    long DroppedFramesCount,
    string? LastParserError = null);

public interface IWaveformEngine : ISessionTap, IAsyncDisposable
{
    public const int MaxChannels = 16;
    public const int MinCapacityPerChannel = 1_000;
    public const int MaxCapacityPerChannel = 100_000;
    public const int DefaultCapacityPerChannel = 10_000;

    WaveformEngineStatus Status { get; }
    WaveformParserOptions Options { get; }
    int CapacityPerChannel { get; }

    event EventHandler<WaveformEngineStatus>? StatusChanged;
    event EventHandler? ChannelsChanged;

    void Configure(WaveformParserOptions options);
    void SetCapacity(int samplesPerChannel);
    bool RenameChannel(int channelIndex, string displayName);
    IReadOnlyList<WaveformChannelInfo> GetChannels();

    /// <summary>
    /// Copies currently buffered samples for channelIndex into destination xs and ys in strict
    /// chronological order [0..count) (two contiguous Span slices from head-to-end then 0-to-tail),
    /// returning count and LatestSampleSequenceId so UI SignalXY always receives monotonic X arrays.
    /// Returns 0 if channelIndex is out of range. If destination is shorter than BufferedCount, copies
    /// the newest destination.Length samples.
    /// </summary>
    int CopyOrderedWindow(int channelIndex, Span<double> xs, Span<double> ys, out long latestSampleSeq);

    /// <summary>
    /// Overload supporting WaveformXAxisMode.SampleIndex (populates xs with SampleSequenceId as double)
    /// or TimeSeconds (populates xs with TimestampSeconds).
    /// </summary>
    int CopyOrderedWindow(
        int channelIndex,
        Span<double> xs,
        Span<double> ys,
        WaveformXAxisMode xAxisMode,
        out long latestSampleSeq);

    IReadOnlyList<WaveformSamplePoint> SnapshotChannel(int channelIndex);
    Task ExportCsvAsync(string filePath, CancellationToken ct = default);
    void Clear();
}
```

---

## 3. Built-In Protocol & Resynchronization Specifications

### 3.1 `CsvFireWaterWaveformParser` (`WaveformProtocolKind.CsvFireWater`)
- Strips ANSI SGR sequences if present, splits lines on `\r\n` or `\n` (buffering incomplete trailing fragments across frames up to `4 KB`).
- On `OnStreamDiscontinuity()`, discards any buffered partial line and ignores bytes until the next `\n` so two half-lines across a dropped chunk are never concatenated into a bogus number!
- Optional prefix syntax (`<label>:<v0>,<v1>,...`):
  - If `CsvPrefixFilter` is non-empty, only lines whose `<label>` matches (case-insensitive) are parsed; non-matching debug lines are ignored.
  - Splits values on `,` (or whitespace/tab when no comma is present) via `double.TryParse(..., CultureInfo.InvariantCulture)` and rejects non-finite values.

### 3.2 `KeyValueRegexWaveformParser` (`WaveformProtocolKind.KeyValueRegex`)
- **Default Zero-Config Mode (`CustomRegexPattern` empty) — Strict Token Grammar**:
  - Strips ANSI SGR sequences if present (reusing `AnsiSgrParser` so colored tokens like `\x1b[32mV=3.31V\x1b[0m` parse cleanly), splits complete lines (dropping incomplete half-lines across `OnStreamDiscontinuity()`) into whitespace/comma/semicolon-separated tokens, then splits each token on its first `=` or `:`:
    1. **Key Grammar**: `<key>` MUST match `^[A-Za-z_][A-Za-z0-9_.]*$`.
    2. **Explicit Radix-Prefix Rejection**: Reject any `<rawVal>` starting with `0x`/`0X` or `0b`/`0B` (or signed `-0x`/`+0x`/`-0b`/`+0b`) BEFORE number+unit matching so hex/binary literals like `REG=0xFF`, `FLAG=0xCAFE`, or `BITS=0b1010` are **never** misparsed as `0.0` with a unit suffix!
    3. **End-Anchored Value + Unit Grammar**: `<rawVal>` MUST match **`^(?<num>[-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)(?<unit>[A-Za-z%°µμΩΩ²³/]{0,8})?$`**.
       - Any digit appearing after letters (e.g., `ID=123A45` or `HASH=001122AA33`) fails the `$` end-anchor and is **rejected in full**.
       - **Hexadecimal Literal Rejection (Without Breaking Integer SI Units)**: If `<num>` is an unsigned integer without decimal point or exponent (`^\d+$`) AND `<unit>` is non-empty consisting **exclusively of hex letters `^[A-Fa-f]+$`** AND `<unit>` is **not** a common SI unit (`C`, `A`, `F`, `dB`, case-sensitive) (e.g., `PAYLOAD=0123456789ABCDEF` or `CRC=9876AB`), the entire token is **rejected** rather than misparsing trailing hex digits as a physical unit!
       - Legitimate engineering suffixes — both decimal (`V=3.31V`, `T=42.5C`, `T=25.5°C`, `I=50μA`, `R=10kΩ`) and integer (`T=42C`, `I=5A`, `CAP=100F`, `GAIN=12dB`, `RPM=1500rpm`, `I=-120mA`, `F=100Hz`) — all pass cleanly and parse `<num>` via `CultureInfo.InvariantCulture`.
  - Out-of-the-box `--demo` support: extracts `SEQ`, `V` (`3.31`), and `T` (`42.5`) while deterministically rejecting `PAYLOAD=0123456789ABCDEF`.
- **Custom Regex Mode (`CustomRegexPattern` set)**:
  - Strips ANSI SGR sequences per complete line, pre-compiles `Regex` once per pattern change with a **`100 ms` match timeout** (`RegexMatchTimeoutException` fails closed without throwing), and evaluates `Regex.Matches` on each line extracting every named capture group (excluding `"0"` and pure numeric auto-groups) whose finite `double.TryParse(..., InvariantCulture)` succeeds.
  - Invalid regex syntax fails closed without crashing, records the parse error in `LastError` / `WaveformEngineStatus.LastParserError`, and emits zero samples until corrected.

### 3.3 `JustFloatWaveformParser` (`WaveformProtocolKind.JustFloat`) — Deterministic State Machine
Maintains a fixed `8 KB` (`8192`-byte) internal byte buffer synced on the 4-byte VOFA+ tail `[0x00, 0x00, 0x80, 0x7F]`:
1. **Discontinuity Flag (`_awaitingResyncTail`)**:
   - Set `true` by `OnStreamDiscontinuity()` (which clears the byte buffer). While `_awaitingResyncTail == true`, the **first** tail encountered only marks the end of an incomplete post-drop tail fragment: bytes `[0 .. firstTailPos + 4)` are discarded, `_awaitingResyncTail` resets to `false`, `ResyncCount++`, and parsing resumes cleanly aligned at byte `0` of the next full frame!
   - By contrast, `Reset()` (clean stream boundary) clears the byte buffer AND sets `_awaitingResyncTail = false` so the very first valid frame on a newly opened/reconnected port is **never** discarded.
2. **Chunk-Sliced Feeding & Buffer Overflow Guard (`8192` Bytes)**:
   - Incoming `payload` spans of arbitrary length (including `> 8192` bytes) are processed in slices fitting the remaining free space in the `8192`-byte buffer (`while (!remaining.IsEmpty)`), running the Frame Extraction Loop after each slice.
   - If the buffer reaches `8192` bytes with no tail marker found, retain only the last `3` bytes (in case `[00 00 80 7F]` straddles the chunk boundary), discard older bytes, arm `_awaitingResyncTail = true` (so retained noise bytes + next bytes cannot accidentally align on 4 bytes and emit a phantom frame), increment `ResyncCount`, and continue with remaining bytes.
3. **Frame Extraction Loop**:
   - Find earliest index `tailPos` of `[0x00, 0x00, 0x80, 0x7F]`:
     - **Valid Frame (`tailPos >= 4 && tailPos <= 64 && tailPos % 4 == 0`)**:
       - Read `N = tailPos / 4` floats via `BinaryPrimitives.ReadSingleLittleEndian`.
       - Consume `tailPos + 4` bytes from the buffer head.
       - **All-or-Nothing Finite Check**: If every float in `[0..N)` satisfies `float.IsFinite(v)`, emit the `N`-channel row (`CH0..CH{N-1}`). If **any** float is `NaN` or `±Infinity`, reject the entire frame (`RejectedNonFiniteCount++`) so byte-shifted garbage never corrupts a subset of channels.
     - **Invalid Geometry (`tailPos == 0 || tailPos > 64 || tailPos % 4 != 0`)**:
       - **Discard `[0 .. tailPos + 4)` in full** (consuming past the invalid tail marker so index `0` aligns to the start of the subsequent frame!), increment `ResyncCount`, and continue scanning remaining buffered bytes.

---

## 4. Core Pipeline, Contiguous `SignalXY` Rendering, Scaling & Pause

1. **Zero-Blocking Tap Ingestion, Marker Classification & Timestamp Interpolation (`WaveformTap`)**:
   - Fast-path return in `OnFrame` when `!IsEnabled` (`IsEnabled` is automatically `false` whenever the tab's `CenterLayout == CenterLayoutMode.LogOnly`) or `frame.Direction == FrameDirection.Tx`.
   - Filters `SourceChannelFilter == 0 || frame.ChannelId == SourceChannelFilter` (accepting **both `FrameDirection.Rx` and `FrameDirection.Marker`**).
   - Assigns a monotonic post-filter `tapIngressSeq = Interlocked.Increment(ref _ingressSeq)` and enqueues a value-type `WaveformQueuedFrame(tapIngressSeq, configEpoch, frame)` into `Channel<WaveformQueuedFrame>(capacity: 1024, BoundedChannelFullMode.DropOldest)`.
   - **Synchronized Config / Clear / Capacity**: `Configure(...)` increments `_configEpoch` atomically and validates custom regex syntax up front; `Clear()` wipes channels and increments `_clearEpoch` atomically under `_channelsLock -> _stateLock`; the background worker verifies matching epochs inside `CommitParsedRows` and `SyncParserCounters` so stale pre-Clear rows can never leak non-monotonic timestamps and stale pre-Configure frames can never clobber `LastParserError`. `MaxChannels = 16`: once 16 channels are registered, additional distinct keys are silently ignored until `Clear()`.
   - **Marker Classification & Discontinuity Handling** (never blindly discard on clean connect!):
     1. **`item.TapIngressSeq > _lastConsumedIngressSeq + 1`** (`DropOldest` backpressure) OR **mid-stream `IsEnabled` disable-then-re-enable** (`Split -> LogOnly -> Split` after prior data): increment `DroppedFramesCount` (on `TapIngressSeq` gap) and call `_activeParser.OnStreamDiscontinuity()` (initial `false -> true` on a fresh tab never arms discontinuity).
     2. **`marker:data_loss:*`** (upstream `PortSession` or `BusMonitorSession` dropped raw bytes mid-stream): call `_activeParser.OnStreamDiscontinuity()`.
     3. **`marker:device_removed:*` or `marker:disconnected`**: call `_activeParser.Reset()` (clears partial fragments at stream end without arming post-gap frame discard or falsely incrementing `ResyncCount`).
     4. **`marker:connected:*` or `marker:reconnected:*`**: no-op (never swallow the first clean incoming frame on port open!).
   - **Authoritative Timestamp & Coalesced Multi-Row Interpolation**:
     - Computes `frameSeconds = Math.Max((frame.Timestamp - _captureStartTimestamp).TotalSeconds, _lastSampleTimestampSeconds)` anchored to `frame.Timestamp` (never worker thread scheduling time).
     - Buffers all rows emitted during a single `Feed(...)` call: if `K == 1`, stamps `frameSeconds`; if `K > 1` (e.g., 4 KB coalesced `JustFloat` burst or multi-line batch), linearly interpolates row timestamps across `(Math.Max(_prevFrameTimestampSeconds, frameSeconds - 0.25), frameSeconds]` (clamping the span to `<= 250 ms` so post-idle bursts never stretch across long silences, and using a `1e-6 s` micro-step only when `frameSeconds <= _prevFrameTimestampSeconds`) so `SignalXY` never stacks coalesced points onto a single vertical X line!
     - Assigns one shared monotonic `SampleSequenceId` per emitted row across all channels present in that row.
   - **CSV Export (`ExportCsvAsync`)**:
     - Snapshots active channels under lock and performs a chronological K-way merge by `SampleSequenceId` into an RFC 4180-quoted wide CSV: `SampleSequenceId,TimestampSeconds,<DisplayName0>,<DisplayName1>,...` (simultaneous channels share a row; sparse channels leave absent cells empty; renamed `DisplayName` values from `RenameChannel` are used verbatim).
2. **Contiguous Linear `SignalXY` Arrays, Axis Ownership & Y-Axis Scaling (`WaveformViewportViewModel`)**:
   - **Linear Time-Ordered `SignalXY` Buffers & Non-Negative `MaxRenderIndex` Guard**:
     - Each UI channel owns pre-allocated linear `double[] Xs, Ys` of length `CapacityPerChannel`. On each 33 ms tick when `!IsPaused` and `channel.LatestSampleSequenceId != _lastRenderedSeq[ch]`, the ViewModel calls `int count = WaveformEngine.CopyOrderedWindow(ch, Xs, Ys, XAxisMode, out var seq)`.
     - **ScottPlot 5.1.59 Empty-Channel Guard**: When `count == 0`, MUST set `sig.IsVisible = false; sig.MinRenderIndex = 0; sig.MaxRenderIndex = 0` (**never** `MaxRenderIndex = -1`, which throws `IndexOutOfRangeException` inside `SignalXY.GetAxisLimits()`). When `count > 0`, set `sig.MinRenderIndex = 0; sig.MaxRenderIndex = count - 1; sig.IsVisible = channel.IsVisible`.
   - **Y-Axis Ownership & Modes (`WaveformYScaleMode`)**:
     - **`IndependentPerChannel` (Default)**: **Channel 0 binds directly to `plot.Axes.Left`**; only channels `1..15` allocate additional axes via `plot.Axes.AddLeftAxis()` (never leave `plot.Axes.Left` unbound, which stays `[∞, -∞]` and turns `NaN` on zoom). The focused channel shows colored left-spine ticks and owns **`plot.Grid.YAxis`**, while non-focused axes set `IsVisible = false`.
     - **`SharedAxis`**: Rebinds all channels to `plot.Axes.Left` (and `plot.Grid.YAxis = plot.Axes.Left`), hiding secondary axes.
     - **`LockedManual`**: Mouse wheel / right-drag zoom transitions `YScaleMode -> LockedManual` AND suspends X auto-follow until `Auto Y` / Resume is clicked.
   - **Decoupled X Time-Window & Per-Axis `AutoScaleY` (Never Blanket `plot.Axes.AutoScale()` on Live Tick)**:
     - Live 33 ms tick updates X-axis via `plot.Axes.SetLimitsX(latestX - windowSpan, latestX)` when a finite Time-Window (`5s / 10s / 30s / 60s`) is active (or `plot.Axes.AutoScaleX()` for `All`), and updates Y-axes selectively via `plot.Axes.AutoScaleY(axis)` per visible channel axis (`IndependentPerChannel`) or `plot.Axes.AutoScaleY(plot.Axes.Left)` (`SharedAxis`), leaving Y untouched in `LockedManual`.
   - **Multi-Axis Crosshair**:
     - Snaps by shared X coordinate via `O(log N)` binary search over each visible channel's ordered `Xs[0..count-1]`, rendering a shared vertical hairline and updating every visible channel's value readout simultaneously.
3. **Pause, Resume & Clear Semantics**:
   - **Pause (toolbar button, or `Space` ONLY via `AsyncWaveformPlotControl` focused `KeyDown` — never a View/Host-level `KeyboardAccelerator`)**: Skips calling `CopyOrderedWindow` on the 33 ms tick, freezing the linear `Xs`/`Ys` arrays in place for panning, zooming, and crosshair inspection while `WaveformTap` keeps updating its ring buffer.
   - **Resume**: Next 33 ms tick sees `LatestSampleSequenceId != _lastRenderedSeq[ch]` and calls `CopyOrderedWindow(...)` — seamlessly restoring live auto-follow on the newest contiguous window!
   - **Clear Independence**: `Ctrl+L` clears `ReceiveViewport` only; `WaveformViewport` provides its own independent Clear button calling `WaveformEngine.Clear()`.
4. **Per-Tab Layout vs. Default Seed Persistence**:
   - `CenterLayout` (`LogOnly | Split | PlotOnly`) and `WaveformSplitRatio` live per-tab on `ITabWorkspaceBase`. Changing them in Tab A updates Tab A immediately and saves `AppSettings.DefaultCenterLayout` / `DefaultWaveformSplitRatio` as the **seed for future tabs / next app launch** without mutating other open tabs.

---

## 5. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **`--demo` stream (`SEQ=1..N`, `V=3.31V`, `T=42.5C`, `PAYLOAD=0123456789ABCDEF`)** | Default `IndependentPerChannel` Y-scaling renders `SEQ` (ramp), `V` (`3.31`), and `T` (`42.5`) simultaneously at full vertical clarity without `SEQ` flattening `V` and `T`, while rejecting `PAYLOAD` hex digits. |
| **Clean port open/reconnect (`marker:connected:*`, `marker:reconnected:*`, `marker:disconnected`)** | `connected`/`reconnected` markers are ignored and `disconnected`/`device_removed` call `Reset()` (NOT `OnStreamDiscontinuity()`), so the very first valid frame on a clean connection is **never** discarded and `ResyncCount` stays `0`. |
| **Upstream `marker:data_loss:*` or `WaveformTap` `DropOldest` mid-`JustFloat` stream** | `marker:data_loss:*` or `TapIngressSeq` gap triggers `OnStreamDiscontinuity()`, discarding the partial frame through the next `[00 00 80 7F]` tail and resuming clean 4-byte alignment on the following frame. |
| **Unaligned `JustFloat` tail (`tailPos % 4 != 0` or `tailPos > 64`) or `> 8 KB` payload** | Chunk-sliced feeding processes arbitrary payload sizes safely; unaligned/oversized tails consume `[0 .. tailPos + 4)` in full (`ResyncCount++`), aligning byte `0` after the tail. |
| **Radix-prefixed hex/binary literals (`REG=0xFF`, `FLAG=0xCAFE`, `BITS=0b1010`)** | Explicitly rejected before `<num><unit>` matching so `0xFF` is never misparsed as `0.0` with unit `xFF`. |
| **Coalesced high-rate `JustFloat` burst (e.g., 200 frames in one 4 KB `DataFrame`)** | Row timestamps interpolate monotonically across `(_prevFrameTs, frameTs]` (and users can switch to `WaveformXAxisMode.SampleIndex`) so points never collapse into vertical spikes. |
| **Empty / cleared channel (`count == 0`) or multi-axis zoom in `ScottPlot 5.1.59`** | `count == 0` sets `IsVisible = false` with `MaxRenderIndex = 0` (never `-1`); Channel 0 owns `plot.Axes.Left` so no unbound `Left` axis turns `NaN` on zoom. |
| **Ring buffer wraps while live or while UI plot is Paused** | `CopyOrderedWindow` linearizes `[head..end)` + `[0..tail)` into `[0..count)` so `SignalXY` always receives strictly ascending `Xs` with zero wrap-around foldback lines. |
| **User zooms Y-axis with mouse wheel during live stream** | Automatically transitions `YScaleMode -> LockedManual` and suspends X auto-follow so 33 ms refreshes preserve the user's manual zoom until `Auto Y` / Resume is clicked. |

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Waveform/`)

- `CsvFireWaterWaveformParserTests`: plain CSV, `prefix:v1,v2`, prefix filtering, cross-chunk line assembly, and `OnStreamDiscontinuity()` discarding half-lines until next `\n` (vs `Reset()` preserving the first clean line).
- `KeyValueRegexWaveformParserTests`: ANSI-wrapped tokens (`\x1b[32mV=3.31V\x1b[0m`), decimal & integer SI units (`V=3.31V T=42.5C T=42C I=5A GAIN=12dB RPM=1500rpm T=25.5°C I=50μA R=10kΩ`), scientific notation, rejects radix literals (`REG=0xFF`, `FLAG=0xCAFE`, `BITS=0b1010`), hex literals (`PAYLOAD=0123456789ABCDEF`, `CRC=1234AB`), and digit-after-letter tokens (`ID=123A45`), custom named-group regex (multiple matches, invalid-pattern `LastError` fail-closed, `100 ms` timeout fail-closed).
- `JustFloatWaveformParserTests`:
  - Valid 4-channel frame, coalesced frames, byte-by-byte split frames, `> 8 KB` single payload chunk, embedded `0x0A` (`\n`) preserved.
  - Unaligned tail (`tailPos == 5` or `tailPos == 68`) discards `[0 .. tailPos + 4)` and decodes the very next valid frame cleanly.
  - Frame containing one `NaN` float rejects the entire frame (`RejectedNonFiniteCount == 1`) without polluting valid channels.
  - `OnStreamDiscontinuity()` drops pre-gap bytes, skips the post-gap tail fragment, and synchronizes cleanly on the next complete frame; `Reset()` clears partial bytes without swallowing the next valid frame.
- `WaveformChannelBufferTests` & `WaveformTapTests`:
  - `marker:connected:*` / `marker:reconnected:*` do NOT discard the first frame (`ResyncCount == 0`); `marker:data_loss:*` and `TapIngressSeq` gap DO trigger resync; `marker:device_removed:*` resets cleanly.
  - Coalesced multi-row `JustFloat` frame interpolates strictly ascending timestamps; `SampleIndex` mode populates `SampleSequenceId`.
  - `RenameChannel` updates `GetChannels()` and `ExportCsvAsync` wide CSV headers (including RFC 4180 quoting); `> 16` channels silently cap at 16; `CopyOrderedWindow` handles out-of-range indices and short destination spans safely; concurrent `Configure`/`Clear`/`SetCapacity` + high-rate `OnFrame` produce zero exceptions.
- `WaveformTapSoakTests`: 100,000 synthetic frames -> flat memory bounded by `CapacityPerChannel`, `CopyOrderedWindow` returns strictly non-decreasing `Xs` across multiple ring wraps, CSV export round-trip.
