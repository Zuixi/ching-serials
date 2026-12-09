using System.Buffers.Binary;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Stateless Modbus RTU ADU encoder and context-aware decoder reusing <see cref="Crc16ModbusChecksum"/>.
/// Supports FC 01/02/03/04 (read), FC 05/06/0F/10 (write), standard 0x80+ exception responses,
/// and classifies other valid standard Modbus public FCs as <see cref="ModbusFrameKind.Unsupported"/>.
/// </summary>
public static partial class ModbusRtuCodec
{
    public const int MaxReadCoils = 2000;
    public const int MaxReadRegisters = 125;
    public const int MaxWriteCoils = 1968;
    public const int MaxWriteRegisters = 123;
    public const uint AddressSpaceLimit = 0x10000;

    public static byte[] BuildReadRequest(
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity)
    {
        if (!IsReadFunction(functionCode))
        {
            throw new ArgumentOutOfRangeException(nameof(functionCode), functionCode, "Expected a Modbus read function code (01-04).");
        }

        if (slaveId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slaveId), slaveId, "Broadcast slave address 0 is not valid for read requests.");
        }

        ValidateAddressRange(startAddress, quantity, MaxQuantityFor(functionCode));

        var frame = new byte[8];
        frame[0] = slaveId;
        frame[1] = (byte)functionCode;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), quantity);
        WriteCrc(frame);
        return frame;
    }

    public static byte[] BuildWriteSingleCoil(byte slaveId, ushort address, bool value)
    {
        var frame = new byte[8];
        frame[0] = slaveId;
        frame[1] = (byte)ModbusFunctionCode.WriteSingleCoil;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), address);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), value ? (ushort)0xFF00 : (ushort)0x0000);
        WriteCrc(frame);
        return frame;
    }

    public static byte[] BuildWriteSingleRegister(byte slaveId, ushort address, ushort value)
    {
        var frame = new byte[8];
        frame[0] = slaveId;
        frame[1] = (byte)ModbusFunctionCode.WriteSingleRegister;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), address);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), value);
        WriteCrc(frame);
        return frame;
    }

    public static byte[] BuildWriteMultipleCoils(byte slaveId, ushort startAddress, ReadOnlySpan<bool> values)
    {
        ValidateAddressRange(startAddress, values.Length, MaxWriteCoils);

        var byteCount = (values.Length + 7) / 8;
        var frame = new byte[9 + byteCount];
        frame[0] = slaveId;
        frame[1] = (byte)ModbusFunctionCode.WriteMultipleCoils;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)values.Length);
        frame[6] = (byte)byteCount;

        for (var i = 0; i < values.Length; i++)
        {
            if (values[i])
            {
                frame[7 + (i / 8)] |= (byte)(1 << (i % 8));
            }
        }

        WriteCrc(frame);
        return frame;
    }

    public static byte[] BuildWriteMultipleRegisters(byte slaveId, ushort startAddress, ReadOnlySpan<ushort> values)
    {
        ValidateAddressRange(startAddress, values.Length, MaxWriteRegisters);

        var byteCount = values.Length * 2;
        var frame = new byte[9 + byteCount];
        frame[0] = slaveId;
        frame[1] = (byte)ModbusFunctionCode.WriteMultipleRegisters;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)values.Length);
        frame[6] = (byte)byteCount;

        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(7 + (i * 2), 2), values[i]);
        }

        WriteCrc(frame);
        return frame;
    }

    public static bool IsValidAddressRange(ushort startAddress, int quantity, int maxQuantity) =>
        quantity >= 1
        && quantity <= maxQuantity
        && (uint)startAddress + (uint)quantity <= AddressSpaceLimit;

    public static bool IsCoilFunction(ModbusFunctionCode fc) =>
        fc is ModbusFunctionCode.ReadCoils
            or ModbusFunctionCode.ReadDiscreteInputs
            or ModbusFunctionCode.WriteSingleCoil
            or ModbusFunctionCode.WriteMultipleCoils;

    public static bool IsReadFunction(ModbusFunctionCode fc) =>
        fc is ModbusFunctionCode.ReadCoils
            or ModbusFunctionCode.ReadDiscreteInputs
            or ModbusFunctionCode.ReadHoldingRegisters
            or ModbusFunctionCode.ReadInputRegisters;

    public static int MaxQuantityFor(ModbusFunctionCode fc) => fc switch
    {
        ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs => MaxReadCoils,
        ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters => MaxReadRegisters,
        ModbusFunctionCode.WriteMultipleCoils => MaxWriteCoils,
        ModbusFunctionCode.WriteMultipleRegisters => MaxWriteRegisters,
        _ => 1,
    };

    public static bool IsKnownUnsupportedPublicFunction(byte fcRaw) =>
        fcRaw is 0x07 or 0x08 or 0x0B or 0x0C or 0x11 or 0x14 or 0x15 or 0x16 or 0x17 or 0x18 or 0x2B;

    public static string FormatExceptionName(ModbusExceptionCode code) => code switch
    {
        ModbusExceptionCode.IllegalFunction => "Illegal Function",
        ModbusExceptionCode.IllegalDataAddress => "Illegal Data Address",
        ModbusExceptionCode.IllegalDataValue => "Illegal Data Value",
        ModbusExceptionCode.SlaveDeviceFailure => "Slave Device Failure",
        ModbusExceptionCode.Acknowledge => "Acknowledge",
        ModbusExceptionCode.SlaveDeviceBusy => "Slave Device Busy",
        ModbusExceptionCode.MemoryParityError => "Memory Parity Error",
        ModbusExceptionCode.GatewayPathUnavailable => "Gateway Path Unavailable",
        ModbusExceptionCode.GatewayTargetFailedToRespond => "Gateway Target Failed",
        _ => "Unknown",
    };

    private static void ValidateAddressRange(ushort startAddress, int quantity, int maxQuantity)
    {
        if (quantity < 1 || quantity > maxQuantity)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), quantity, $"Quantity must be between 1 and {maxQuantity}.");
        }

        if ((uint)startAddress + (uint)quantity > AddressSpaceLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(quantity),
                quantity,
                $"Address range 0x{startAddress:X4} + {quantity} exceeds Modbus 16-bit limit (0x10000).");
        }
    }

    private static void WriteCrc(Span<byte> frame)
    {
        var crc = Crc16ModbusChecksum.ComputeValue(frame[..^2]);
        BinaryPrimitives.WriteUInt16LittleEndian(frame[^2..], crc);
    }
}
