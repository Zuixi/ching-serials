namespace ChingSerials.Core.Processing;

public interface IChecksumProvider
{
    string Id { get; }

    string DisplayNameKey { get; }

    ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload);
}

public interface IChecksumRegistry
{
    IReadOnlyList<IChecksumProvider> All { get; }

    IChecksumProvider? FindById(string? id);
}

public sealed class NoneChecksum : IChecksumProvider
{
    public string Id => "none";

    public string DisplayNameKey => "Checksum_None";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload) => ReadOnlyMemory<byte>.Empty;
}

public sealed class Crc16ModbusChecksum : IChecksumProvider
{
    private static readonly ushort[] _table = BuildReflectedTable16(0xA001);

    public string Id => "crc16-modbus";

    public string DisplayNameKey => "Checksum_Crc16Modbus";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        var crc = ComputeValue(payload);

        // Modbus RTU appends low byte first, then high byte.
        return new byte[] { (byte)(crc & 0xFF), (byte)(crc >> 8) };
    }

    internal static ushort ComputeValue(ReadOnlySpan<byte> payload)
    {
        ushort crc = 0xFFFF;
        var table = _table;
        for (var i = 0; i < payload.Length; i++)
        {
            crc = (ushort)((crc >> 8) ^ table[(byte)(crc ^ payload[i])]);
        }

        return crc;
    }

    internal static ushort Step(ushort crc, byte value) =>
        (ushort)((crc >> 8) ^ _table[(byte)(crc ^ value)]);

    private static ushort[] BuildReflectedTable16(ushort reflectedPoly)
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (ushort)i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ reflectedPoly) : (ushort)(crc >> 1);
            }

            table[i] = crc;
        }

        return table;
    }
}

public sealed class Crc16CcittChecksum : IChecksumProvider
{
    private static readonly ushort[] _table = BuildMsbTable16(0x1021);

    public string Id => "crc16-ccitt";

    public string DisplayNameKey => "Checksum_Crc16Ccitt";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        ushort crc = 0xFFFF;
        var table = _table;
        for (var i = 0; i < payload.Length; i++)
        {
            crc = (ushort)((crc << 8) ^ table[(byte)((crc >> 8) ^ payload[i])]);
        }

        // CCITT-FALSE appends high byte first, then low byte.
        return new byte[] { (byte)(crc >> 8), (byte)(crc & 0xFF) };
    }

    private static ushort[] BuildMsbTable16(ushort poly)
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (ushort)(i << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ poly) : (ushort)(crc << 1);
            }

            table[i] = crc;
        }

        return table;
    }
}

public sealed class Xor8Checksum : IChecksumProvider
{
    public string Id => "xor8";

    public string DisplayNameKey => "Checksum_Xor8";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        byte acc = 0;
        for (var i = 0; i < payload.Length; i++)
        {
            acc ^= payload[i];
        }

        return new byte[] { acc };
    }
}

public sealed class Sum8Checksum : IChecksumProvider
{
    public string Id => "sum8";

    public string DisplayNameKey => "Checksum_Sum8";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        var sum = 0;
        for (var i = 0; i < payload.Length; i++)
        {
            sum += payload[i];
        }

        return new byte[] { (byte)(sum & 0xFF) };
    }
}

public sealed class Crc32IsoHdlcChecksum : IChecksumProvider
{
    private static readonly uint[] _table = BuildReflectedTable32(0xEDB88320);

    public string Id => "crc32-iso-hdlc";

    public string DisplayNameKey => "Checksum_Crc32IsoHdlc";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        // CRC-32/ISO-HDLC: poly 0x04C11DB7 (reflected 0xEDB88320), init/xorout 0xFFFFFFFF, LE output.
        uint crc = 0xFFFFFFFF;
        var table = _table;
        for (var i = 0; i < payload.Length; i++)
        {
            crc = (crc >> 8) ^ table[(byte)(crc ^ payload[i])];
        }

        crc ^= 0xFFFFFFFF;
        return new byte[] { (byte)crc, (byte)(crc >> 8), (byte)(crc >> 16), (byte)(crc >> 24) };
    }

    private static uint[] BuildReflectedTable32(uint reflectedPoly)
    {
        var table = new uint[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (uint)i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ reflectedPoly : crc >> 1;
            }

            table[i] = crc;
        }

        return table;
    }
}

