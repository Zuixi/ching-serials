using System.Diagnostics.CodeAnalysis;
using ChingSerials.Core.Session;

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

public enum ModbusExceptionCode : byte
{
    None = 0x00,
    IllegalFunction = 0x01,
    IllegalDataAddress = 0x02,
    IllegalDataValue = 0x03,
    SlaveDeviceFailure = 0x04,
    Acknowledge = 0x05,
    SlaveDeviceBusy = 0x06,
    MemoryParityError = 0x08,
    GatewayPathUnavailable = 0x0A,
    GatewayTargetFailedToRespond = 0x0B,
}

[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Standard Modbus register data type names.")]
public enum ModbusDataFormat : byte
{
    UInt16 = 0,
    Int16 = 1,
    Hex16 = 2,
    Binary16 = 3,
    UInt32 = 4,
    Int32 = 5,
    Float32 = 6,
}

public enum ModbusByteOrder : byte
{
    Abcd = 0,
    Cdab = 1,
    Badc = 2,
    Dcba = 3,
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
    Exception = 3,
    InvalidResponse = 4,
    Cancelled = 5,
    TransportError = 6,
    InvalidRequest = 7,
}

/// <summary>
/// Persisted Modbus RTU master preferences saved to <c>modbus-config.json</c>.
/// </summary>
public sealed record ModbusMasterConfig(
    byte SlaveId = 1,
    ModbusFunctionCode ReadFunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
    ushort StartAddress = 0,
    ushort Quantity = 10,
    int PollIntervalMs = 1000,
    int TimeoutMs = 500,
    ModbusDataFormat DataFormat = ModbusDataFormat.UInt16,
    ModbusByteOrder ByteOrder = ModbusByteOrder.Abcd,
    bool HexAddressDisplay = false,
    ModbusFunctionCode WriteFunctionCode = ModbusFunctionCode.WriteSingleRegister,
    ushort WriteAddress = 0,
    string WriteValueText = "0");

public readonly record struct ModbusPendingRequest(
    byte SlaveId,
    ModbusFunctionCode FunctionCode,
    ushort StartAddress,
    ushort Quantity,
    ushort SingleValue,
    byte ChannelId,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Structured result of decoding a Modbus RTU ADU. When <see cref="IsCrcValid"/> is <see langword="true"/>,
/// <see cref="ExpectedCrc"/> equals <see cref="ActualCrc"/> (the framer-verified live path avoids
/// redundant CRC recomputation); when <see langword="false"/>, <see cref="ExpectedCrc"/> holds the
/// computed CRC16-Modbus over <c>RawBytes[..^2]</c>.
/// </summary>
public sealed record ModbusDecodedFrame(
    long SequenceId,
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    byte ChannelId,
    ModbusFrameKind Kind,
    byte SlaveId,
    byte FunctionCodeRaw,
    ModbusExceptionCode ExceptionCode,
    ushort? StartAddress,
    ushort? Quantity,
    ushort[] Registers,
    bool[] Coils,
    byte[] RawBytes,
    bool IsCrcValid,
    ushort ExpectedCrc,
    ushort ActualCrc);

public sealed record ModbusTransactionResult(
    long TransactionId,
    bool Succeeded,
    ModbusErrorKind ErrorKind,
    ModbusExceptionCode ExceptionCode,
    string? ErrorDetail,
    ModbusFunctionCode FunctionCode,
    byte SlaveId,
    ushort StartAddress,
    ushort Quantity,
    ushort[] Registers,
    bool[] Coils,
    ModbusDecodedFrame? ResponseFrame,
    int ElapsedMs,
    int? ExpectedCount = null,
    int? ActualCount = null);

public readonly record struct ModbusMasterStatus(
    bool IsPolling,
    bool IsBusy,
    long SuccessCount,
    long ErrorCount,
    ModbusTransactionResult? LastResult);

/// <summary>
/// Strictly passive Modbus RTU frame decoder consuming pre-framing raw bytes (<see cref="ISessionByteTap"/>).
/// Reference-counted via <see cref="AcquireConsumer"/> so decoding costs zero CPU/allocations while no
/// UI view or master transaction is actively observing traffic.
/// </summary>
public interface IModbusDecoderTap : ISessionByteTap, IDisposable
{
    IDisposable AcquireConsumer();

    IReadOnlyList<ModbusDecodedFrame> GetFrames();

    void Backfill(IReadOnlyList<DataFrame> frames, int baudRate = 115200);

    void Clear();

    event EventHandler<ModbusDecodedFrame>? FrameDecoded;

    event EventHandler? Cleared;
}

/// <summary>
/// Active Modbus RTU master engine for Serial tabs. Extends <see cref="IModbusDecoderTap"/> so
/// manual TX/RX bytes and master transactions share a single RTU-framed decoded stream.
/// </summary>
public interface IModbusMasterEngine : IModbusDecoderTap, IAsyncDisposable
{
    ModbusMasterStatus Status { get; }

    event EventHandler<ModbusMasterStatus>? StatusChanged;

    Task<ModbusTransactionResult> ReadOnceAsync(
        IPortSession session,
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        int timeoutMs = 500,
        CancellationToken ct = default);

    Task<ModbusTransactionResult> WriteSingleCoilAsync(
        IPortSession session,
        byte slaveId,
        ushort address,
        bool value,
        int timeoutMs = 500,
        CancellationToken ct = default);

    Task<ModbusTransactionResult> WriteSingleRegisterAsync(
        IPortSession session,
        byte slaveId,
        ushort address,
        ushort value,
        int timeoutMs = 500,
        CancellationToken ct = default);

    Task<ModbusTransactionResult> WriteMultipleCoilsAsync(
        IPortSession session,
        byte slaveId,
        ushort startAddress,
        ReadOnlyMemory<bool> values,
        int timeoutMs = 500,
        CancellationToken ct = default);

    Task<ModbusTransactionResult> WriteMultipleRegistersAsync(
        IPortSession session,
        byte slaveId,
        ushort startAddress,
        ReadOnlyMemory<ushort> values,
        int timeoutMs = 500,
        CancellationToken ct = default);

    void StartPolling(
        IPortSession session,
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        int intervalMs,
        int timeoutMs = 500);

    Task StopPollingAsync();
}

public interface IModbusConfigStore
{
    ModbusMasterConfig Current { get; }

    event EventHandler<ModbusMasterConfig>? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task SaveAsync(ModbusMasterConfig config, CancellationToken ct = default);
}
