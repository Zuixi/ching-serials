using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Multi-instance safe atomic JSON persistence for the last-used Modbus RTU master configuration.
/// </summary>
public sealed class ModbusConfigStore : IModbusConfigStore, IDisposable
{
    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private ModbusMasterConfig _current = new();

    public ModbusConfigStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public ModbusMasterConfig Current
    {
        get
        {
            lock (_stateLock)
            {
                return _current;
            }
        }
    }

    public event EventHandler<ModbusMasterConfig>? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        ModbusMasterConfig sanitized;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.ModbusConfigFilePath,
                static () => new ModbusMasterConfig(),
                ct).ConfigureAwait(false);
            sanitized = Sanitize(loaded);
            lock (_stateLock)
            {
                _current = sanitized;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, sanitized);
    }

    public async Task SaveAsync(ModbusMasterConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        var sanitized = Sanitize(config);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _jsonStore.WriteAsync(_paths.ModbusConfigFilePath, sanitized, ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                _current = sanitized;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, sanitized);
    }

    public void Dispose() => _ioLock.Dispose();

    internal static ModbusMasterConfig Sanitize(ModbusMasterConfig? raw)
    {
        var cfg = raw ?? new ModbusMasterConfig();
        var readFc = ModbusRtuCodec.IsReadFunction(cfg.ReadFunctionCode)
            ? cfg.ReadFunctionCode
            : ModbusFunctionCode.ReadHoldingRegisters;
        var writeFc = cfg.WriteFunctionCode is ModbusFunctionCode.WriteSingleCoil
            or ModbusFunctionCode.WriteSingleRegister
            or ModbusFunctionCode.WriteMultipleCoils
            or ModbusFunctionCode.WriteMultipleRegisters
            ? cfg.WriteFunctionCode
            : ModbusFunctionCode.WriteSingleRegister;
        var maxQty = ModbusRtuCodec.MaxQuantityFor(readFc);
        var maxByAddress = (int)Math.Min((uint)maxQty, ModbusRtuCodec.AddressSpaceLimit - cfg.StartAddress);
        var effectiveMaxQty = Math.Max(1, maxByAddress);

        return new ModbusMasterConfig(
            SlaveId: (byte)Math.Clamp(cfg.SlaveId, (byte)0, (byte)247),
            ReadFunctionCode: readFc,
            StartAddress: cfg.StartAddress,
            Quantity: (ushort)Math.Clamp(cfg.Quantity, (ushort)1, (ushort)effectiveMaxQty),
            PollIntervalMs: Math.Clamp(cfg.PollIntervalMs, ModbusMasterEngine.MinPollIntervalMs, ModbusMasterEngine.MaxPollIntervalMs),
            TimeoutMs: Math.Clamp(cfg.TimeoutMs, ModbusMasterEngine.MinTimeoutMs, ModbusMasterEngine.MaxTimeoutMs),
            DataFormat: Enum.IsDefined(cfg.DataFormat) ? cfg.DataFormat : ModbusDataFormat.UInt16,
            ByteOrder: Enum.IsDefined(cfg.ByteOrder) ? cfg.ByteOrder : ModbusByteOrder.Abcd,
            HexAddressDisplay: cfg.HexAddressDisplay,
            WriteFunctionCode: writeFc,
            WriteAddress: cfg.WriteAddress,
            WriteValueText: cfg.WriteValueText ?? "0");
    }
}
