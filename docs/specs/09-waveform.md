# Spec 09: Live Waveform Engine & Split Viewport (`ChingSerials.Core.Waveform` + `Blocks/Waveform`)

- **Owned Directories**: `src/ChingSerials.Core/Waveform/`, `src/ChingSerials.App/Blocks/Waveform/`
- **Scope Milestone**: v2.0 (`M8`)
- **Related ADRs**: [ADR-0005](../adr/0005-itemsrepeater-over-richeditbox.md), [ADR-0007](../adr/0007-waveform-split-viewport-and-scottplot5.md)

---

## 1. Scope & Non-Goals

- **Owns (`ChingSerials.Core.Waveform` — UI-Free)**:
  - `IWaveformParser` pluggable parser contract (including stream-discontinuity resynchronization) and three built-in protocol parsers:
    1. `CsvFireWaterWaveformParser` (ASCII CSV / VOFA+ `FireWater` lines with optional label prefix).
    2. `KeyValueRegexWaveformParser` (`key=value` / `key:value` auto-discovery with unit-suffix stripping, plus custom named-group Regex with `100 ms` timeout protection).
    3. `JustFloatWaveformParser` (VOFA+ `JustFloat` deterministic byte-stream sync over little-endian `float32[]` + `[0x00, 0x00, 0x80, 0x7F]` tail marker).
  - `WaveformChannelBuffer`: thread-safe, bounded ring buffer per channel (`MaxChannels = 16`, configurable `1,000–100,000` samples/channel, default `10,000`) with monotonic sample sequence IDs and non-decreasing `TimestampSeconds`.
  - `WaveformTap` (implements `IWaveformEngine : ISessionTap, IAsyncDisposable`): `O(1)` non-blocking frame handoff, `DataFrame.SequenceId` gap detection, `NaN`/`±Infinity` frame guard, and CSV sample export.
- **Owns (`ChingSerials.App/Blocks/Waveform` — Peer UI Block)**:
  - `WaveformViewportView` & `WaveformViewportViewModel` hosting `ScottPlot.WinUI` (`WinUIPlot` with **`SignalXY`** plottables and **per-channel independent `IYAxis` scaling** by default), driven by a **33 ms `DispatcherQueueTimer`** batch pump.
  - Protocol selector + config flyout, Y-scale mode toggle (`IndependentPerChannel` / `SharedAxis` / `LockedManual`), channel legend strip (focus Y-axis, visibility toggle, live numeric readout, rename), snapshot-freeze Pause/Resume, Time-Window depth selector, Crosshair cursor readout, and Export (CSV / PNG).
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

    void Feed(
        ReadOnlySpan<byte> payload,
        double timestampSeconds,
        WaveformParserOptions options,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow);

    /// <summary>
    /// Called when WaveformTap detects a dropped DataFrame.SequenceId gap (e.g., DropOldest backpressure)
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
    long DroppedFramesCount);

public interface IWaveformEngine : ISessionTap, IAsyncDisposable
{
    public const int MaxChannels = 16;
    public const int DefaultCapacityPerChannel = 10_000;

    WaveformEngineStatus Status { get; }
    WaveformParserOptions Options { get; }
    int CapacityPerChannel { get; }

    event EventHandler<WaveformEngineStatus>? StatusChanged;
    event EventHandler? ChannelsChanged;

    void Configure(WaveformParserOptions options);
    void SetCapacity(int samplesPerChannel);
    IReadOnlyList<WaveformChannelInfo> GetChannels();

