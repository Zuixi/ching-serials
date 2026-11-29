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
    public void ExtendedChecksums_MatchPublishedVectors()
    {
        var check = Encoding.ASCII.GetBytes("123456789");

        Assert.Equal(
            new byte[] { 0x26, 0x39, 0xF4, 0xCB },
            new Crc32IsoHdlcChecksum().Compute(check).ToArray());
        Assert.Equal(
            new byte[] { 0xF4 },
            new Crc8SmbusChecksum().Compute(check).ToArray());
        Assert.Equal(
            new byte[] { 0x11, 0xE6, 0x03, 0x98 },
            new Adler32Checksum().Compute(Encoding.ASCII.GetBytes("Wikipedia")).ToArray());
        Assert.Equal(
            new byte[] { 0xC8, 0xF0 },
            new Fletcher16Checksum().Compute(Encoding.ASCII.GetBytes("abcde")).ToArray());
        Assert.Equal(
            new byte[] { 0xFA },
            new Lrc8Checksum().Compute(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02 }).ToArray());
    }

    [Fact]
    public void EmptyPayload_MatchesStandardInitialVectors()
    {
        ReadOnlySpan<byte> empty = [];

        Assert.Empty(new NoneChecksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0xFF, 0xFF }, new Crc16ModbusChecksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0xFF, 0xFF }, new Crc16CcittChecksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0x00 }, new Xor8Checksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0x00 }, new Sum8Checksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00 }, new Crc32IsoHdlcChecksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0x00 }, new Crc8SmbusChecksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0x00 }, new Lrc8Checksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0x00, 0x00 }, new Fletcher16Checksum().Compute(empty).ToArray());
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01 }, new Adler32Checksum().Compute(empty).ToArray());
    }

    [Fact]
    public void TableDrivenAndDeferredBlockChecksums_MatchBitwiseReferenceOnLargeBuffer()
    {
        // 8192 bytes crosses Fletcher-16 block size (20) and Adler-32 NMAX (5552) multiple times.
        var payload = new byte[8192];
        var rng = new Random(42);
        rng.NextBytes(payload);

        Assert.Equal(ReferenceCrc16Modbus(payload), new Crc16ModbusChecksum().Compute(payload).ToArray());
        Assert.Equal(ReferenceCrc16Ccitt(payload), new Crc16CcittChecksum().Compute(payload).ToArray());
        Assert.Equal(ReferenceCrc32IsoHdlc(payload), new Crc32IsoHdlcChecksum().Compute(payload).ToArray());
        Assert.Equal(ReferenceCrc8Smbus(payload), new Crc8SmbusChecksum().Compute(payload).ToArray());
        Assert.Equal(ReferenceFletcher16(payload), new Fletcher16Checksum().Compute(payload).ToArray());
        Assert.Equal(ReferenceAdler32(payload), new Adler32Checksum().Compute(payload).ToArray());
    }

    [Fact]
    public void ChecksumRegistry_FindsAllBuiltInProvidersCaseInsensitively()
    {
        var registry = new ChecksumRegistry();

        Assert.Equal(10, registry.All.Count);
        Assert.IsType<NoneChecksum>(registry.FindById("none"));
        Assert.IsType<Crc16ModbusChecksum>(registry.FindById("CRC16-MODBUS"));
        Assert.IsType<Crc16CcittChecksum>(registry.FindById("crc16-ccitt"));
        Assert.IsType<Xor8Checksum>(registry.FindById("xor8"));
        Assert.IsType<Sum8Checksum>(registry.FindById("sum8"));
        Assert.IsType<Crc32IsoHdlcChecksum>(registry.FindById("crc32-iso-hdlc"));
        Assert.IsType<Crc8SmbusChecksum>(registry.FindById("crc8-smbus"));
        Assert.IsType<Lrc8Checksum>(registry.FindById("lrc8"));
        Assert.IsType<Fletcher16Checksum>(registry.FindById("fletcher16"));
        Assert.IsType<Adler32Checksum>(registry.FindById("adler32"));
        Assert.Null(registry.FindById("nonexistent"));
        Assert.Null(registry.FindById(null));
    }

    private static byte[] ReferenceCrc16Modbus(ReadOnlySpan<byte> payload)
    {
        ushort crc = 0xFFFF;
        foreach (var b in payload)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
            }
        }

        return [(byte)(crc & 0xFF), (byte)(crc >> 8)];
    }

    private static byte[] ReferenceCrc16Ccitt(ReadOnlySpan<byte> payload)
    {
        ushort crc = 0xFFFF;
        foreach (var b in payload)
        {
            crc ^= (ushort)(b << 8);
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }

        return [(byte)(crc >> 8), (byte)(crc & 0xFF)];
    }

    private static byte[] ReferenceCrc32IsoHdlc(ReadOnlySpan<byte> payload)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in payload)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        crc ^= 0xFFFF_FFFFu;
        return [(byte)crc, (byte)(crc >> 8), (byte)(crc >> 16), (byte)(crc >> 24)];
    }

    private static byte[] ReferenceCrc8Smbus(ReadOnlySpan<byte> payload)
    {
        byte crc = 0;
        foreach (var b in payload)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0x07) : (byte)(crc << 1);
            }
        }

        return [crc];
    }

    private static byte[] ReferenceFletcher16(ReadOnlySpan<byte> payload)
    {
        var s1 = 0u;
        var s2 = 0u;
        foreach (var b in payload)
        {
            s1 = (s1 + b) % 255u;
            s2 = (s2 + s1) % 255u;
        }

        return [(byte)s2, (byte)s1];
    }

    private static byte[] ReferenceAdler32(ReadOnlySpan<byte> payload)
    {
        const uint mod = 65521u;
        var a = 1u;
        var b = 0u;
        foreach (var value in payload)
        {
            a = (a + value) % mod;
            b = (b + a) % mod;
        }

        var combined = (b << 16) | a;
        return [(byte)(combined >> 24), (byte)(combined >> 16), (byte)(combined >> 8), (byte)combined];
    }
}
