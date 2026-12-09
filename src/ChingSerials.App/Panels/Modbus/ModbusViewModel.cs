using System.Collections.ObjectModel;
using System.Globalization;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChingSerials.App.Panels.Modbus;

public sealed record ModbusOptionItem(byte Key, string Label)
{
    public override string ToString() => Label;
}

public sealed record ModbusPointRowViewModel(
    ushort Address,
    string AddressText,
    string RawText,
    string ValueText,
    bool IsCoil,
    bool CoilState,
    bool CanWrite,
    ushort RawWord0 = 0,
    ushort RawWord1 = 0,
    bool HasSecondWord = false,
    ModbusDataFormat DataFormat = ModbusDataFormat.UInt16,
    ModbusByteOrder ByteOrder = ModbusByteOrder.Abcd,
    bool HexAddress = false);

/// <summary>
/// Serial-tab Modbus RTU workbench ViewModel (core state, lifecycle, and config persistence).
/// Split across partial files (<c>.Operations.cs</c>, <c>.Table.cs</c>) to stay concise and cohesive.
/// </summary>
public sealed partial class ModbusViewModel : ObservableObject, IDisposable
{
    private const int SaveDebounceMs = 400;

    private readonly ISessionWorkspace _workspace;
    private readonly IModbusConfigStore _configStore;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;

    private CancellationTokenSource? _saveDebounceCts;
    private long _lastAppliedTransactionId;
    private bool _suppressPersistence;
    private bool _userEditedConfig;
    private bool _isViewLoaded;
    private bool _disposed;

