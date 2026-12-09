using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Modbus;

public static partial class ModbusRtuCodec
{
    public static ModbusDecodedFrame? TryDecode(DataFrame frame, ModbusPendingRequest? pending = null)
    {
        if (frame.Direction == FrameDirection.Marker)
        {
            return null;
        }

        var span = frame.Payload.Span;
        if (span.Length < 4)
        {
            return null;
        }

        var raw = span.ToArray();
        var slaveId = span[0];
        var fcRaw = span[1];
        var expectedCrc = Crc16ModbusChecksum.ComputeValue(span[..^2]);
        var actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(span[^2..]);
        var crcValid = expectedCrc == actualCrc;

        if (!crcValid)
        {
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"CRC 0x{actualCrc:X4} != 0x{expectedCrc:X4} · {span.Length}B");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.InvalidCrc, slaveId, fcRaw, ModbusExceptionCode.None,
                null, null, [], [], raw, IsCrcValid: false, expectedCrc, actualCrc, summary);
        }

        // Standard Modbus RTU exception response: [Slave][FC|0x80][ExceptionCode][CRCLo][CRCHi]
        if ((fcRaw & 0x80) != 0 && span.Length == 5)
        {
            var exCode = (ModbusExceptionCode)span[2];
            var baseFc = (byte)(fcRaw & 0x7F);
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"EX FC{baseFc:X2} · 0x{span[2]:X2} ({FormatExceptionName(exCode)})");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Exception, slaveId, fcRaw, exCode,
                pending?.StartAddress, pending?.Quantity, [], [], raw,
                IsCrcValid: true, expectedCrc, actualCrc, summary);
        }

        if (!Enum.IsDefined((ModbusFunctionCode)fcRaw))
        {
            var isUnsupported = IsKnownUnsupportedPublicFunction(fcRaw);
            var kind = isUnsupported ? ModbusFrameKind.Unsupported : ModbusFrameKind.Malformed;
            var summary = isUnsupported
                ? string.Create(CultureInfo.InvariantCulture, $"FC{fcRaw:X2} · {span.Length}B")
                : string.Create(CultureInfo.InvariantCulture, $"FC{fcRaw:X2} ! · {span.Length}B");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                kind, slaveId, fcRaw, ModbusExceptionCode.None,
                null, null, [], [], raw, IsCrcValid: true, expectedCrc, actualCrc, summary);
        }

        var fc = (ModbusFunctionCode)fcRaw;
        return fc switch
        {
            ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs =>
                DecodeReadCoilsOrInputs(frame, span, raw, slaveId, fc, expectedCrc, actualCrc, pending),
            ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters =>
                DecodeReadRegisters(frame, span, raw, slaveId, fc, expectedCrc, actualCrc, pending),
            ModbusFunctionCode.WriteSingleCoil =>
                DecodeWriteSingleCoil(frame, span, raw, slaveId, expectedCrc, actualCrc, pending),
            ModbusFunctionCode.WriteSingleRegister =>
                DecodeWriteSingleRegister(frame, span, raw, slaveId, expectedCrc, actualCrc, pending),
            ModbusFunctionCode.WriteMultipleCoils =>
                DecodeWriteMultipleCoils(frame, span, raw, slaveId, expectedCrc, actualCrc),
            ModbusFunctionCode.WriteMultipleRegisters =>
                DecodeWriteMultipleRegisters(frame, span, raw, slaveId, expectedCrc, actualCrc),
            _ => null,
        };
    }

    private static ModbusDecodedFrame DecodeReadCoilsOrInputs(
        DataFrame frame,
        ReadOnlySpan<byte> span,
        byte[] raw,
        byte slaveId,
        ModbusFunctionCode fc,
        ushort expectedCrc,
        ushort actualCrc,
        ModbusPendingRequest? pending)
    {
        var matchesPendingResponse = pending is { } p
            && p.SlaveId == slaveId
            && p.FunctionCode == fc
            && span.Length >= 5
            && span[2] == span.Length - 5
            && span[2] == (p.Quantity + 7) / 8
            && IsOppositeDirectionOrChannel(frame, p);

        var isResponse = matchesPendingResponse
            || (frame.Direction == FrameDirection.Rx && span.Length >= 5 && span[2] == span.Length - 5 && (span.Length != 8 || matchesPendingResponse))
            || (span.Length != 8 && span.Length >= 5 && span[2] == span.Length - 5);

        if (isResponse && span.Length >= 5 && span[2] == span.Length - 5 && span[2] >= 1)
        {
            var byteCount = span[2];
            var totalBits = matchesPendingResponse ? pending!.Value.Quantity : byteCount * 8;
            var coils = UnpackCoils(span.Slice(3, byteCount), totalBits);
            ushort? startAddr = matchesPendingResponse ? pending!.Value.StartAddress : null;
            ushort? knownQty = matchesPendingResponse ? pending!.Value.Quantity : null;
            var summary = FormatCoilResponseSummary(fc, startAddr, knownQty, byteCount, coils);
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)fc, ModbusExceptionCode.None,
                startAddr, knownQty, [], coils, raw, true, expectedCrc, actualCrc, summary);
        }

        if (span.Length == 8)
        {
            var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var qty = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            if (!IsValidAddressRange(addr, qty, MaxReadCoils))
            {
                return Malformed(frame, raw, slaveId, (byte)fc, expectedCrc, actualCrc);
            }

            var summary = string.Create(CultureInfo.InvariantCulture, $"FC{(byte)fc:X2} @0x{addr:X4} ×{qty}");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)fc, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc, summary);
        }

        return Malformed(frame, raw, slaveId, (byte)fc, expectedCrc, actualCrc);
    }

    private static ModbusDecodedFrame DecodeReadRegisters(
        DataFrame frame,
        ReadOnlySpan<byte> span,
        byte[] raw,
        byte slaveId,
        ModbusFunctionCode fc,
        ushort expectedCrc,
        ushort actualCrc,
        ModbusPendingRequest? pending)
    {
        if (span.Length == 8)
        {
            var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var qty = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            if (!IsValidAddressRange(addr, qty, MaxReadRegisters))
            {
                return Malformed(frame, raw, slaveId, (byte)fc, expectedCrc, actualCrc);
            }

            var summary = string.Create(CultureInfo.InvariantCulture, $"FC{(byte)fc:X2} @0x{addr:X4} ×{qty}");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)fc, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc, summary);
        }

        if (span.Length >= 7 && span[2] == span.Length - 5 && (span[2] % 2) == 0 && span[2] >= 2)
        {
            var regCount = span[2] / 2;
            var regs = new ushort[regCount];
            for (var i = 0; i < regCount; i++)
            {
                regs[i] = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(3 + (i * 2), 2));
            }

            ushort? startAddr = pending is { } p && p.SlaveId == slaveId && p.FunctionCode == fc && IsOppositeDirectionOrChannel(frame, p)
                ? p.StartAddress
                : null;
            var summary = FormatRegisterList(string.Create(CultureInfo.InvariantCulture, $"FC{(byte)fc:X2}"), startAddr, regs);
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)fc, ModbusExceptionCode.None,
                startAddr, (ushort)regCount, regs, [], raw, true, expectedCrc, actualCrc, summary);
        }

        return Malformed(frame, raw, slaveId, (byte)fc, expectedCrc, actualCrc);
    }

    private static ModbusDecodedFrame DecodeWriteSingleCoil(
        DataFrame frame,
        ReadOnlySpan<byte> span,
        byte[] raw,
        byte slaveId,
        ushort expectedCrc,
        ushort actualCrc,
        ModbusPendingRequest? pending)
    {
        if (span.Length != 8)
        {
            return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteSingleCoil, expectedCrc, actualCrc);
        }

        var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
        var rawVal = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));

        // Modbus spec §6.5: FC05 permits only 0xFF00 (ON) or 0x0000 (OFF).
        if (rawVal is not (0xFF00 or 0x0000))
        {
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Malformed, slaveId, (byte)ModbusFunctionCode.WriteSingleCoil, ModbusExceptionCode.None,
                addr, 1, [], [], raw, true, expectedCrc, actualCrc,
                string.Create(CultureInfo.InvariantCulture, $"FC05 @0x{addr:X4} = 0x{rawVal:X4} !"));
        }

        var isOn = rawVal == 0xFF00;
        var isResponse = IsEchoResponse(frame, slaveId, ModbusFunctionCode.WriteSingleCoil, addr, rawVal, pending);
        var kind = isResponse ? ModbusFrameKind.Response : ModbusFrameKind.Request;
        var summary = string.Create(CultureInfo.InvariantCulture, $"FC05 @0x{addr:X4} = {(isOn ? "1 (0xFF00)" : "0 (0x0000)")}");

        return new ModbusDecodedFrame(
            frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
            kind, slaveId, (byte)ModbusFunctionCode.WriteSingleCoil, ModbusExceptionCode.None,
            addr, 1, [], [isOn], raw, true, expectedCrc, actualCrc, summary);
    }

    private static ModbusDecodedFrame DecodeWriteSingleRegister(
        DataFrame frame,
        ReadOnlySpan<byte> span,
        byte[] raw,
        byte slaveId,
        ushort expectedCrc,
        ushort actualCrc,
        ModbusPendingRequest? pending)
    {
        if (span.Length != 8)
        {
            return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteSingleRegister, expectedCrc, actualCrc);
        }

        var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
        var val = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
        var isResponse = IsEchoResponse(frame, slaveId, ModbusFunctionCode.WriteSingleRegister, addr, val, pending);
        var kind = isResponse ? ModbusFrameKind.Response : ModbusFrameKind.Request;
        var summary = string.Create(CultureInfo.InvariantCulture, $"FC06 @0x{addr:X4} = {val} (0x{val:X4})");

        return new ModbusDecodedFrame(
            frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
            kind, slaveId, (byte)ModbusFunctionCode.WriteSingleRegister, ModbusExceptionCode.None,
            addr, 1, [val], [], raw, true, expectedCrc, actualCrc, summary);
    }

    private static ModbusDecodedFrame DecodeWriteMultipleCoils(
        DataFrame frame,
        ReadOnlySpan<byte> span,
        byte[] raw,
        byte slaveId,
        ushort expectedCrc,
        ushort actualCrc)
    {
        if (span.Length == 8)
        {
            var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var qty = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            if (!IsValidAddressRange(addr, qty, MaxWriteCoils))
            {
                return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteMultipleCoils, expectedCrc, actualCrc);
            }

            var summary = string.Create(CultureInfo.InvariantCulture, $"FC0F @0x{addr:X4} ×{qty}");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)ModbusFunctionCode.WriteMultipleCoils, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc, summary);
        }

        if (span.Length >= 10)
        {
            var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var qty = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            var byteCount = span[6];
            var expectedBytes = (qty + 7) / 8;

            // Modbus spec §6.11: byteCount must equal ceil(qty / 8) and frame length == 9 + byteCount.
            if (!IsValidAddressRange(addr, qty, MaxWriteCoils)
                || byteCount != expectedBytes
                || span.Length != 9 + byteCount)
            {
                return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteMultipleCoils, expectedCrc, actualCrc);
            }

            var coils = UnpackCoils(span.Slice(7, byteCount), qty);
            var summary = string.Create(CultureInfo.InvariantCulture, $"FC0F @0x{addr:X4} ×{qty}");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)ModbusFunctionCode.WriteMultipleCoils, ModbusExceptionCode.None,
                addr, qty, [], coils, raw, true, expectedCrc, actualCrc, summary);
        }

        return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteMultipleCoils, expectedCrc, actualCrc);
    }

    private static ModbusDecodedFrame DecodeWriteMultipleRegisters(
        DataFrame frame,
        ReadOnlySpan<byte> span,
        byte[] raw,
        byte slaveId,
        ushort expectedCrc,
        ushort actualCrc)
    {
        if (span.Length == 8)
        {
            var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var qty = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            if (!IsValidAddressRange(addr, qty, MaxWriteRegisters))
            {
                return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteMultipleRegisters, expectedCrc, actualCrc);
            }

            var summary = string.Create(CultureInfo.InvariantCulture, $"FC10 @0x{addr:X4} ×{qty}");
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)ModbusFunctionCode.WriteMultipleRegisters, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc, summary);
        }

        if (span.Length >= 11)
        {
            var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var qty = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            var byteCount = span[6];

            // Modbus spec §6.12: byteCount must equal 2 * qty and frame length == 9 + byteCount.
            if (!IsValidAddressRange(addr, qty, MaxWriteRegisters)
                || byteCount != qty * 2
                || span.Length != 9 + byteCount)
            {
                return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteMultipleRegisters, expectedCrc, actualCrc);
            }

            var regs = new ushort[qty];
            for (var i = 0; i < qty; i++)
            {
                regs[i] = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(7 + (i * 2), 2));
            }

            var summary = FormatRegisterList("FC10", addr, regs);
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)ModbusFunctionCode.WriteMultipleRegisters, ModbusExceptionCode.None,
                addr, qty, regs, [], raw, true, expectedCrc, actualCrc, summary);
        }

        return Malformed(frame, raw, slaveId, (byte)ModbusFunctionCode.WriteMultipleRegisters, expectedCrc, actualCrc);
    }

    private static bool IsOppositeDirectionOrChannel(DataFrame frame, ModbusPendingRequest pending)
    {
        if (frame.ChannelId != BusChannelIds.Default && pending.ChannelId != BusChannelIds.Default)
        {
            return frame.ChannelId != pending.ChannelId;
        }

        return frame.Direction == FrameDirection.Rx;
    }

    private static bool IsEchoResponse(
        DataFrame frame,
        byte slaveId,
        ModbusFunctionCode fc,
        ushort addr,
        ushort value,
        ModbusPendingRequest? pending)
    {
        if (frame.Direction == FrameDirection.Tx)
        {
            return false;
        }

        if (pending is { } p
            && p.SlaveId == slaveId
            && p.FunctionCode == fc
            && p.StartAddress == addr
            && p.SingleValue == value
            && IsOppositeDirectionOrChannel(frame, p))
        {
            return true;
        }

        return frame.ChannelId == BusChannelIds.Default && frame.Direction == FrameDirection.Rx;
    }

    private static bool[] UnpackCoils(ReadOnlySpan<byte> bytes, int count)
    {
        var maxBits = Math.Min(count, bytes.Length * 8);
        var coils = new bool[maxBits];
        for (var i = 0; i < maxBits; i++)
        {
            coils[i] = (bytes[i / 8] & (1 << (i % 8))) != 0;
        }

        return coils;
    }

    private static string FormatRegisterList(string prefix, ushort? startAddr, ushort[] regs)
    {
        var sb = new StringBuilder(64);
        sb.Append(prefix);
        if (startAddr.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $" @0x{startAddr.Value:X4}");
        }

        sb.Append(" [");
        var preview = Math.Min(regs.Length, 6);
        for (var i = 0; i < preview; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(regs[i].ToString(CultureInfo.InvariantCulture));
        }

        if (regs.Length > preview)
        {
            sb.Append(CultureInfo.InvariantCulture, $", … ({regs.Length})");
        }

        sb.Append(']');
        return sb.ToString();
    }

    private static string FormatCoilResponseSummary(
        ModbusFunctionCode fc,
        ushort? startAddr,
        ushort? knownQty,
        byte byteCount,
        bool[] coils)
    {
        var sb = new StringBuilder(64);
        sb.Append(CultureInfo.InvariantCulture, $"FC{(byte)fc:X2}");
        if (startAddr.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $" @0x{startAddr.Value:X4}");
        }

        if (!knownQty.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({byteCount}B)");
        }

        sb.Append(" [");
        var preview = Math.Min(coils.Length, 16);
        for (var i = 0; i < preview; i++)
        {
            sb.Append(coils[i] ? '1' : '0');
        }

        if (coils.Length > preview)
        {
            sb.Append(CultureInfo.InvariantCulture, $"… ({coils.Length})");
        }

        sb.Append(']');
        return sb.ToString();
    }

    private static ModbusDecodedFrame Malformed(
        DataFrame frame,
        byte[] raw,
        byte slaveId,
        byte fcRaw,
        ushort expectedCrc,
        ushort actualCrc) =>
        new(
            frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
            ModbusFrameKind.Malformed, slaveId, fcRaw, ModbusExceptionCode.None,
            null, null, [], [], raw, IsCrcValid: true, expectedCrc, actualCrc,
            string.Create(CultureInfo.InvariantCulture, $"FC{fcRaw:X2} ! · {raw.Length}B"));
}
