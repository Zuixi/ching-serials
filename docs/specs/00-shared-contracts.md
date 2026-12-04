# Spec 00: Shared Core Contracts & Primitives

- **Namespace**: `ChingSerials.Core` (and sub-namespaces per block)
- **Role**: Single source of truth for cross-block value types, enums, and error classifications shared across Core blocks and consumed by `ChingSerials.App`.

---

## 1. Scope & Non-Goals

- **Owns**: Immutable value types (`DataFrame`, `SerialConfig`, `PinSignals`, `SendRequest`, `TrafficSnapshot`, `SessionState`), TX provenance (`FrameOrigin`), typed domain error enums (`SerialErrorKind`, `StorageErrorKind`), and common framing/encoding/line-ending enums.
- **Does NOT own**: UI view models, WinUI types, localized strings, or business logic.

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core;

public enum FrameDirection : byte
{
    Rx = 0,
    Tx = 1,
    Marker = 2 // Session markers: Connected, Disconnected, Reconnected, Error
}

// v2.1 (M11, ADR-0010): TX provenance stamped on the producing path; fits in existing struct padding (0-byte growth,
// asserted by DataFrameLayoutTests). Unknown = RX / system Marker / legacy frames; User = manual SendComposer AND manual
// Quick Command clicks / Ctrl+1..9 hotkeys; Automation = PeriodicSender, QuickCommandSequenceRunner (group run),
// AutoReplyTap, user InteractiveSequenceRunner; Mcp = agent-originated workspace-arbitrated writes and agent note Markers.
// Not persisted by FileRecorderTap / FrameExporter in v2.1 (file formats unchanged).
public enum FrameOrigin : byte
{
    Unknown = 0,
    User = 1,
    Automation = 2,
    Mcp = 3
}

public readonly record struct DataFrame(
    long SequenceId,
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    ReadOnlyMemory<byte> Payload,
    byte ChannelId = 0,                     // v2.0 (M9): 0 = Default single-port, 1 = Bus Channel A, 2 = Bus Channel B
    FrameOrigin Origin = FrameOrigin.Unknown); // v2.1 (M11): 0-byte overhead, Unknown default for RX/Marker

public enum SerialParity : byte { None, Odd, Even, Mark, Space }
public enum SerialStopBits : byte { One, OnePointFive, Two }
public enum SerialFlowControl : byte { None, RtsCts, XonXoff, RtsCtsXonXoff }

public sealed record SerialConfig(
    int BaudRate = 115200,
    int DataBits = 8,
    SerialParity Parity = SerialParity.None,
    SerialStopBits StopBits = SerialStopBits.One,
    SerialFlowControl FlowControl = SerialFlowControl.None,
    bool InitialDtr = false,
    bool InitialRts = false);

public readonly record struct PinSignals(
    bool Dtr,
    bool Rts,
    bool Cts,
    bool Dsr,
    bool Cd,
    bool Ri);

public enum SerialErrorKind : byte
{
    None = 0,
    PortNotFound,
    PortBusy,
    AccessDenied,
    InvalidConfig,
    DeviceRemoved,
    ReadFailed,
    WriteFailed,
    Timeout,
    Unknown
}

public enum SessionState : byte
{
    Disconnected = 0,
    Connecting,
    Connected,
    Reconnecting
}

public enum PayloadFormat : byte { Text, Hex, Mixed }
public enum ReceiveViewMode : byte { Text, Hex, HexAscii }
public enum TextEncodingKind : byte { Utf8, Gbk, Gb18030, Ascii }
public enum LineEndingKind : byte { None, Lf, Cr, CrLf }

public enum FramingMode : byte
{
    Auto = 0,        // Text -> Delimiter(\n) + timeout fallback; Hex/HexAscii -> Timeout(20ms)
    IdleTimeout,     // Flush after IdleTimeoutMs of silence
    Delimiter,       // Split on delimiter byte(s) + MaxBufferBytes / fallback timeout
    Immediate        // Emit each read chunk immediately
}