    private ushort _lastStartAddress;
    private ModbusFunctionCode _lastReadFunction = ModbusFunctionCode.ReadHoldingRegisters;
    private ushort[] _lastRegisters = [];
    private bool[] _lastCoils = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMasterTab))]
    [NotifyPropertyChangedFor(nameof(IsDecoderTab))]
    public partial int SelectedTabIndex { get; set; }

    [ObservableProperty]
    public partial double SlaveId { get; set; } = 1;

    [ObservableProperty]
    public partial ModbusOptionItem? SelectedReadFunction { get; set; }

    [ObservableProperty]
    public partial string StartAddressText { get; set; } = "0";

    [ObservableProperty]
    public partial double Quantity { get; set; } = 10;

    [ObservableProperty]
    public partial double PollIntervalMs { get; set; } = 1000;

    [ObservableProperty]
    public partial double TimeoutMs { get; set; } = 500;

    [ObservableProperty]
    public partial bool HexAddressDisplay { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Is32BitSelected))]
    public partial ModbusOptionItem? SelectedDataFormat { get; set; }

    [ObservableProperty]
    public partial ModbusOptionItem? SelectedByteOrder { get; set; }

    [ObservableProperty]
    public partial ModbusOptionItem? SelectedWriteFunction { get; set; }

    [ObservableProperty]
    public partial string WriteAddressText { get; set; } = "0";

    [ObservableProperty]
    public partial string WriteValueText { get; set; } = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteMasterOp))]
    [NotifyPropertyChangedFor(nameof(CanEditPollOptions))]
    [NotifyPropertyChangedFor(nameof(PollButtonLabel))]
    public partial bool IsPolling { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteMasterOp))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteMasterOp))]
    [NotifyPropertyChangedFor(nameof(CanTogglePolling))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteMasterOp))]
    [NotifyPropertyChangedFor(nameof(CanTogglePolling))]
    public partial bool IsManualTxBlocked { get; set; }

    [ObservableProperty]
    public partial bool IsCoilReadMode { get; set; }

    [ObservableProperty]
    public partial bool HasPoints { get; set; }

    [ObservableProperty]
    public partial string ValidationError { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    public ModbusViewModel(
        ISessionWorkspace workspace,
        IModbusConfigStore configStore,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        ModbusDecoderViewModel decoderViewModel)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(configStore);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(decoderViewModel);

        _workspace = workspace;
        _configStore = configStore;
        _localization = localization;
        _dispatcher = dispatcher;
        Decoder = decoderViewModel;

        ReadFunctions = new ObservableCollection<ModbusOptionItem>();
        WriteFunctions = new ObservableCollection<ModbusOptionItem>();
        DataFormats = new ObservableCollection<ModbusOptionItem>();
        ByteOrders = new ObservableCollection<ModbusOptionItem>();
        Points = new ObservableCollection<ModbusPointRowViewModel>();

        RebuildLocalizedOptions();
        ApplyConfig(_configStore.Current);

        IsConnected = _workspace.Session.State == SessionState.Connected;
        IsManualTxBlocked = _workspace.IsManualTxBlocked;
        IsPolling = _workspace.Modbus.Status.IsPolling;
        IsBusy = _workspace.Modbus.Status.IsBusy;
        StatusText = _localization.GetString("Modbus_StatusIdle");

        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.ManualTxBlockedChanged += OnManualTxBlockedChanged;
        _workspace.Modbus.StatusChanged += OnModbusStatusChanged;
        _configStore.Changed += OnConfigStoreChanged;
        _localization.LanguageChanged += OnLanguageChanged;
    }

    public ModbusDecoderViewModel Decoder { get; }

    public ObservableCollection<ModbusOptionItem> ReadFunctions { get; }

    public ObservableCollection<ModbusOptionItem> WriteFunctions { get; }

    public ObservableCollection<ModbusOptionItem> DataFormats { get; }

    public ObservableCollection<ModbusOptionItem> ByteOrders { get; }

    public ObservableCollection<ModbusPointRowViewModel> Points { get; }

    public bool IsMasterTab => SelectedTabIndex == 0;

    public bool IsDecoderTab => SelectedTabIndex == 1;

    public bool Is32BitSelected =>
        SelectedDataFormat is { } fmt && ModbusRegisterCodec.Is32BitFormat((ModbusDataFormat)fmt.Key);

    public bool CanExecuteMasterOp => IsConnected && !IsManualTxBlocked && !IsBusy;

    public bool CanTogglePolling => IsPolling || (IsConnected && !IsManualTxBlocked);

    public bool CanEditPollOptions => !IsPolling;

    public string PollButtonLabel => IsPolling
        ? _localization.GetString("Modbus_StopPollButton")
        : _localization.GetString("Modbus_StartPollButton");

    public void OnViewLoaded()
    {
        _isViewLoaded = true;
        SyncDecoderActivation();
    }

    public void OnViewUnloaded()
    {
        _isViewLoaded = false;
        Decoder.Deactivate();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Decoder.Deactivate();
        var cts = Interlocked.Exchange(ref _saveDebounceCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.ManualTxBlockedChanged -= OnManualTxBlockedChanged;
        _workspace.Modbus.StatusChanged -= OnModbusStatusChanged;
        _configStore.Changed -= OnConfigStoreChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }

    partial void OnSelectedTabIndexChanged(int value) => SyncDecoderActivation();

    partial void OnSlaveIdChanged(double value) => SchedulePersistConfig();

    partial void OnSelectedReadFunctionChanged(ModbusOptionItem? value)
    {
        IsCoilReadMode = value is not null && ModbusRtuCodec.IsCoilFunction((ModbusFunctionCode)value.Key);
        SchedulePersistConfig();
    }

    partial void OnStartAddressTextChanged(string value) => SchedulePersistConfig();

    partial void OnQuantityChanged(double value) => SchedulePersistConfig();

    partial void OnPollIntervalMsChanged(double value) => SchedulePersistConfig();

    partial void OnTimeoutMsChanged(double value) => SchedulePersistConfig();

    partial void OnHexAddressDisplayChanged(bool value)
    {
        UpdatePointRows();
        SchedulePersistConfig();
    }

    partial void OnSelectedDataFormatChanged(ModbusOptionItem? value)
    {
        UpdatePointRows();
        SchedulePersistConfig();
    }

    partial void OnSelectedByteOrderChanged(ModbusOptionItem? value)
    {
        UpdatePointRows();
        SchedulePersistConfig();
    }

    partial void OnSelectedWriteFunctionChanged(ModbusOptionItem? value) => SchedulePersistConfig();

    partial void OnWriteAddressTextChanged(string value) => SchedulePersistConfig();

    partial void OnWriteValueTextChanged(string value) => SchedulePersistConfig();

    private void SyncDecoderActivation()
    {
        if (_isViewLoaded && IsDecoderTab)
        {
            Decoder.Activate();
        }
        else
        {
            Decoder.Deactivate();
        }
    }

    private void ApplyConfig(ModbusMasterConfig config)
    {
        _suppressPersistence = true;
        try
        {
            SlaveId = config.SlaveId;
            SelectedReadFunction = ReadFunctions.FirstOrDefault(x => x.Key == (byte)config.ReadFunctionCode) ?? ReadFunctions[2];
            HexAddressDisplay = config.HexAddressDisplay;
            StartAddressText = config.HexAddressDisplay
                ? string.Create(CultureInfo.InvariantCulture, $"0x{config.StartAddress:X4}")
                : config.StartAddress.ToString(CultureInfo.InvariantCulture);
            Quantity = config.Quantity;
            PollIntervalMs = config.PollIntervalMs;
            TimeoutMs = config.TimeoutMs;
            SelectedDataFormat = DataFormats.FirstOrDefault(x => x.Key == (byte)config.DataFormat) ?? DataFormats[0];
            SelectedByteOrder = ByteOrders.FirstOrDefault(x => x.Key == (byte)config.ByteOrder) ?? ByteOrders[0];
            SelectedWriteFunction = WriteFunctions.FirstOrDefault(x => x.Key == (byte)config.WriteFunctionCode) ?? WriteFunctions[1];
            WriteAddressText = config.HexAddressDisplay
                ? string.Create(CultureInfo.InvariantCulture, $"0x{config.WriteAddress:X4}")
                : config.WriteAddress.ToString(CultureInfo.InvariantCulture);
            WriteValueText = config.WriteValueText;
            IsCoilReadMode = ModbusRtuCodec.IsCoilFunction(config.ReadFunctionCode);
        }
        finally
        {
            _suppressPersistence = false;
        }
    }

    private ModbusMasterConfig CaptureConfig()
    {
        var readFc = SelectedReadFunction is { } rf ? (ModbusFunctionCode)rf.Key : ModbusFunctionCode.ReadHoldingRegisters;
        var writeFc = SelectedWriteFunction is { } wf ? (ModbusFunctionCode)wf.Key : ModbusFunctionCode.WriteSingleRegister;
        var startAddr = ModbusRegisterCodec.TryParseAddress(StartAddressText, out var parsedStart) ? parsedStart : (ushort)0;
        var writeAddr = ModbusRegisterCodec.TryParseAddress(WriteAddressText, out var parsedWrite) ? parsedWrite : (ushort)0;

        // Share exact per-FC and address-space clamping rules with ModbusConfigStore.Sanitize.
        var maxQty = ModbusRtuCodec.MaxQuantityFor(readFc);
        var effectiveMaxQty = Math.Max(1, (int)Math.Min((uint)maxQty, ModbusRtuCodec.AddressSpaceLimit - startAddr));

        return new ModbusMasterConfig(
            SlaveId: (byte)Math.Clamp(ToInt(SlaveId, 1), 0, 247),
            ReadFunctionCode: readFc,
            StartAddress: startAddr,
            Quantity: (ushort)Math.Clamp(ToInt(Quantity, 10), 1, effectiveMaxQty),
            PollIntervalMs: Math.Clamp(ToInt(PollIntervalMs, 1000), ModbusMasterEngine.MinPollIntervalMs, ModbusMasterEngine.MaxPollIntervalMs),
            TimeoutMs: Math.Clamp(ToInt(TimeoutMs, 500), ModbusMasterEngine.MinTimeoutMs, ModbusMasterEngine.MaxTimeoutMs),
            DataFormat: SelectedDataFormat is { } df ? (ModbusDataFormat)df.Key : ModbusDataFormat.UInt16,
            ByteOrder: SelectedByteOrder is { } bo ? (ModbusByteOrder)bo.Key : ModbusByteOrder.Abcd,
            HexAddressDisplay: HexAddressDisplay,
            WriteFunctionCode: writeFc,
            WriteAddress: writeAddr,
            WriteValueText: WriteValueText ?? "0");
    }

    private void SchedulePersistConfig()
    {
        if (_suppressPersistence || _disposed)
        {
            return;
        }

        _userEditedConfig = true;
        var snapshot = CaptureConfig();

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _saveDebounceCts, cts);
        if (prev is not null)
        {
            prev.Cancel();
            prev.Dispose();
        }

        PersistDebouncedAsync(snapshot, cts.Token).Forget();
    }

    private async Task PersistDebouncedAsync(ModbusMasterConfig snapshot, CancellationToken ct)
    {
        try
        {
            await Task.Delay(SaveDebounceMs, ct);
            ct.ThrowIfCancellationRequested();
            await _configStore.SaveAsync(snapshot, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or StorageException or ObjectDisposedException)
        {
            // Superseded by newer edit or shutting down.
        }
    }

    private void OnConfigStoreChanged(object? sender, ModbusMasterConfig config)
    {
        if (_userEditedConfig || _disposed)
        {
            return;
        }

        _dispatcher.Enqueue(() =>
        {
            if (!_userEditedConfig && !_disposed)
            {
                ApplyConfig(config);
            }
        });
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                IsConnected = e.NewState == SessionState.Connected;
            }
        });

    private void OnManualTxBlockedChanged(object? sender, bool blocked) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                IsManualTxBlocked = blocked;
            }
        });

    private void OnModbusStatusChanged(object? sender, ModbusMasterStatus status) =>
        _dispatcher.Enqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsPolling = status.IsPolling;
            IsBusy = status.IsBusy;

            // Single result channel with TransactionId deduplication: SetBusy(true/false) never
            // replays a stale LastResult and manual Read/Write never applies a result twice.
            if (status.LastResult is { } last && last.TransactionId != _lastAppliedTransactionId)
            {
                _lastAppliedTransactionId = last.TransactionId;
                ApplyTransactionResult(last, status);
            }
        });

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            RebuildLocalizedOptions();
            UpdatePointRows(forceRefreshLabels: true);
            OnPropertyChanged(nameof(PollButtonLabel));
        });

    private static int ToInt(double value, int fallback) =>
        double.IsFinite(value) ? (int)Math.Round(value) : fallback;
}
