using ChingSerials.Core.Modbus;
using Xunit;

namespace ChingSerials.Core.Tests.Modbus;

public sealed class ModbusRegisterCodecTests
{
    [Theory]
    [InlineData(ModbusByteOrder.Abcd)]
    [InlineData(ModbusByteOrder.Cdab)]
    [InlineData(ModbusByteOrder.Badc)]
    [InlineData(ModbusByteOrder.Dcba)]
    public void Float32_BitExactRoundTripAcrossAllFourByteOrders(ModbusByteOrder order)
    {
        // IEEE-754 value whose 7-digit G7 form loses precision (0x3F9E0652 = 1.23456788f).
        const uint exactBits = 0x3F9E0652;
        var (r0, r1) = ModbusRegisterCodec.Split32(exactBits, order);

        var formatted = ModbusRegisterCodec.FormatValue([r0, r1], 0, ModbusDataFormat.Float32, order);
        Assert.True(ModbusRegisterCodec.TryParseRegisters(formatted, ModbusDataFormat.Float32, order, out var parsed));
        Assert.Equal([r0, r1], parsed);
    }

    [Fact]
    public void FormatValue_16BitFormats_RenderExpectedStrings()
    {
        ushort[] regs = [0xFFFF, 0x000A];

        Assert.Equal("65535", ModbusRegisterCodec.FormatValue(regs, 0, ModbusDataFormat.UInt16, ModbusByteOrder.Abcd));
        Assert.Equal("-1", ModbusRegisterCodec.FormatValue(regs, 0, ModbusDataFormat.Int16, ModbusByteOrder.Abcd));
        Assert.Equal("0x000A", ModbusRegisterCodec.FormatValue(regs, 1, ModbusDataFormat.Hex16, ModbusByteOrder.Abcd));
        Assert.Equal("0000000000001010", ModbusRegisterCodec.FormatValue(regs, 1, ModbusDataFormat.Binary16, ModbusByteOrder.Abcd));
    }

    [Fact]
    public void TryParseAddress_SupportsDecimalAndHex()
    {
        Assert.True(ModbusRegisterCodec.TryParseAddress("100", out var dec));
        Assert.Equal((ushort)100, dec);

        Assert.True(ModbusRegisterCodec.TryParseAddress("0x0064", out var hex));
        Assert.Equal((ushort)100, hex);

        Assert.False(ModbusRegisterCodec.TryParseAddress("70000", out _));
        Assert.False(ModbusRegisterCodec.TryParseAddress("not-an-addr", out _));
    }

    [Fact]
    public void TryParseRegistersAndCoils_ParseDelimitedValues()
    {
        Assert.True(ModbusRegisterCodec.TryParseRegisters("10, 0x0014 -1", ModbusDataFormat.Int16, ModbusByteOrder.Abcd, out var regs));
        Assert.Equal([(ushort)10, (ushort)20, (ushort)0xFFFF], regs);

        Assert.True(ModbusRegisterCodec.TryParseCoils("1, 0, ON, OFF, true, false", out var coils));
        Assert.Equal([true, false, true, false, true, false], coils);
    }
}
