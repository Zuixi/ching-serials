# Spec 02: Transport Block (`ChingSerials.Core.Transport`)

- **Owned Directory**: `src/ChingSerials.Core/Transport/`
- **Related ADR**: [ADR-0002](../adr/0002-serialportstream-over-system-io-ports.md), [Serial Quirks](../standards/serial-quirks.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - `ISerialTransport` abstraction and `ISerialTransportFactory`.
  - Production implementation `SerialPortStreamTransport` wrapping `RJCP.IO.Ports.SerialPortStream`.
  - Test/benchmark implementation `LoopbackSerialTransport` (pure in-memory async pipe with simulated baud/flood injection and simulated unplug errors).
  - Passive-monitoring wrapper `ReadOnlySerialTransportDecorator` (v2.0 `M9`, enforces zero-write and zero-pin-mutation safety on live buses; see [Spec 10](10-bus-monitor.md)).
  - Mapping OS/driver exceptions into typed `SerialTransportException(SerialErrorKind, string? DiagnosticDetail)`.
  - Explicit DTR/RTS control and live `PinSignals` (`CTS`, `DSR`, `CD`, `RI`) reporting.
- **Does NOT own**: Packet framing, ring buffering, auto-reconnect, or port discovery.

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Transport;

public sealed class SerialTransportException : Exception
{
    public SerialErrorKind Kind { get; }
    public SerialTransportException(SerialErrorKind kind, string message, Exception? inner = null)
        : base(message, inner) => Kind = kind;
}

public interface ISerialTransport : IAsyncDisposable
{
    bool IsOpen { get; }
    string? PortName { get; }
    PinSignals CurrentPins { get; }
    event EventHandler<PinSignals>? PinChanged;

    Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default);
    Task CloseAsync(CancellationToken ct = default);

    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);

    void SetDtr(bool enabled);
    void SetRts(bool enabled);
    Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default);
    void FlushBuffers();
}

public interface ISerialTransportFactory
{
    // Parameterless by design: App-level per-tab scoped SwitchableSerialTransportFactory returns a
    // per-connection SwitchableSerialTransport that resolves virtual DEMO-* ports (tracked by normalized
    // port name inside that tab's factory for InjectRx) vs. SerialPortStreamTransport inside OpenAsync,
    // avoiding cross-tab mutable factory races (ADR-0008).
    ISerialTransport Create();
}

