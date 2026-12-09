using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Waveform;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Shell;

/// <summary>
/// Tab-scoped, strictly passive dual-port Bus Monitor workspace. Owns the shared
/// <see cref="IBusMonitorSession"/>, the tab's recorder/waveform taps, and the per-slot lease
/// lifecycle. It never writes to either serial transport.
/// </summary>
public sealed partial class BusMonitorWorkspace : IBusMonitorWorkspace
{
    private const string DefaultAliasA = "CH-A";
    private const string DefaultAliasB = "CH-B";

    private readonly SwitchableSerialTransportFactory _transportFactory;
    private readonly IPortLeaseRegistry _leaseRegistry;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ILocalizationService _localization;
    private readonly IMessenger _messenger;
    private readonly McpOperationCoordinator? _mcpOperationCoordinator;
    private readonly Lock _stateLock = new();

    private AppSettings _lastAppliedSettings;
    private DisplayOptions _displayOptions;
    private PortDescriptor? _selectedPortA;
    private PortDescriptor? _selectedPortB;
    private SerialConfig _sharedOrChannelAConfig = new();
    private SerialConfig? _independentChannelBConfig;
    private bool _useIndependentChannelBConfig;
    private string _aliasA = DefaultAliasA;
    private string _aliasB = DefaultAliasB;
    private bool _disposed;

    public BusMonitorWorkspace(
        IBusMonitorSession monitorSession,
        IFileRecorder recorder,
        IWaveformEngine waveform,
        SwitchableSerialTransportFactory transportFactory,
        IPortLeaseRegistry leaseRegistry,
        IAppSettingsStore settingsStore,
        ILocalizationService localization,
        IMessenger messenger,
        McpOperationCoordinator? mcpOperationCoordinator = null,
        IModbusDecoderTap? modbusDecoder = null)
    {
        ArgumentNullException.ThrowIfNull(monitorSession);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(waveform);
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(leaseRegistry);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(messenger);

        MonitorSession = monitorSession;
        Recorder = recorder;
        Waveform = waveform;
        ModbusDecoder = modbusDecoder ?? new ModbusDecoderTap();
        _transportFactory = transportFactory;
        _leaseRegistry = leaseRegistry;
        _settingsStore = settingsStore;
        _localization = localization;
        _messenger = messenger;
        _mcpOperationCoordinator = mcpOperationCoordinator;

        var initialSettings = _settingsStore.Current;
        _lastAppliedSettings = initialSettings;
        _displayOptions = new DisplayOptions(
            ShowTimestamps: initialSettings.ShowTimestamps,
            ParseAnsiColors: initialSettings.ParseAnsiColors,
            ShowTxFrames: initialSettings.ShowTxFrames,
            FontSize: Math.Clamp(initialSettings.ViewportFontSize, 10.0, 24.0),
            FontFamily: initialSettings.ViewportFontFamily);
        SeedWaveformLayout(initialSettings);

        MonitorSession.Frames.SetCapacity(Math.Max(500, initialSettings.MaxBufferedFrames));
        MonitorSession.AutoReconnectEnabled = initialSettings.AutoReconnect;
        MonitorSession.ReconnectPortClaimer = TryClaimReconnectPort;
        MonitorSession.ReconnectPortReleaser = ReleaseReconnectPort;

        MonitorSession.AttachTap(Recorder);
        MonitorSession.AttachTap(Waveform);
        MonitorSession.AttachByteTap(ModbusDecoder);

        MonitorSession.StateChanged += OnMonitorStateChanged;
        MonitorSession.ErrorOccurred += OnMonitorErrorOccurred;
        Recorder.StateChanged += OnRecorderStateChanged;
        _settingsStore.Changed += OnAppSettingsChanged;
        _localization.LanguageChanged += OnLanguageChanged;
    }

    public Guid TabId { get; } = Guid.NewGuid();

    public TabKind Kind => TabKind.BusMonitor;

    public IBusMonitorSession MonitorSession { get; }

    public IFileRecorder Recorder { get; }

    public IWaveformEngine Waveform { get; }

    public IModbusDecoderTap ModbusDecoder { get; }

    public IRawFrameStore Frames => MonitorSession.Frames;

    public string TabTitle
    {
        get
        {
            if (MonitorSession.State != BusMonitorState.Disconnected)
            {
                return FormatBusTitle(
                    AliasA,
                    MonitorSession.CurrentPortA?.PortName ?? SelectedPortA?.PortName,
                    AliasB,
                    MonitorSession.CurrentPortB?.PortName ?? SelectedPortB?.PortName);
            }

            var selectedA = SelectedPortA?.PortName;
            var selectedB = SelectedPortB?.PortName;
            if (string.IsNullOrWhiteSpace(selectedA) && string.IsNullOrWhiteSpace(selectedB))
            {
                return _localization.GetString("Tab_NewBusMonitorTitle");
            }

            return FormatBusTitle(AliasA, selectedA, AliasB, selectedB);
        }
    }