    /// <summary>
    /// Copies all currently buffered samples for channelIndex into destination xs and ys in strict
    /// chronological order [0..count) (two contiguous Span slices from head-to-end then 0-to-tail),
    /// returning count and LatestSampleSequenceId so UI SignalXY always receives monotonic X arrays.
    /// </summary>
    int CopyOrderedWindow(int channelIndex, Span<double> xs, Span<double> ys, out long latestSampleSeq);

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
    2. **End-Anchored Value + Unit Grammar**: `<rawVal>` MUST match **`^(?<num>[-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)(?<unit>[A-Za-z%°µΩ/]{0,8})?$`**.
       - Any digit appearing after letters (e.g., `ID=123A45` or `HASH=001122AA33`) fails the `$` end-anchor and is **rejected in full**.
       - **Hexadecimal Literal Rejection (Without Breaking Integer SI Units)**: If `<num>` is an unsigned integer without decimal point or exponent (`^\d+$`) AND `<unit>` is non-empty consisting **exclusively of hex letters `^[A-Fa-f]+$`** AND `<unit>` is **not** a common SI unit (`C`, `A`, `F`, `dB`, case-sensitive) (e.g., `PAYLOAD=0123456789ABCDEF` or `CRC=9876AB`), the entire token is **rejected** rather than misparsing trailing hex digits as a physical unit!
       - Legitimate engineering suffixes — both decimal (`V=3.31V`, `T=42.5C`) and integer (`T=42C`, `I=5A`, `CAP=100F`, `GAIN=12dB`, `RPM=1500rpm`, `I=-120mA`, `F=100Hz`) — all pass cleanly and parse `<num>` via `CultureInfo.InvariantCulture`.
  - Out-of-the-box `--demo` support: extracts `SEQ`, `V` (`3.31`), and `T` (`42.5`) while deterministically rejecting `PAYLOAD=0123456789ABCDEF`.
- **Custom Regex Mode (`CustomRegexPattern` set)**:
  - Pre-compiles `Regex` once per pattern change with a **`100 ms` match timeout** (`RegexMatchTimeoutException` fails closed).

### 3.3 `JustFloatWaveformParser` (`WaveformProtocolKind.JustFloat`) — Deterministic State Machine
Maintains an `8 KB` (`8192`-byte) internal byte buffer synced on the 4-byte VOFA+ tail `[0x00, 0x00, 0x80, 0x7F]`:
1. **Discontinuity Flag (`_awaitingResyncTail`)**:
   - Set `true` by `OnStreamDiscontinuity()` (which clears the byte buffer). While `_awaitingResyncTail == true`, the **first** tail encountered only marks the end of an incomplete post-drop tail fragment: bytes `[0 .. firstTailPos + 4)` are discarded, `_awaitingResyncTail` resets to `false`, `ResyncCount++`, and parsing resumes cleanly aligned at byte `0` of the next full frame!
2. **Buffer Overflow Guard (No Tail Found Within `8192` Bytes)**:
   - If `bufferedBytes + chunk.Length > 8192` with no tail marker, retain only the last `3` bytes of the existing buffer (in case `[00 00 80 7F]` straddles the chunk boundary), discard older bytes, and increment `ResyncCount`.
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

1. **Zero-Blocking Tap Ingestion & Discontinuity Detection (`WaveformTap.OnFrame`)**:
   - Fast-path return when `!IsEnabled` (`IsEnabled` is automatically `false` whenever the tab's `CenterLayout == CenterLayoutMode.LogOnly`) or `frame.Direction == FrameDirection.Tx`.
   - Filters `SourceChannelFilter == 0 || frame.ChannelId == SourceChannelFilter` (accepting **both `FrameDirection.Rx` and `FrameDirection.Marker`**).
   - Assigns a monotonic post-filter `tapIngressSeq = Interlocked.Increment(ref _ingressSeq)` and enqueues `(tapIngressSeq, frame)` into `Channel<WaveformQueuedFrame>(capacity: 1024, BoundedChannelFullMode.DropOldest)`.
   - Background worker checks two discontinuity triggers before calling `_activeParser.Feed(...)`:
     1. `item.TapIngressSeq > _lastConsumedIngressSeq + 1` (`WaveformTap`'s own channel dropped frames under `DropOldest`), OR
     2. `item.Frame.Direction == FrameDirection.Marker` (upstream `PortSession` or `BusMonitorSession` emitted `marker:data_loss:*`, `marker:device_removed:*`, or `marker:reconnected:*`).
     - On either trigger, calls `_activeParser.OnStreamDiscontinuity()` (and increments `DroppedFramesCount` when `TapIngressSeq` jumped) so stateful binary/line parsers never stitch across missing bytes!
   - Stamps sample `TimestampSeconds` monotonically (`Math.Max(elapsedSeconds, _lastSampleTimestampSeconds)`) so `SignalXY` X-coordinates are strictly non-decreasing.
2. **Contiguous Linear `SignalXY` Arrays & Y-Axis Scaling (`WaveformViewportViewModel`)**:
   - **Linear Time-Ordered `SignalXY` Buffers (Never Circular Wrap Indices)**:
     - Circular arrays cannot be handed directly to `ScottPlot` `SignalXY` because wrapped indices violate `SignalXY`'s monotonic ascending `Xs[0..count-1]` requirement.
     - Instead, each UI channel owns pre-allocated linear `double[] Xs, Ys` of length `CapacityPerChannel`. On each 33 ms tick when `!IsPaused` and `channel.LatestSampleSequenceId != _lastRenderedSeq[ch]`, the ViewModel calls `int count = WaveformEngine.CopyOrderedWindow(ch, Xs, Ys, out var seq)` (copying `[head..end)` then `[0..tail)` into `[0..count)` in `< 15 µs`) and sets the `SignalXY` render limit to `count - 1` *(exact `ScottPlot 5` `SignalXY` API verified during `M8.1` probe)*.
   - **Y-Axis Modes (`WaveformYScaleMode`)**:
     - **`IndependentPerChannel` (Default)**: Each channel is assigned its own `ScottPlot.IYAxis` (`plot.Axes.AddLeftAxis()`). The focused channel displays colored Y-axis ticks on the left spine while non-focused axes set `IsVisible = false`, and `plot.Axes.AutoScale()` auto-scales **every channel's `IYAxis` independently** (`SEQ`, `V`, and `T` all render clearly).
     - **`SharedAxis`**: Binds all visible channels to `plot.Axes.Left` for direct same-unit magnitude comparison.
     - **`LockedManual`**: Mouse wheel / right-drag Y-zoom transitions mode to `LockedManual` until `Auto Y` is clicked.
3. **Pause & Resume Semantics**:
   - **Pause (`Space` or toolbar button)**: Skips calling `CopyOrderedWindow` on the 33 ms tick, freezing the linear `Xs`/`Ys` arrays in place for panning, zooming, and crosshair inspection while `WaveformTap` keeps updating its ring buffer.
   - **Resume**: Next 33 ms tick sees `LatestSampleSequenceId != _lastRenderedSeq[ch]` and calls `CopyOrderedWindow(ch, Xs, Ys, out seq)` — seamlessly displaying the newest contiguous `CapacityPerChannel` window!
4. **Per-Tab Layout vs. Default Seed Persistence**:
   - `CenterLayout` (`LogOnly | Split | PlotOnly`) and `WaveformSplitRatio` live per-tab on `ITabWorkspaceBase`. Changing them in Tab A updates Tab A immediately and saves `AppSettings.DefaultCenterLayout` / `DefaultWaveformSplitRatio` as the **seed for future tabs / next app launch** without mutating other open tabs.

---

## 5. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **`--demo` stream (`SEQ=1..N`, `V=3.31V`, `T=42.5C`)** | Default `IndependentPerChannel` Y-scaling renders `SEQ` (ramp), `V` (`3.31`), and `T` (`42.5`) simultaneously at full vertical clarity without `SEQ` flattening `V` and `T`. |
| **Upstream `marker:data_loss:*` or `WaveformTap` `DropOldest` mid-`JustFloat` stream** | `FrameDirection.Marker` or `TapIngressSeq` gap triggers `OnStreamDiscontinuity()`, discarding the partial frame through the next `[00 00 80 7F]` tail and resuming clean 4-byte alignment on the following frame. |
| **Unaligned `JustFloat` tail (`tailPos % 4 != 0` or `tailPos > 64`)** | Consumes `[0 .. tailPos + 4)` in full (`ResyncCount++`), aligning byte `0` after the tail. |
| **Ring buffer wraps while live or while UI plot is Paused** | `CopyOrderedWindow` linearizes `[head..end)` + `[0..tail)` into `[0..count)` so `SignalXY` always receives strictly ascending `Xs` with zero wrap-around foldback lines. |
| **User zooms Y-axis with mouse wheel during live stream** | Automatically transitions `YScaleMode -> LockedManual` so 33 ms refreshes preserve the user's manual zoom until `Auto Y` is clicked. |

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Waveform/`)

- `CsvFireWaterWaveformParserTests`: plain CSV, `prefix:v1,v2`, prefix filtering, cross-chunk line assembly, and `OnStreamDiscontinuity()` discarding half-lines until next `\n`.
- `KeyValueRegexWaveformParserTests`: ANSI-wrapped tokens (`\x1b[32mV=3.31V\x1b[0m`), decimal & integer SI units (`V=3.31V T=42.5C T=42C I=5A GAIN=12dB RPM=1500rpm`), scientific notation, rejects hex literals (`PAYLOAD=0123456789ABCDEF`, `CRC=1234AB`) and digit-after-letter tokens (`ID=123A45`), custom named-group regex, `100 ms` timeout fail-closed.
- `JustFloatWaveformParserTests`:
  - Valid 4-channel frame, coalesced frames, byte-by-byte split frames, embedded `0x0A` (`\n`) preserved.
  - Unaligned tail (`tailPos == 5` or `tailPos == 68`) discards `[0 .. tailPos + 4)` and decodes the very next valid frame cleanly.
  - Frame containing one `NaN` float rejects the entire frame (`RejectedNonFiniteCount == 1`) without polluting valid channels.
  - `OnStreamDiscontinuity()` (triggered by `marker:data_loss:*` or `TapIngressSeq` gap, including with `SourceChannelFilter != 0`) drops pre-gap bytes, skips the post-gap tail fragment, and synchronizes cleanly on the next complete frame.
- `WaveformTapSoakTests`: 100,000 synthetic frames -> flat memory bounded by `CapacityPerChannel`, `CopyOrderedWindow` returns strictly non-decreasing `Xs` across multiple ring wraps, CSV export round-trip.