// v2.0 (M9): Defense-in-depth read-only transport wrapper for passive Bus Monitor sessions.
public sealed class ReadOnlySerialTransportDecorator(ISerialTransport inner) : ISerialTransport;
```

**Baud rate rules** (`BaudRateRules`, `ChingSerials.Core`): custom rates are first-class. Valid range is
`110..4_000_000`; standard presets are provided for the UI dropdown, and `BuildOptions`/`RecordRecent`
order recently used rates first (capped at 5). The transport layer still only enforces `BaudRate > 0`;
the app applies the UI range so unusual rates remain possible when needed.

---

## 3. Core Flows

### `OpenAsync(portName, config, ct)`
1. Validate `portName` (non-empty) and `config` (`BaudRate > 0`, `DataBits` in `5..8`). Throw `SerialTransportException(SerialErrorKind.InvalidConfig)` on failure.
2. Construct and configure `SerialPortStream`:
   - `PortName = portName` (do NOT prepend `\\.\`; `SerialPortStream` handles `COM10+`).
   - `BaudRate`, `DataBits`, `Parity`, `StopBits`, `Handshake`.
   - `ReadBufferSize = 65536`, `WriteBufferSize = 16384`.
   - **Explicitly set `DtrEnable = config.InitialDtr` and `RtsEnable = config.InitialRts` BEFORE `Open()`** (note: if `Handshake` is `RtsCts` or `RtsCtsXonXoff`, do not conflict with hardware RTS control — document and guard appropriately).
3. Execute `stream.Open()` on a background thread (`Task.Run`) with cancellation support so hung Bluetooth COM ports cannot block callers.
4. Subscribe to `stream.PinChanged` and snapshot initial `CurrentPins`.

### Exception Classification (`SerialErrorClassifier`)
Pure static helper mapping raw exceptions to `SerialErrorKind`:
- `UnauthorizedAccessException` -> check Win32/HResult or port existence -> `PortBusy` (when port exists and is locked by another process) vs `AccessDenied` vs `DeviceRemoved` (if triggered during active `ReadAsync`).
- `FileNotFoundException` / `DirectoryNotFoundException` -> `PortNotFound`.
- `ArgumentOutOfRangeException` / `ArgumentException` -> `InvalidConfig`.
- `IOException` during active read/write -> inspect HResult (`ERROR_BAD_COMMAND` / `ERROR_GEN_FAILURE` / `ERROR_DEVICE_NOT_CONNECTED` / `ERROR_OPERATION_ABORTED`) -> `DeviceRemoved` or `ReadFailed`/`WriteFailed`.
- `TimeoutException` -> `Timeout`.

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Device unplugged during pending `ReadAsync`** | Catch `IOException` / `UnauthorizedAccessException` / `ObjectDisposedException`, immediately close & dispose the underlying `SerialPortStream` handle so Windows releases the COM port name, and throw `SerialTransportException(SerialErrorKind.DeviceRemoved)`. |
| **`ReadAsync` returns `0` bytes unexpectedly while port was open** | Treat as stream closed / `DeviceRemoved` if cancellation was not requested. |
| **Setting `SetRts()` while `FlowControl == RtsCts`** | No-op or guard safely without crashing (hardware owns RTS under RTS/CTS handshake). |
| **Concurrent `WriteAsync` calls** (e.g., user hits Send while `PeriodicSender` fires) | Serialize writes inside `SerialPortStreamTransport` via `SemaphoreSlim(1, 1)` so frames never interleave mid-packet! |
| **Closing while `ReadAsync` is blocked** | `CloseAsync` cancels/closes stream cleanly; `ReadAsync` terminates via `OperationCanceledException` without surfacing a spurious error to the user. |
| **Double `CloseAsync` / `DisposeAsync`** | Idempotent and thread-safe. |

---

## 5. Threading & Performance Budget

- **Minimum package version**: `SerialPortStream >= 3.0.5` (includes PL2303 flush fix).
- **Strict byte API only**: Call `Stream.ReadAsync(Memory<byte>)` / `WriteAsync(ReadOnlyMemory<byte>)`; never use character APIs or `BytesToWrite` (unreliable on CP210x/PL2303).
- **Strict close order**: `CloseAsync` must only be called after the read loop has stopped (or must cancel pending reads and await handle release cleanly) to avoid kernel driver stalls/BSODs.
- Supports **one active reader** (`ReadAsync` loop) and **multiple concurrent writers** (serialized by an internal async write lock).
- `ReadAsync` operates directly on caller-supplied `Memory<byte>` (zero extra buffer copies in Transport).
- `PinChanged` raises lightweight `PinSignals` struct snapshots.

---

## 6. Acceptance Criteria & Tests

- **Unit Tests (`Core.Tests`)**:
  - `SerialErrorClassifierTests`: verifies all exception-to-`SerialErrorKind` mappings.
  - `LoopbackSerialTransportTests`: echo round-trip, concurrent writes do not interleave, simulated unplug emits `DeviceRemoved`, DTR/RTS state changes fire `PinChanged`.
- **Integration Tests (`IntegrationTests` via `com0com`)**:
  - Open `COM_A` and `COM_B`, exchange binary payloads (all 256 byte values `0x00..0xFF`) at 115200 and 921600 baud.
  - Opening an already-open port throws `SerialTransportException` with `Kind == SerialErrorKind.PortBusy`.
  - Works on `COM10` or higher.
  - `Dtr`/`Rts` toggles are observed via `CurrentPins` / `PinChanged` across loopback/virtual pins where supported.