    public DisplayOptions DisplayOptions
    {
        get
        {
            lock (_stateLock)
            {
                return _displayOptions;
            }
        }
    }

    // ADR-0008 / Spec 07 §2.2: passive monitoring alone is not active work; only recording is.
    public bool HasActiveWorkForCloseConfirmation => Recorder.IsRecording;

    public bool IsDemoBusRunning => _demoSimulator is { IsRunning: true };

    public PortDescriptor? SelectedPortA
    {
        get
        {
            lock (_stateLock)
            {
                return _selectedPortA;
            }
        }

        set
        {
            var changed = false;
            lock (_stateLock)
            {
                if (!Equals(_selectedPortA, value))
                {
                    _selectedPortA = value;
                    changed = true;
                }
            }

            if (changed)
            {
                TabMetadataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public PortDescriptor? SelectedPortB
    {
        get
        {
            lock (_stateLock)
            {
                return _selectedPortB;
            }
        }

        set
        {
            var changed = false;
            lock (_stateLock)
            {
                if (!Equals(_selectedPortB, value))
                {
                    _selectedPortB = value;
                    changed = true;
                }
            }

            if (changed)
            {
                TabMetadataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public SerialConfig SharedOrChannelAConfig
    {
        get
        {
            lock (_stateLock)
            {
                return _sharedOrChannelAConfig;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_stateLock)
            {
                _sharedOrChannelAConfig = value;
            }
        }
    }

    public SerialConfig? IndependentChannelBConfig
    {
        get
        {
            lock (_stateLock)
            {
                return _independentChannelBConfig;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _independentChannelBConfig = value;
            }
        }
    }

    public bool UseIndependentChannelBConfig
    {
        get
        {
            lock (_stateLock)
            {
                return _useIndependentChannelBConfig;
            }
        }

        set
        {
            var changed = false;
            lock (_stateLock)
            {
                if (_useIndependentChannelBConfig != value)
                {
                    _useIndependentChannelBConfig = value;
                    changed = true;
                }
            }

            if (changed)
            {
                TabMetadataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string AliasA
    {
        get
        {
            lock (_stateLock)
            {
                return _aliasA;
            }
        }

        set => SetAlias(BusChannelIds.ChannelA, value);
    }

    public string AliasB
    {
        get
        {
            lock (_stateLock)
            {
                return _aliasB;
            }
        }

        set => SetAlias(BusChannelIds.ChannelB, value);
    }

    public event EventHandler? TabMetadataChanged;

    public event EventHandler<DisplayOptions>? DisplayOptionsChanged;

    public void UpdateDisplayOptions(Func<DisplayOptions, DisplayOptions> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);

        DisplayOptions previous;
        DisplayOptions updated;
        lock (_stateLock)
        {
            previous = _displayOptions;
            updated = updater(previous);
            updated = updated with
            {
                FontSize = Math.Clamp(updated.FontSize, 10.0, 24.0),
                FontFamily = updated.FontFamily?.Trim() ?? string.Empty,
            };
            if (updated == previous)
            {
                return;
            }

            _displayOptions = updated;
        }

        if (updated.ViewMode != previous.ViewMode)
        {
            MonitorSession.UpdateFraming(MonitorSession.FramingOptions, updated.ViewMode);
        }

        DisplayOptionsChanged?.Invoke(this, updated);
    }

    public async Task StartMonitoringAsync(CancellationToken ct = default)
    {
        var portA = SelectedPortA;
        var portB = SelectedPortB;
        if (portA is null || portB is null)
        {
            return;
        }

        if (string.Equals(
            DeviceIdentityParser.NormalizePortName(portA.PortName),
            DeviceIdentityParser.NormalizePortName(portB.PortName),
            StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!TryAcquireSlot(BusChannelIds.ChannelA, portA, ref _leasedPortA))
        {
            return;
        }

        if (!TryAcquireSlot(BusChannelIds.ChannelB, portB, ref _leasedPortB))
        {
            ReleaseSlot(BusChannelIds.ChannelA, portA.PortName, ref _leasedPortA);
            return;
        }

        var configA = SharedOrChannelAConfig;
        var configB = UseIndependentChannelBConfig ? IndependentChannelBConfig ?? configA : configA;
        var options = new BusMonitorConnectOptions(
            portA,
            portB,
            configA,
            configB,
            AliasA,
            AliasB,
            MonitorSession.FramingOptions);

        try
        {
            MonitorSession.UpdateFraming(MonitorSession.FramingOptions, DisplayOptions.ViewMode);
            await MonitorSession.StartAsync(options, ct);
            OnMonitoringStartedForMcp(portA, portB);
        }
        catch
        {
            // A failed initial dual-open must never leak either slot's lease.
            ReleaseSlot(BusChannelIds.ChannelB, portB.PortName, ref _leasedPortB);
            ReleaseSlot(BusChannelIds.ChannelA, portA.PortName, ref _leasedPortA);
            throw;
        }
    }

    public async Task StopMonitoringAsync(CancellationToken ct = default)
    {
        await StopDemoSimulatorAsync();
        await MonitorSession.StopAsync(ct);
        ReleaseAllSlots();
    }

    public void SwapChannels()
    {
        if (MonitorSession.State != BusMonitorState.Disconnected)
        {
            return;
        }

        lock (_stateLock)
        {
            (_selectedPortA, _selectedPortB) = (_selectedPortB, _selectedPortA);
            (_aliasA, _aliasB) = (_aliasB, _aliasA);
        }

        MonitorSession.AliasA = AliasA;
        MonitorSession.AliasB = AliasB;
        _messenger.Send(new BusChannelAliasesChangedMessage());
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _mcpOperationCoordinator?.RemoveTab(TabId);

        _settingsStore.Changed -= OnAppSettingsChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        MonitorSession.StateChanged -= OnMonitorStateChanged;
        MonitorSession.ErrorOccurred -= OnMonitorErrorOccurred;
        Recorder.StateChanged -= OnRecorderStateChanged;

        MonitorSession.ReconnectPortClaimer = null;
        MonitorSession.ReconnectPortReleaser = null;

        try
        {
            await StopDemoSimulatorAsync();
            MonitorSession.DetachTap(Recorder.Id);
            MonitorSession.DetachTap(Waveform.Id);
            MonitorSession.DetachByteTap(ModbusDecoder.Id);
            ModbusDecoder.Dispose();
            await Recorder.DisposeAsync();
            await Waveform.DisposeAsync();
            await MonitorSession.DisposeAsync();
        }
        finally
        {
            ReleaseAllSlots();
            _leaseRegistry.ReleaseAllForTab(TabId);
        }
    }

    private void SetAlias(byte channelId, string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value)
            ? (channelId == BusChannelIds.ChannelA ? DefaultAliasA : DefaultAliasB)
            : value.Trim();

        var changed = false;
        lock (_stateLock)
        {
            if (channelId == BusChannelIds.ChannelA && _aliasA != normalized)
            {
                _aliasA = normalized;
                changed = true;
            }
            else if (channelId == BusChannelIds.ChannelB && _aliasB != normalized)
            {
                _aliasB = normalized;
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        if (channelId == BusChannelIds.ChannelA)
        {
            MonitorSession.AliasA = normalized;
        }
        else
        {
            MonitorSession.AliasB = normalized;
        }

        _messenger.Send(new BusChannelAliasesChangedMessage());
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnAppSettingsChanged(object? sender, AppSettings settings)
    {
        var applyAutoReconnect = false;
        var applyFontSize = false;
        var applyFontFamily = false;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            var previous = _lastAppliedSettings;
            _lastAppliedSettings = settings;

            if (settings.AutoReconnect != previous.AutoReconnect)
            {
                applyAutoReconnect = true;
            }

            if (Math.Abs(settings.ViewportFontSize - previous.ViewportFontSize) >= 0.05)
            {
                applyFontSize = true;
            }

            if (!string.Equals(settings.ViewportFontFamily, previous.ViewportFontFamily, StringComparison.Ordinal))
            {
                applyFontFamily = true;
            }
        }

        MonitorSession.Frames.SetCapacity(Math.Max(500, settings.MaxBufferedFrames));

        if (applyAutoReconnect)
        {
            MonitorSession.AutoReconnectEnabled = settings.AutoReconnect;
        }

        if (applyFontSize || applyFontFamily)
        {
            UpdateDisplayOptions(d => d with
            {
                FontSize = applyFontSize ? settings.ViewportFontSize : d.FontSize,
                FontFamily = applyFontFamily ? settings.ViewportFontFamily : d.FontFamily,
            });
        }
    }

    private void OnRecorderStateChanged(object? sender, EventArgs e) =>
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);

    private void OnLanguageChanged(object? sender, string language) =>
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);

    private void OnMonitorErrorOccurred(object? sender, SessionErrorEventArgs e)
    {
        var detail = e.Detail;
        var text = detail is not null && detail.StartsWith("Error_", StringComparison.Ordinal)
            ? _localization.GetString(detail)
            : ErrorMessageMapper.FormatSerialError(_localization, e.Kind, detail: detail);

        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            text,
            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error));
    }

    private string FormatBusTitle(string aliasA, string? portA, string aliasB, string? portB) =>
        _localization.Format(
            "Tab_BusMonitorTitleFormat",
            aliasA,
            string.IsNullOrWhiteSpace(portA) ? _localization.GetString("Tab_NoPortSelected") : portA,
            aliasB,
            string.IsNullOrWhiteSpace(portB) ? _localization.GetString("Tab_NoPortSelected") : portB);
}
