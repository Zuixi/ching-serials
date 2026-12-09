using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Modbus;

public static partial class ModbusRtuCodec
{
    public static ModbusDecodedFrame? TryDecode(DataFrame frame, ModbusPendingRequest? pending = null) =>
        TryDecode(frame, pending, crcVerified: false);

    internal static ModbusDecodedFrame? TryDecode(DataFrame frame, ModbusPendingRequest? pending, bool crcVerified)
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

        // Reuse the framer's exact-sized backing array when available to avoid a redundant copy per frame.
        byte[] raw;
        if (MemoryMarshal.TryGetArray(frame.Payload, out var seg)
            && seg.Array is not null
            && seg.Offset == 0
            && seg.Count == seg.Array.Length)
        {
            raw = seg.Array;
        }
        else
        {
            raw = span.ToArray();
        }

        var slaveId = span[0];
        var fcRaw = span[1];
        var actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(span[^2..]);
        ushort expectedCrc;
        bool crcValid;
        if (crcVerified)
        {
            expectedCrc = actualCrc;
            crcValid = true;
        }
        else
        {
            expectedCrc = Crc16ModbusChecksum.ComputeValue(span[..^2]);
            crcValid = expectedCrc == actualCrc;
        }

        if (!crcValid)
        {
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.InvalidCrc, slaveId, fcRaw, ModbusExceptionCode.None,
                null, null, [], [], raw, IsCrcValid: false, expectedCrc, actualCrc);
        }

        // Standard Modbus RTU exception response: [Slave][FC|0x80][ExceptionCode][CRCLo][CRCHi]
        if ((fcRaw & 0x80) != 0 && span.Length == 5)
        {
            var exCode = (ModbusExceptionCode)span[2];
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Exception, slaveId, fcRaw, exCode,
                pending?.StartAddress, pending?.Quantity, [], [], raw,
                IsCrcValid: true, expectedCrc, actualCrc);
        }

        if (!Enum.IsDefined((ModbusFunctionCode)fcRaw))
        {
            var kind = IsKnownUnsupportedPublicFunction(fcRaw)
                ? ModbusFrameKind.Unsupported
                : ModbusFrameKind.Malformed;
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                kind, slaveId, fcRaw, ModbusExceptionCode.None,
                null, null, [], [], raw, IsCrcValid: true, expectedCrc, actualCrc);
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
        var hasValidRespShape = span.Length >= 5 && span[2] == span.Length - 5 && span[2] >= 1;
        var matchesPendingResponse = pending is { } p
            && p.SlaveId == slaveId
            && p.FunctionCode == fc
            && hasValidRespShape
            && span[2] == (p.Quantity + 7) / 8
            && IsOppositeDirectionOrChannel(frame, p);

        // On Serial tabs (ChannelId == Default), RX frames are always slave responses — including
        // 8-byte (3-byte payload = 17-24 coils) responses without a paired pending request.
        // Bus Monitor (ChannelA/B) relies on pending-request disambiguation for 8-byte FC01/02 frames.
        var isSerialRx = frame.ChannelId == BusChannelIds.Default && frame.Direction == FrameDirection.Rx;
        var isResponse = hasValidRespShape && (matchesPendingResponse || isSerialRx || span.Length != 8);

        if (isResponse)
        {
            var byteCount = span[2];
            var totalBits = matchesPendingResponse ? pending!.Value.Quantity : byteCount * 8;
            var coils = UnpackCoils(span.Slice(3, byteCount), totalBits);
            ushort? startAddr = matchesPendingResponse ? pending!.Value.StartAddress : null;
            ushort? knownQty = matchesPendingResponse ? pending!.Value.Quantity : null;
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)fc, ModbusExceptionCode.None,
                startAddr, knownQty, [], coils, raw, true, expectedCrc, actualCrc);
        }

        if (span.Length == 8)
        {
            var addr = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var qty = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
            if (!IsValidAddressRange(addr, qty, MaxReadCoils))
            {
                return Malformed(frame, raw, slaveId, (byte)fc, expectedCrc, actualCrc);
            }

            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)fc, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc);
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

            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)fc, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc);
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
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)fc, ModbusExceptionCode.None,
                startAddr, (ushort)regCount, regs, [], raw, true, expectedCrc, actualCrc);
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
                addr, 1, [], [], raw, true, expectedCrc, actualCrc);
        }

        var isOn = rawVal == 0xFF00;
        var isResponse = IsEchoResponse(frame, slaveId, ModbusFunctionCode.WriteSingleCoil, addr, rawVal, pending);
        var kind = isResponse ? ModbusFrameKind.Response : ModbusFrameKind.Request;

        return new ModbusDecodedFrame(
            frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
            kind, slaveId, (byte)ModbusFunctionCode.WriteSingleCoil, ModbusExceptionCode.None,
            addr, 1, [], [isOn], raw, true, expectedCrc, actualCrc);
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

        return new ModbusDecodedFrame(
            frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
            kind, slaveId, (byte)ModbusFunctionCode.WriteSingleRegister, ModbusExceptionCode.None,
            addr, 1, [val], [], raw, true, expectedCrc, actualCrc);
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

            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)ModbusFunctionCode.WriteMultipleCoils, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc);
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
            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)ModbusFunctionCode.WriteMultipleCoils, ModbusExceptionCode.None,
                addr, qty, [], coils, raw, true, expectedCrc, actualCrc);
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

            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Response, slaveId, (byte)ModbusFunctionCode.WriteMultipleRegisters, ModbusExceptionCode.None,
                addr, qty, [], [], raw, true, expectedCrc, actualCrc);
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

            return new ModbusDecodedFrame(
                frame.SequenceId, frame.Timestamp, frame.Direction, frame.ChannelId,
                ModbusFrameKind.Request, slaveId, (byte)ModbusFunctionCode.WriteMultipleRegisters, ModbusExceptionCode.None,
                addr, qty, regs, [], raw, true, expectedCrc, actualCrc);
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
            null, null, [], [], raw, IsCrcValid: true, expectedCrc, actualCrc);
}