public sealed record FramingOptions(
    FramingMode Mode = FramingMode.Auto,
    int IdleTimeoutMs = 20,
    int TextFallbackTimeoutMs = 100,
    byte DelimiterByte = (byte)'\n',
    int MaxFrameBytes = 4096);

public sealed record SendRequest(
    string RawInput,
    PayloadFormat Format,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.None,
    string? ChecksumProviderId = null,
    FrameOrigin Origin = FrameOrigin.User); // v2.1 (M11): Automation for periodic / quick group run / auto-reply / sequences; Mcp set by workspace arbitration

public readonly record struct TrafficSnapshot(
    long RxBytes,
    long TxBytes,
    long RxFrames,
    long TxFrames,
    double RxBytesPerSecond,
    double TxBytesPerSecond);
```

---

## 3. Core Invariants

1. `DataFrame.SequenceId` is strictly monotonically increasing (`>= 1`) within a `PortSession` instance and never resets except on explicit `Clear()` or session recreation (or keeps monotonic even across Clear — see `04-session.md`: keeping monotonic across Clear avoids UI batcher race bugs!).
2. `DataFrame.Payload` MUST reference an immutable/owned byte array slice that is **never mutated** after emission (never pass a pooled reusable read buffer directly into `DataFrame`).
3. `SerialConfig.InitialDtr` and `InitialRts` default to `false` (never implicitly reset MCUs).
4. `SerialConfig` validation rule: `BaudRate > 0`, `DataBits` in `{5, 6, 7, 8}`.
5. **`ISessionTap.OnFrame` MUST be O(1) non-blocking**: no disk/network I/O, no UI dispatch, no unbounded lock waits, and it must not throw. The session pipeline fans out synchronously on a single hot task, so one blocking tap stalls the entire RX pipeline. Taps needing slow work (e.g., `FileRecorderTap`) MUST enqueue to their own async worker queue and return immediately (see `04-session.md` and `06-storage.md`).
6. **`DataFrame` is a fixed-layout struct**: exactly `48` bytes on x64 with the v2.1 field set, asserted by `DataFrameLayoutTests`. New fields are appended **after** existing ones with a default value; existing fields are never reordered, resized, or removed. `Origin` sits immediately after `ChannelId`. The positional `Deconstruct`/positional construction form is source-guarded because adding a parameter silently rebinds call sites — use named arguments or the explicit constructor for new code.
7. **Field-preserving copies**: any component that rebuilds a `DataFrame` (e.g., the Bus Monitor arrival-order merger) MUST copy **every** field, including `ChannelId` and `Origin`, so provenance survives fan-in (see `10-bus-monitor.md`).

---

## 4. Edge Cases Matrix

| Case | Expected Behavior |
|---|---|
| Custom non-standard baud rate (e.g., `74880`, `250000`, `1500000`) | Accepted by `SerialConfig`; validated only for `> 0`; driver-level rejection surfaces as `SerialErrorKind.InvalidConfig`. |
| Empty `Payload` on a `Marker` frame | Allowed; `Payload` may hold UTF-8 marker code or be empty depending on `SessionMarkerKind`. |
| `MaxFrameBytes` exceeded during continuous byte flood without `\n` or idle gap | Framer force-splits at `MaxFrameBytes` to guarantee bounded latency and frame size. |

---

## 5. Threading & Performance Budget

- All shared records/structs are immutable and safe to pass across threads without locks.
- `DataFrame`, `PinSignals`, and `TrafficSnapshot` are `readonly record struct`s to avoid heap allocations on hot paths.

---

## 6. Acceptance Criteria

- All shared contracts live in `ChingSerials.Core` with zero external UI or WinRT dependencies.
- `SerialConfig` record equality works cleanly for dirty-checking and profile persistence.
- v2.1: `DataFrameLayoutTests` asserts `Unsafe.SizeOf<DataFrame>() == 48` on x64, that the default `Origin` is `Unknown`, and that no source file uses positional `DataFrame` deconstruction/construction (see `04-session.md`).
