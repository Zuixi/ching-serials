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
    public string Id => "crc16-modbus";

    public string DisplayNameKey => "Checksum_Crc16Modbus";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        ushort crc = 0xFFFF;
        for (var i = 0; i < payload.Length; i++)
        {
            crc ^= payload[i];
            for (var bit = 0; bit < 8; bit++)
            {
                if ((crc & 0x0001) != 0)
                {
                    crc = (ushort)((crc >> 1) ^ 0xA001);
                }
                else
                {
                    crc >>= 1;
                }
            }
        }

        // Modbus RTU appends low byte first, then high byte.
        return new byte[] { (byte)(crc & 0xFF), (byte)(crc >> 8) };
    }
}

public sealed class Crc16CcittChecksum : IChecksumProvider
{
    public string Id => "crc16-ccitt";

    public string DisplayNameKey => "Checksum_Crc16Ccitt";

    public ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload)
    {
        ushort crc = 0xFFFF;
        for (var i = 0; i < payload.Length; i++)
        {
            crc ^= (ushort)(payload[i] << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                if ((crc & 0x8000) != 0)
                {
                    crc = (ushort)((crc << 1) ^ 0x1021);
                }
                else
                {
                    crc <<= 1;
                }
            }
        }

        // CCITT-FALSE appends high byte first, then low byte.
        return new byte[] { (byte)(crc >> 8), (byte)(crc & 0xFF) };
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
    ];
}