public sealed class Crc8SmbusChecksum : IChecksumProvider
{
    private static readonly byte[] _table = BuildMsbTable8(0x07);

    public string Id => "crc8-smbus";

    public string DisplayNameKey => "Checksum_Crc8Smbus";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        // CRC-8/SMBUS: poly 0x07, init 0x00, no reflection, no final XOR.
        byte crc = 0;
        var table = _table;
        for (var i = 0; i < payload.Length; i++)
        {
            crc = table[crc ^ payload[i]];
        }

        return new byte[] { crc };
    }

    private static byte[] BuildMsbTable8(byte poly)
    {
        var table = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (byte)i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ poly) : (byte)(crc << 1);
            }

            table[i] = crc;
        }

        return table;
    }
}

public sealed class Lrc8Checksum : IChecksumProvider
{
    public string Id => "lrc8";

    public string DisplayNameKey => "Checksum_Lrc8";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        // Longitudinal redundancy check: two's complement of the byte sum (Modbus ASCII style).
        byte sum = 0;
        for (var i = 0; i < payload.Length; i++)
        {
            sum = unchecked((byte)(sum + payload[i]));
        }

        return new byte[] { unchecked((byte)(0 - sum)) };
    }
}

public sealed class Fletcher16Checksum : IChecksumProvider
{
    private const int DeferBlockLength = 20;

    public string Id => "fletcher16";

    public string DisplayNameKey => "Checksum_Fletcher16";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        uint sum1 = 0;
        uint sum2 = 0;
        var offset = 0;

        while (offset < payload.Length)
        {
            var end = Math.Min(offset + DeferBlockLength, payload.Length);
            for (var i = offset; i < end; i++)
            {
                sum1 += payload[i];
                sum2 += sum1;
            }

            sum1 = (sum1 & 0xFF) + (sum1 >> 8);
            sum2 = (sum2 & 0xFF) + (sum2 >> 8);
            offset = end;
        }

        sum1 %= 255;
        sum2 %= 255;
        return new byte[] { (byte)sum2, (byte)sum1 };
    }
}

public sealed class Adler32Checksum : IChecksumProvider
{
    private const uint Modulus = 65521;
    private const int NMax = 5552;

    public string Id => "adler32";

    public string DisplayNameKey => "Checksum_Adler32";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        uint a = 1;
        uint b = 0;
        var offset = 0;

        while (offset < payload.Length)
        {
            var end = Math.Min(offset + NMax, payload.Length);
            for (var i = offset; i < end; i++)
            {
                a += payload[i];
                b += a;
            }

            a %= Modulus;
            b %= Modulus;
            offset = end;
        }

        var value = (b << 16) | a;
        return new byte[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    }
}

public sealed class ChecksumRegistry : IChecksumRegistry
{
    private readonly IReadOnlyList<IChecksumProvider> _all;
    private readonly Dictionary<string, IChecksumProvider> _byId;

    public ChecksumRegistry()
        : this(CreateBuiltInProviders())
    {
    }

    public ChecksumRegistry(IEnumerable<IChecksumProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var list = providers.ToArray();
        _all = list;
        _byId = new Dictionary<string, IChecksumProvider>(list.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var provider in list)
        {
            _byId[provider.Id] = provider;
        }
    }

    public IReadOnlyList<IChecksumProvider> All => _all;

    public IChecksumProvider? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return _byId.TryGetValue(id.Trim(), out var provider) ? provider : null;
    }

    public static IReadOnlyList<IChecksumProvider> CreateBuiltInProviders() =>
    [
        new NoneChecksum(),
        new Crc16ModbusChecksum(),
        new Crc16CcittChecksum(),
        new Xor8Checksum(),
        new Sum8Checksum(),
        new Crc32IsoHdlcChecksum(),
        new Crc8SmbusChecksum(),
        new Lrc8Checksum(),
        new Fletcher16Checksum(),
        new Adler32Checksum(),
    ];
}
