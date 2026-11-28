using System.Text;
using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class ChecksumTests
{
    [Fact]
    public void Crc16Modbus_MatchesStandardVector()
    {
        var provider = new Crc16ModbusChecksum();
        var payload = new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02 };

        var crc = provider.Compute(payload).ToArray();

        Assert.Equal(new byte[] { 0xC4, 0x0B }, crc);
    }

    [Fact]
    public void Crc16CcittFalse_MatchesStandardVector()
    {
        var provider = new Crc16CcittChecksum();
        var payload = Encoding.ASCII.GetBytes("123456789");

        var crc = provider.Compute(payload).ToArray();

        Assert.Equal(new byte[] { 0x29, 0xB1 }, crc);
    }

    [Fact]
    public void Xor8AndSum8_MatchExpectedValues()
    {
        var payload = new byte[] { 0x01, 0x03, 0xFF, 0x10 };

        var xor = new Xor8Checksum().Compute(payload).ToArray();
        var sum = new Sum8Checksum().Compute(payload).ToArray();
        var none = new NoneChecksum().Compute(payload).ToArray();

        Assert.Equal(new byte[] { 0xED }, xor);
        Assert.Equal(new byte[] { 0x13 }, sum);
        Assert.Empty(none);
    }

    [Fact]
    public void ChecksumRegistry_FindsAllBuiltInProvidersCaseInsensitively()
    {
        var registry = new ChecksumRegistry();

        Assert.Equal(5, registry.All.Count);
        Assert.IsType<NoneChecksum>(registry.FindById("none"));
        Assert.IsType<Crc16ModbusChecksum>(registry.FindById("CRC16-MODBUS"));
        Assert.IsType<Crc16CcittChecksum>(registry.FindById("crc16-ccitt"));
        Assert.IsType<Xor8Checksum>(registry.FindById("xor8"));
        Assert.IsType<Sum8Checksum>(registry.FindById("sum8"));
        Assert.Null(registry.FindById("nonexistent"));
        Assert.Null(registry.FindById(null));
    }
}
