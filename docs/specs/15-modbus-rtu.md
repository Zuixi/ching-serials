# Spec 15: Modbus RTU Master & Passive Frame Decoder (`ChingSerials.Core.Modbus`)

- **Owned Core Directory**: `src/ChingSerials.Core/Modbus/`
- **Owned App Directory**: `src/ChingSerials.App/Panels/Modbus/`
- **Related ADRs**: [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md), [ADR-0017](../adr/0017-modbus-rtu-raw-byte-tap-and-framer.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - **Dedicated RTU Framer (`ModbusRtuFramer`)**: consumes pre-framing `RawByteChunk`s via `ISessionByteTap` (baud-rate `t3.5` silent interval, 256-byte ADU ceiling, CRC16-validated early PDU boundary splitting). Completely decoupled from viewport Text/HEX display framing.
  - **Stateless RTU Codec (`ModbusRtuCodec`)**: encodes/decodes standard Modbus RTU public function codes `0x01`, `0x02`, `0x03`, `0x04` (read) and `0x05`, `0x06`, `0x0F`, `0x10` (write), plus `0x80+` exception frames. Reuses `Crc16ModbusChecksum.ComputeValue`.
  - **Register Value Codec (`ModbusRegisterCodec`)**: lossless formatting/parsing for `UInt16`, `Int16`, `Hex16`, `Binary16`, `UInt32`, `Int32`, and round-trip (`"R"`) IEEE-754 `Float32` across `ABCD`, `CDAB`, `BADC`, and `DCBA` byte/word orders.
  - **Passive Decoder Tap (`IModbusDecoderTap`, `ModbusDecoderTap`)**: reference-counted consumer enablement (`AcquireConsumer()`), bounded 500-frame ring buffer, cross-direction (TX/RX) and cross-channel (Bus Monitor CH-A/CH-B) request-response pairing, and historical `Backfill(...)`.
  - **Active Master Engine (`IModbusMasterEngine`, `ModbusMasterEngine`)**: serialized arm-before-send transactions, strict request-response reconciliation, broadcast write support (`SlaveId == 0`, forbidden for reads), single-owner CTS `PeriodicTimer` polling with auto-stop on disconnect, and monotonic `TransactionId` tagging.
  - **Config Persistence (`IModbusConfigStore`, `ModbusConfigStore`)**: multi-instance-safe atomic JSON persistence of the last-used master configuration in `<DataDirectory>/modbus-config.json`.
  - **UI Plugin (`ModbusPanel`, `ModbusView`, shared `ModbusDecoderView`)**: full Master + Decoder tool panel for Serial tabs and strictly-passive right-hand Decoder drawer for Bus Monitor tabs.
- **Does NOT own**:
  - Modbus TCP / ASCII framing.
  - Modbus Slave simulation.
  - Modifying `PortSession`'s display framing options (`UpdateFraming`).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Modbus;

public enum ModbusFunctionCode : byte
{
    ReadCoils = 0x01,
    ReadDiscreteInputs = 0x02,
    ReadHoldingRegisters = 0x03,
    ReadInputRegisters = 0x04,
    WriteSingleCoil = 0x05,
    WriteSingleRegister = 0x06,
    WriteMultipleCoils = 0x0F,
    WriteMultipleRegisters = 0x10,
}

public enum ModbusFrameKind : byte
{
    Request = 0,
    Response = 1,
    Exception = 2,
    InvalidCrc = 3,
    Malformed = 4,
    Unsupported = 5,
}

public enum ModbusErrorKind : byte
{
    None = 0,
    NotConnected = 1,
    Timeout = 2,
    CrcError = 3,
    Exception = 4,
    InvalidResponse = 5,
    Cancelled = 6,
    Busy = 7,
    TransportError = 8,
    InvalidRequest = 9,
}

public interface IModbusDecoderTap : ISessionByteTap, IDisposable
{
    IDisposable AcquireConsumer();
    IReadOnlyList<ModbusDecodedFrame> GetFrames();
    void Backfill(IReadOnlyList<DataFrame> frames, int baudRate = 115200);
    void Clear();
    event EventHandler<ModbusDecodedFrame>? FrameDecoded;
    event EventHandler? Cleared;
}

public interface IModbusMasterEngine : IModbusDecoderTap, IAsyncDisposable
{
    ModbusMasterStatus Status { get; }
    event EventHandler<ModbusMasterStatus>? StatusChanged;

    Task<ModbusTransactionResult> ReadOnceAsync(
        IPortSession session, byte slaveId, ModbusFunctionCode functionCode,
        ushort startAddress, ushort quantity, int timeoutMs = 500, CancellationToken ct = default);
    Task<ModbusTransactionResult> WriteSingleCoilAsync(
        IPortSession session, byte slaveId, ushort address, bool value,
        int timeoutMs = 500, CancellationToken ct = default);
    Task<ModbusTransactionResult> WriteSingleRegisterAsync(
        IPortSession session, byte slaveId, ushort address, ushort value,
        int timeoutMs = 500, CancellationToken ct = default);
    Task<ModbusTransactionResult> WriteMultipleCoilsAsync(
        IPortSession session, byte slaveId, ushort startAddress, ReadOnlyMemory<bool> values,
        int timeoutMs = 500, CancellationToken ct = default);
    Task<ModbusTransactionResult> WriteMultipleRegistersAsync(
        IPortSession session, byte slaveId, ushort startAddress, ReadOnlyMemory<ushort> values,
        int timeoutMs = 500, CancellationToken ct = default);

    void StartPolling(
        IPortSession session, byte slaveId, ModbusFunctionCode functionCode,
        ushort startAddress, ushort quantity, int intervalMs, int timeoutMs = 500);
    Task StopPollingAsync();
}
```

---

## 3. Protocol & Validation Invariants

1. **Address space bounds**: Every request builder and engine validator rejects `(uint)startAddress + quantity > 0x10000` and enforces Modbus specification quantity ceilings (`FC01/02`: 2000, `FC03/04`: 125, `FC0F`: 1968, `FC10`: 123).
2. **Broadcast semantics**: `SlaveId == 0` is rejected with `ModbusErrorKind.InvalidRequest` for all read function codes (`0x01–0x04`); broadcast writes complete immediately after TX without awaiting a reply.
3. **Strict frame decoding**:
   - `FC05` accepts only `0xFF00` (ON) and `0x0000` (OFF); any other 16-bit value is classified `Malformed`.
   - `FC0F` requires `byteCount == ceil(quantity / 8)` and exact frame length `9 + byteCount`; `FC10` requires `byteCount == 2 * quantity` and exact frame length `9 + byteCount`.
   - Valid-CRC standard Modbus public FCs outside the implemented set (`0x07, 0x08, 0x0B, 0x0C, 0x11, 0x14–0x18, 0x2B`) are classified `Unsupported` rather than `Malformed`.
   - Unpaired `FC01/02` responses report `Quantity = null` rather than fabricating padding bits as exact coil count.
4. **Strict transaction matching & reconciliation**:
   - `MatchesWaiter` ignores `InvalidCrc` and `Malformed` frames so split/noisy fragments do not falsely fail a transaction as a device CRC error before timeout or a valid reply arrives.
   - Read responses are reconciled against the requested register count (`FC03/04`) or coil byte count (`FC01/02`); write responses are reconciled against echoed address, quantity, and value (`FC05/06`). Mismatches return `ModbusErrorKind.InvalidResponse` with `ExpectedCount`/`ActualCount`.
5. **Workspace TX arbitration & zero-cost idle**:
   - All Serial-tab Master reads, writes, and polling enter `SessionWorkspace._txGate` (`ExecuteModbusTransactionAsync` / `StartModbusPollingAsync`), enforcing user-always-wins arbitration with `InteractiveSequenceRunner` and MCP operations.
   - When the Modbus view/drawer is closed and no Master transaction or polling loop is running, `IModbusDecoderTap.IsEnabled` is `false`.
