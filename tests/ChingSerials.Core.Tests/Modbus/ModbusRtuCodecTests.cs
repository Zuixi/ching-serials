using ChingSerials.Core.Modbus;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Modbus;

public sealed class ModbusRtuCodecTests
{
    [Fact]
    public void BuildReadRequest_Fc03_MatchesGoldenCrc16ModbusVector()
    {
        var frame = ModbusRtuCodec.BuildReadRequest(1, ModbusFunctionCode.ReadHoldingRegisters, 0x0000, 2);

        Assert.Equal(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0xC4, 0x0B }, frame);
    }

    [Fact]
    public void BuildRequests_RejectAddressSpaceOverflowBroadcastReadAndInvalidSlaveId()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildReadRequest(0, ModbusFunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildReadRequest(248, ModbusFunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildWriteSingleRegister(248, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildWriteSingleCoil(248, 0, true));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildWriteMultipleCoils(248, 0, [true]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildWriteMultipleRegisters(248, 0, [1]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildReadRequest(1, ModbusFunctionCode.ReadHoldingRegisters, 0xFFF0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildWriteMultipleRegisters(1, 0xFFFE, [1, 2, 3]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModbusRtuCodec.BuildWriteMultipleCoils(1, 0xFFFE, [true, true, true]));

        // Boundary 0xFFFF + 1 == 0x10000 and SlaveId 247 are valid.
        var boundary = ModbusRtuCodec.BuildReadRequest(247, ModbusFunctionCode.ReadHoldingRegisters, 0xFFFF, 1);
        Assert.Equal(8, boundary.Length);
    }

    [Fact]
    public void BuildWriteFrames_ProduceValidCrcAndDecodablePayloads()
    {
        var fc05On = ModbusRtuCodec.BuildWriteSingleCoil(1, 0x00AC, true);
        var fc05Off = ModbusRtuCodec.BuildWriteSingleCoil(1, 0x00AC, false);
        var fc06 = ModbusRtuCodec.BuildWriteSingleRegister(2, 0x0001, 0x0003);
        var fc0F = ModbusRtuCodec.BuildWriteMultipleCoils(1, 0x0013, [true, false, true, true, false, false, true, true, true, false]);
        var fc10 = ModbusRtuCodec.BuildWriteMultipleRegisters(1, 0x0001, [0x000A, 0x0102]);

        var d05On = ModbusRtuCodec.TryDecode(MakeFrame(1, FrameDirection.Tx, fc05On));
        var d05Off = ModbusRtuCodec.TryDecode(MakeFrame(2, FrameDirection.Tx, fc05Off));
        var d06 = ModbusRtuCodec.TryDecode(MakeFrame(3, FrameDirection.Tx, fc06));
        var d0F = ModbusRtuCodec.TryDecode(MakeFrame(4, FrameDirection.Tx, fc0F));
        var d10 = ModbusRtuCodec.TryDecode(MakeFrame(5, FrameDirection.Tx, fc10));

        Assert.NotNull(d05On);
        Assert.True(d05On.IsCrcValid);
        Assert.Equal(ModbusFrameKind.Request, d05On.Kind);
        Assert.Equal([true], d05On.Coils);

        Assert.NotNull(d05Off);
        Assert.Equal([false], d05Off.Coils);

        Assert.NotNull(d06);
        Assert.Equal((ushort)0x0001, d06.StartAddress);
        Assert.Equal([(ushort)0x0003], d06.Registers);

        Assert.NotNull(d0F);
        Assert.Equal(ModbusFrameKind.Request, d0F.Kind);
        Assert.Equal((ushort)10, d0F.Quantity);
        Assert.Equal([true, false, true, true, false, false, true, true, true, false], d0F.Coils);

        Assert.NotNull(d10);
        Assert.Equal(ModbusFrameKind.Request, d10.Kind);
        Assert.Equal([(ushort)0x000A, (ushort)0x0102], d10.Registers);
    }

    [Fact]
    public void TryDecode_Fc05InvalidCoilConstant_IsMarkedMalformedNotOff()
    {
        var invalidCoil = new byte[] { 0x01, 0x05, 0x00, 0x01, 0x12, 0x34, 0x00, 0x00 };
        AppendCrc(invalidCoil);

        var decoded = ModbusRtuCodec.TryDecode(MakeFrame(1, FrameDirection.Tx, invalidCoil));
        Assert.NotNull(decoded);
        Assert.True(decoded.IsCrcValid);
        Assert.Equal(ModbusFrameKind.Malformed, decoded.Kind);
        Assert.Empty(decoded.Coils);
    }

    [Fact]
    public void TryDecode_WriteMultiple_RejectsMismatchedByteCount()
    {
        // FC10 claiming qty=3 registers (expects byteCount=6) but supplying byteCount=4 (2 regs).
        var badFc10 = new byte[] { 0x01, 0x10, 0x00, 0x01, 0x00, 0x03, 0x04, 0x00, 0x0A, 0x00, 0x0B, 0x00, 0x00 };
        AppendCrc(badFc10);
        var d10 = ModbusRtuCodec.TryDecode(MakeFrame(1, FrameDirection.Tx, badFc10));
        Assert.NotNull(d10);
        Assert.Equal(ModbusFrameKind.Malformed, d10.Kind);

        // FC0F claiming qty=10 coils (expects byteCount=2) but supplying byteCount=1.
        var badFc0F = new byte[] { 0x01, 0x0F, 0x00, 0x01, 0x00, 0x0A, 0x01, 0xFF, 0x00, 0x00 };
        AppendCrc(badFc0F);
        var d0F = ModbusRtuCodec.TryDecode(MakeFrame(2, FrameDirection.Tx, badFc0F));
        Assert.NotNull(d0F);
        Assert.Equal(ModbusFrameKind.Malformed, d0F.Kind);
    }

    [Fact]
    public void TryDecode_UnpairedCoilResponse_LeavesQuantityNull()
    {
        var resp = new byte[] { 0x01, 0x01, 0x02, 0x05, 0x01, 0x00, 0x00 };
        AppendCrc(resp);

        var decoded = ModbusRtuCodec.TryDecode(MakeFrame(1, FrameDirection.Rx, resp));
        Assert.NotNull(decoded);
        Assert.Equal(ModbusFrameKind.Response, decoded.Kind);
        Assert.Null(decoded.StartAddress);
        Assert.Null(decoded.Quantity);
        Assert.Same(resp, decoded.RawBytes);
    }

    [Fact]
    public void TryDecode_UnpairedEightByteFc01SerialRx_DecodesAsResponseNotRequest()
    {
        // 3 coil bytes (17-24 coils) => 8-byte ADU: [Slave][0x01][0x03][B0][B1][B2][CRCLo][CRCHi].
        var resp8 = new byte[] { 0x01, 0x01, 0x03, 0xAA, 0x55, 0x0F, 0x00, 0x00 };
        AppendCrc(resp8);

        var serialRx = ModbusRtuCodec.TryDecode(MakeFrame(1, FrameDirection.Rx, resp8, BusChannelIds.Default));
        Assert.NotNull(serialRx);
        Assert.Equal(ModbusFrameKind.Response, serialRx.Kind);
        Assert.Null(serialRx.Quantity);
        Assert.Equal(24, serialRx.Coils.Length);

        // On Bus Monitor (ChannelA/B) without pending context, an 8-byte FC01 frame is still a Request
        // unless its start+qty exceeds bounds; with a matching pending request it decodes as Response.
        var pending = new ModbusPendingRequest(1, ModbusFunctionCode.ReadCoils, 0x0000, 20, 0, BusChannelIds.ChannelA, DateTimeOffset.UtcNow);
        var busPaired = ModbusRtuCodec.TryDecode(MakeFrame(2, FrameDirection.Rx, resp8, BusChannelIds.ChannelB), pending);
        Assert.NotNull(busPaired);
        Assert.Equal(ModbusFrameKind.Response, busPaired.Kind);
        Assert.Equal((ushort)20, busPaired.Quantity);
        Assert.Equal(20, busPaired.Coils.Length);
    }

    [Fact]
    public void RtuFramer_OneByteAtATimeLongResponse_MatchesIncrementalPrefixCrc()
    {
        // 100 holding registers => 205-byte RTU response fed 1 byte at a time.
        var frame = new byte[5 + 200];
        frame[0] = 0x02;
        frame[1] = 0x03;
        frame[2] = 200;
        for (var i = 0; i < 200; i++)
        {
            frame[3 + i] = (byte)(i & 0xFF);
        }

        AppendCrc(frame);

        var emitted = new List<DataFrame>();
        using var framer = new ModbusRtuFramer(emitted.Add);
        var t0 = DateTimeOffset.UtcNow;

        for (var i = 0; i < frame.Length; i++)
        {
            framer.Feed(new RawByteChunk(t0, FrameDirection.Rx, frame.AsMemory(i, 1), 115200));
        }

        Assert.Single(emitted);
        Assert.Equal(frame, emitted[0].Payload.ToArray());
    }

    [Fact]
    public void TryDecode_KnownUnsupportedPublicFunction_IsMarkedUnsupportedNotMalformed()
    {
        // FC 0x11 (Report Server ID) with valid CRC.
        var fc11 = new byte[] { 0x01, 0x11, 0x00, 0x00 };
        AppendCrc(fc11);

        var decoded = ModbusRtuCodec.TryDecode(MakeFrame(1, FrameDirection.Tx, fc11));
        Assert.NotNull(decoded);
        Assert.True(decoded.IsCrcValid);
        Assert.Equal(ModbusFrameKind.Unsupported, decoded.Kind);
    }

    [Fact]
    public void TryDecode_BusMonitorDualChannelRxOnly_PairsRequestOnChannelAWithResponseOnChannelB()
    {
        var req = ModbusRtuCodec.BuildReadRequest(5, ModbusFunctionCode.ReadInputRegisters, 0x0010, 1);
        var resp = new byte[] { 0x05, 0x04, 0x02, 0x12, 0x34, 0x00, 0x00 };
        AppendCrc(resp);
        var fc06 = ModbusRtuCodec.BuildWriteSingleRegister(5, 0x0020, 0x007B);

        using var tap = new ModbusDecoderTap();
        using var lease = tap.AcquireConsumer();
        var now = DateTimeOffset.UtcNow;

        tap.OnBytes(new RawByteChunk(now, FrameDirection.Rx, req, 115200, BusChannelIds.ChannelA));
        tap.OnBytes(new RawByteChunk(now.AddMilliseconds(5), FrameDirection.Rx, resp, 115200, BusChannelIds.ChannelB));
        tap.OnBytes(new RawByteChunk(now.AddMilliseconds(10), FrameDirection.Rx, fc06, 115200, BusChannelIds.ChannelA));
        tap.OnBytes(new RawByteChunk(now.AddMilliseconds(15), FrameDirection.Rx, fc06, 115200, BusChannelIds.ChannelB));

        var frames = tap.GetFrames();
        Assert.Equal(4, frames.Count);
        Assert.Equal(ModbusFrameKind.Request, frames[0].Kind);
        Assert.Equal(ModbusFrameKind.Response, frames[1].Kind);
        Assert.Equal((ushort)0x0010, frames[1].StartAddress);
        Assert.Equal([(ushort)0x1234], frames[1].Registers);
        Assert.Equal(ModbusFrameKind.Request, frames[2].Kind);
        Assert.Equal(ModbusFrameKind.Response, frames[3].Kind);
        Assert.Equal(BusChannelIds.ChannelB, frames[3].ChannelId);
    }

    [Fact]
    public void RtuFramer_ReassemblesSplitChunksContainingNewlineAndSplitsGluedBackToBackFrames()
    {
        // Response containing 0x0A ('\n') in register value 0x000A!
        var respWith0A = new byte[] { 0x01, 0x03, 0x02, 0x00, 0x0A, 0x00, 0x00 };
        AppendCrc(respWith0A);
        var secondFrame = ModbusRtuCodec.BuildWriteSingleRegister(1, 0x0002, 0x00FF);

        var emitted = new List<DataFrame>();
        using var framer = new ModbusRtuFramer(emitted.Add);
        var t0 = DateTimeOffset.UtcNow;

        // Feed respWith0A split right across the 0x0A byte (as if broken into two chunks).
        framer.Feed(new RawByteChunk(t0, FrameDirection.Rx, respWith0A.AsMemory(0, 5), 9600));
        Assert.Empty(emitted);

        // Append remaining 2 bytes + glued second frame in one single chunk!
        var combined = new byte[2 + secondFrame.Length];
        Buffer.BlockCopy(respWith0A, 5, combined, 0, 2);
        Buffer.BlockCopy(secondFrame, 0, combined, 2, secondFrame.Length);
        framer.Feed(new RawByteChunk(t0.AddMilliseconds(1), FrameDirection.Rx, combined, 9600));

        Assert.Equal(2, emitted.Count);
        Assert.Equal(respWith0A, emitted[0].Payload.ToArray());
        Assert.Equal(secondFrame, emitted[1].Payload.ToArray());
    }

    [Fact]
    public void TryDecode_ExceptionAndBadCrc_ReportExactDetails()
    {
        var exFrame = new byte[] { 0x01, 0x83, 0x02, 0xC0, 0xF1 };
        var exDecoded = ModbusRtuCodec.TryDecode(MakeFrame(1, FrameDirection.Rx, exFrame));
        Assert.NotNull(exDecoded);
        Assert.True(exDecoded.IsCrcValid);
        Assert.Equal(ModbusFrameKind.Exception, exDecoded.Kind);
        Assert.Equal(ModbusExceptionCode.IllegalDataAddress, exDecoded.ExceptionCode);

        var corrupted = new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0xFF, 0xFF };
        var crcDecoded = ModbusRtuCodec.TryDecode(MakeFrame(2, FrameDirection.Rx, corrupted));
        Assert.NotNull(crcDecoded);
        Assert.False(crcDecoded.IsCrcValid);
        Assert.Equal(ModbusFrameKind.InvalidCrc, crcDecoded.Kind);
        Assert.Equal((ushort)0x0BC4, crcDecoded.ExpectedCrc);
        Assert.Equal((ushort)0xFFFF, crcDecoded.ActualCrc);
    }

    private static DataFrame MakeFrame(long seq, FrameDirection dir, byte[] payload, byte channelId = BusChannelIds.Default) =>
        new(seq, DateTimeOffset.UtcNow, dir, payload, channelId);

    private static void AppendCrc(byte[] frame)
    {
        var crc = new Crc16ModbusChecksum().Compute(frame.AsSpan(0, frame.Length - 2));
        frame[^2] = crc.Span[0];
        frame[^1] = crc.Span[1];
    }
}
