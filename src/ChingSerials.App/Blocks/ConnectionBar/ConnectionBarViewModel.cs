using System.Collections.ObjectModel;
using System.Globalization;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.ConnectionBar;

public sealed class PortPickerItem
{
    public required PortDescriptor Descriptor { get; init; }

    public required string PrimaryLabel { get; init; }

    public string SecondaryLabel
    {
        get
        {
            var id = Descriptor.Identity;
            string detail;
            if (!string.IsNullOrWhiteSpace(id.VendorId) && !string.IsNullOrWhiteSpace(id.ProductId))
            {
                detail = string.IsNullOrWhiteSpace(id.SerialNumber)
                    ? $"VID:{id.VendorId} · PID:{id.ProductId}"
                    : $"VID:{id.VendorId} · PID:{id.ProductId} · SN:{id.SerialNumber}";
            }
            else
            {
                detail = Descriptor.Description ?? string.Empty;
            }

            // The COM name is the only reliable disambiguator between identical devices.
            // Prefer showing it once, even when the friendly name already carries it.
            if (!detail.Contains(Descriptor.PortName, StringComparison.OrdinalIgnoreCase))
            {
                detail = string.IsNullOrWhiteSpace(detail)
                    ? Descriptor.PortName
                    : $"{Descriptor.PortName} · {detail}";
            }

            return string.IsNullOrWhiteSpace(detail) ? Descriptor.PortName : detail;
        }
    }

    public override string ToString() => PrimaryLabel;
}

public sealed partial class ConnectionBarViewModel : ObservableObject, IRecipient<ToggleConnectMessage>, IDisposable
{
    public static readonly int[] DataBitsOptions = [5, 6, 7, 8];

    public static readonly SerialParity[] ParityOptions =
    [
        SerialParity.None,
        SerialParity.Odd,
        SerialParity.Even,
        SerialParity.Mark,
        SerialParity.Space,
    ];

    public static readonly SerialStopBits[] StopBitsOptions =
    [
        SerialStopBits.One,
        SerialStopBits.OnePointFive,
        SerialStopBits.Two,
    ];

    public static readonly SerialFlowControl[] FlowControlOptions =
    [
        SerialFlowControl.None,
        SerialFlowControl.RtsCts,
        SerialFlowControl.XonXoff,
        SerialFlowControl.RtsCtsXonXoff,
    ];

    private const int ProfileSaveDebounceMs = 400;

    private readonly ISessionWorkspace _workspace;
    private readonly IPortDiscoveryService _discovery;
    private readonly IDeviceProfileStore _profileStore;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;

    private bool _isUpdatingFromProfile;
    private CancellationTokenSource? _profileSaveDebounceCts;
    private int[] _recentBaudRates = [];

    [ObservableProperty]
    public partial PortPickerItem? SelectedPortItem { get; set; }

    [ObservableProperty]
    public partial bool HasPorts { get; set; }

    [ObservableProperty]
    public partial bool HasSelectedPort { get; set; }

    [ObservableProperty]
    public partial string SelectedPortPrimaryLabel { get; set; }

    [ObservableProperty]
    public partial string SelectedPortTooltip { get; set; }

    [ObservableProperty]
    public partial string EmptyPortPlaceholder { get; set; }

    [ObservableProperty]
    public partial string BaudRateText { get; set; }

    [ObservableProperty]
    public partial string BaudRatePlaceholder { get; set; }

    [ObservableProperty]
    public partial string BaudValidationError { get; set; }

    [ObservableProperty]
    public partial int DataBits { get; set; }

    [ObservableProperty]
    public partial SerialParity Parity { get; set; }

    [ObservableProperty]
    public partial SerialStopBits StopBits { get; set; }

    [ObservableProperty]
    public partial SerialFlowControl FlowControl { get; set; }

    [ObservableProperty]
    public partial bool InitialDtr { get; set; }

    [ObservableProperty]
    public partial bool InitialRts { get; set; }

    [ObservableProperty]
    public partial bool AutoReconnect { get; set; }

    [ObservableProperty]
    public partial SessionState SessionState { get; set; }

    [ObservableProperty]
    public partial int ReconnectAttempt { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ConfigSummary { get; set; }

    [ObservableProperty]
    public partial string ConfigPresetBadge { get; set; }

    [ObservableProperty]
    public partial string PrimaryActionLabel { get; set; }

    [ObservableProperty]
    public partial bool IsConfigEditable { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsConnecting { get; set; }

    [ObservableProperty]
    public partial bool IsReconnecting { get; set; }

    public bool IsSessionActive => SessionState is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting;

    public string SessionStatusText => SessionState switch
    {
        SessionState.Connected => _localization.Format(
            "Status_ConnectedFormat",
            _workspace.Session.CurrentPort?.PortName ?? SelectedPortItem?.Descriptor.PortName ?? string.Empty),
        SessionState.Connecting => _localization.GetString("Status_Connecting"),
        SessionState.Reconnecting => _localization.Format(
            "Status_ReconnectingFormat",
            Math.Max(1, ReconnectAttempt)),
        _ => _localization.GetString("Status_Disconnected"),
    };

    [ObservableProperty]
    public partial bool HasValidBaud { get; set; }

    public ConnectionBarViewModel(
        ISessionWorkspace workspace,
        IPortDiscoveryService discovery,
        IDeviceProfileStore profileStore,
        IAppSettingsStore settingsStore,
        ILocalizationService localization,
        IUiDispatcher dispatcher)
    {
        _workspace = workspace;
        _discovery = discovery;
        _profileStore = profileStore;
        _settingsStore = settingsStore;
        _localization = localization;
        _dispatcher = dispatcher;

        Ports = new ObservableCollection<PortPickerItem>();
        BaudRateOptions = new ObservableCollection<string>();

        _isUpdatingFromProfile = true;
        try
        {
            EmptyPortPlaceholder = _localization.GetString("ConnectionBar_PortPicker.PlaceholderText");
            SelectedPortPrimaryLabel = string.Empty;
            SelectedPortTooltip = EmptyPortPlaceholder;
            BaudRateText = "115200";
            BaudRatePlaceholder = _localization.GetString("ConnectionBar_BaudRatePlaceholder");
            BaudValidationError = string.Empty;
            DataBits = 8;
            Parity = SerialParity.None;
            StopBits = SerialStopBits.One;
            FlowControl = SerialFlowControl.None;
            AutoReconnect = true;
            SessionState = SessionState.Disconnected;
            ConfigSummary = "115200 · 8N1";
            ConfigPresetBadge = _localization.GetString("ConnectionBar_CommonConfigBadge");
            PrimaryActionLabel = string.Empty;
            IsConfigEditable = true;
            HasValidBaud = true;
        }
        finally
        {
            _isUpdatingFromProfile = false;
        }

        _discovery.PortsChanged += OnPortsChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.DemoModeChanged += OnDemoModeChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        WeakReferenceMessenger.Default.Register(this);

        RefreshActionText();
        RebuildBaudRateOptions();
        RebuildConfigSummary();
    }

    public ObservableCollection<PortPickerItem> Ports { get; }

    public ObservableCollection<string> BaudRateOptions { get; }

    public bool CanToggleConnection =>
        (SessionState is SessionState.Connected or SessionState.Reconnecting)
        || (!IsBusy && SelectedPortItem is not null && HasValidBaud);

    public void InitializeFromSettings(AppSettings settings)
    {
        AutoReconnect = settings.AutoReconnect;
        _workspace.Session.AutoReconnectEnabled = settings.AutoReconnect;
        _recentBaudRates = settings.RecentBaudRates ?? [];
        RebuildBaudRateOptions();
        RefreshPorts();
    }

    [RelayCommand]
    public void RefreshPorts()
    {
        var rawPorts = _discovery.GetPorts();
        ApplyPortsList(rawPorts);
    }

    [RelayCommand]
    public async Task ToggleConnectAsync()
    {
        if (SessionState is SessionState.Connected or SessionState.Reconnecting or SessionState.Connecting)
        {
            IsBusy = true;
            OnPropertyChanged(nameof(CanToggleConnection));
            try
            {
                await _workspace.DisconnectAsync();
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(CanToggleConnection));
            }

            return;
        }

        if (SelectedPortItem is null || !HasValidBaud)
        {
            return;
        }

        ApplyConfigToWorkspace();
        _workspace.SelectedPort = SelectedPortItem.Descriptor;
        _workspace.Session.AutoReconnectEnabled = AutoReconnect;

        IsBusy = true;
        OnPropertyChanged(nameof(CanToggleConnection));
        try
        {
            await _workspace.ConnectSelectedAsync();

            // Persist each concern under its own condition, then write the settings once.
            var updated = _settingsStore.Current;

            // Recent baud rates are a global user preference, independent of device identity.
            if (BaudRateRules.TryParse(BaudRateText, out var openedBaud))
            {
                _recentBaudRates = BaudRateRules.RecordRecent(_recentBaudRates, openedBaud);
                RebuildBaudRateOptions();
                updated = updated with { RecentBaudRates = _recentBaudRates };
            }

            var fingerprint = SelectedPortItem.Descriptor.Identity.Fingerprint;
            if (!string.IsNullOrWhiteSpace(fingerprint)
                && !fingerprint.Equals(SwitchableSerialTransportFactory.DemoFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                updated = updated with
                {
                    LastDeviceFingerprint = fingerprint,
                    AutoReconnect = AutoReconnect,
                };
            }

            if (!ReferenceEquals(updated, _settingsStore.Current))
            {
                await _settingsStore.SaveAsync(updated);
            }
        }
        catch (OperationCanceledException)
        {
            // User canceled open.
        }
        catch (SerialTransportException)
        {
            // Already surfaced via IPortSession.ErrorOccurred -> WorkbenchHost InfoBar.
        }
        catch (StorageException ex)
        {
            SurfaceStorageError(ex);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanToggleConnection));
        }
    }

    // RelayCommand target bound via ViewModel instance in XAML.
#pragma warning disable CA1822
    [RelayCommand]
    public void OpenSettingsDialog() =>
        WeakReferenceMessenger.Default.Send(new OpenSettingsMessage());
#pragma warning restore CA1822

    public void Receive(ToggleConnectMessage message) =>
        _dispatcher.Enqueue(() => _ = ToggleConnectAsync());

    partial void OnSelectedPortItemChanged(PortPickerItem? value)
    {
        _workspace.SelectedPort = value?.Descriptor;
        UpdateSelectedPortDisplay(value);
        OnPropertyChanged(nameof(CanToggleConnection));

        if (value is null || SessionState != SessionState.Disconnected)
        {
            return;
        }

        var profile = _profileStore.FindByFingerprint(value.Descriptor.Identity.Fingerprint);
        if (profile is not null)
        {
            ApplyDeviceProfile(profile);
        }
    }

    partial void OnBaudRateTextChanged(string value)
    {
        if (BaudRateRules.TryParse(value, out _))
        {
            HasValidBaud = true;
            BaudValidationError = string.Empty;
            ApplyConfigToWorkspace();
        }
        else
        {
            HasValidBaud = false;
            BaudValidationError = _localization.Format(
                "ConnectionBar_InvalidBaudError",
                BaudRateRules.MinBaudRate,
                BaudRateRules.MaxBaudRate);
        }

        OnPropertyChanged(nameof(CanToggleConnection));
    }

    partial void OnDataBitsChanged(int value) => ApplyConfigToWorkspace();

    partial void OnParityChanged(SerialParity value) => ApplyConfigToWorkspace();

    partial void OnStopBitsChanged(SerialStopBits value) => ApplyConfigToWorkspace();

    partial void OnFlowControlChanged(SerialFlowControl value) => ApplyConfigToWorkspace();

    partial void OnInitialDtrChanged(bool value) => ApplyConfigToWorkspace();

    partial void OnInitialRtsChanged(bool value) => ApplyConfigToWorkspace();

    partial void OnAutoReconnectChanged(bool value)
    {
        _workspace.Session.AutoReconnectEnabled = value;
        if (!_isUpdatingFromProfile)
        {
            _ = PersistAutoReconnectSettingAsync(value);
        }
    }

    private void ApplyDeviceProfile(DeviceProfile profile)
    {
        _isUpdatingFromProfile = true;
        try
        {
            BaudRateText = profile.SerialConfig.BaudRate.ToString(CultureInfo.InvariantCulture);
            DataBits = profile.SerialConfig.DataBits;
            Parity = profile.SerialConfig.Parity;
            StopBits = profile.SerialConfig.StopBits;
            FlowControl = profile.SerialConfig.FlowControl;
            InitialDtr = profile.SerialConfig.InitialDtr;
            InitialRts = profile.SerialConfig.InitialRts;

            _workspace.PendingConfig = profile.SerialConfig;
            _workspace.UpdateDisplayOptions(d => d with
            {
                ViewMode = profile.ViewMode,
                Encoding = profile.Encoding,
            });

            if (profile.Framing is not null)
            {
                _workspace.Session.UpdateFraming(profile.Framing, profile.ViewMode);
            }

            RebuildConfigSummary();
        }
        finally
        {
            _isUpdatingFromProfile = false;
        }
    }

    private void ApplyConfigToWorkspace()
    {
        if (!BaudRateRules.TryParse(BaudRateText, out var baud))
        {
            return;
        }

        var config = new SerialConfig(
            BaudRate: baud,
            DataBits: DataBits,
            Parity: Parity,
            StopBits: StopBits,
            FlowControl: FlowControl,
            InitialDtr: InitialDtr,
            InitialRts: InitialRts);

        _workspace.PendingConfig = config;
        RebuildConfigSummary();

        if (!_isUpdatingFromProfile && SelectedPortItem is not null)
        {
            SchedulePersistActiveProfile();
        }
    }

    private void SchedulePersistActiveProfile()
    {
        var previous = _profileSaveDebounceCts;
        var next = new CancellationTokenSource();
        _profileSaveDebounceCts = next;

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            previous.Dispose();
        }

        _ = PersistActiveProfileDebouncedAsync(next.Token);
    }

    private async Task PersistActiveProfileDebouncedAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(ProfileSaveDebounceMs, ct);
            await _workspace.PersistActiveProfileAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer config edit or ViewModel disposal.
        }
        catch (StorageException ex)
        {
            SurfaceStorageError(ex);
        }
    }

    private void SurfaceStorageError(StorageException ex) =>
        WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
            InfoBarSeverity.Error));

    private void RebuildConfigSummary()
    {
        var parityChar = Parity switch
        {
            SerialParity.None => "N",
            SerialParity.Odd => "O",
            SerialParity.Even => "E",
            SerialParity.Mark => "M",
            SerialParity.Space => "S",
            _ => "N",
        };

        var stopText = StopBits switch
        {
            SerialStopBits.One => "1",
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => "1",
        };

        var baudLabel = string.IsNullOrWhiteSpace(BaudRateText) ? "115200" : BaudRateText.Trim();
        ConfigSummary = $"{baudLabel} · {DataBits}{parityChar}{stopText}";

        var isCommon = BaudRateRules.TryParse(baudLabel, out var baud)
            && baud == 115200
            && DataBits == 8
            && Parity == SerialParity.None
            && StopBits == SerialStopBits.One;
        ConfigPresetBadge = _localization.GetString(
            isCommon ? "ConnectionBar_CommonConfigBadge" : "ConnectionBar_CustomConfigBadge");
    }

    private void RebuildBaudRateOptions()
    {
        BaudRateOptions.Clear();
        foreach (var rate in BaudRateRules.BuildOptions(_recentBaudRates))
        {
            BaudRateOptions.Add(rate.ToString(CultureInfo.InvariantCulture));
        }
    }

    private void RefreshActionText()
    {
        PrimaryActionLabel = SessionState switch
        {
            SessionState.Connected => _localization.GetString("ConnectionBar_CloseLabel"),
            SessionState.Connecting => _localization.GetString("ConnectionBar_ConnectingLabel"),
            SessionState.Reconnecting => _localization.Format("ConnectionBar_ReconnectingLabel", Math.Max(1, ReconnectAttempt)),
            _ => _localization.GetString("ConnectionBar_OpenLabel"),
        };
    }

    private void ApplyPortsList(IReadOnlyList<PortDescriptor> rawPorts)
    {
        var previousPortName = SelectedPortItem?.Descriptor.PortName;
        var previousFingerprint = SelectedPortItem?.Descriptor.Identity.Fingerprint
            ?? _settingsStore.Current.LastDeviceFingerprint;

        var combined = new List<PortDescriptor>(rawPorts.Count + 1);
        combined.AddRange(rawPorts);
        if (_workspace.IsDemoMode)
        {
            combined.Add(SwitchableSerialTransportFactory.CreateDemoPortDescriptor());
        }

        Ports.Clear();
        var labels = DeviceIdentityParser.DisambiguateDisplayNames(combined);
        for (var i = 0; i < combined.Count; i++)
        {
            Ports.Add(new PortPickerItem { Descriptor = combined[i], PrimaryLabel = labels[i] });
        }

        HasPorts = Ports.Count > 0;

        if (Ports.Count == 0)
        {
            SelectedPortItem = null;
            return;
        }

        PortPickerItem? match = null;
        if (!string.IsNullOrWhiteSpace(previousPortName))
        {
            match = Ports.FirstOrDefault(p => p.Descriptor.PortName.Equals(previousPortName, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null && !string.IsNullOrWhiteSpace(previousFingerprint))
        {
            match = Ports.FirstOrDefault(p => p.Descriptor.Identity.Fingerprint.Equals(previousFingerprint, StringComparison.OrdinalIgnoreCase));
        }

        SelectedPortItem = match ?? Ports[0];
    }

    private async Task PersistAutoReconnectSettingAsync(bool enabled)
    {
        try
        {
            await _settingsStore.SaveAsync(_settingsStore.Current with { AutoReconnect = enabled });
        }
        catch (StorageException)
        {
            // Ignore non-fatal settings write failure.
        }
    }

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e) =>
        _dispatcher.Enqueue(() => ApplyPortsList(e.CurrentPorts));

    private void OnDemoModeChanged(object? sender, bool isDemo) =>
        _dispatcher.Enqueue(RefreshPorts);

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            SessionState = e.NewState;
            ReconnectAttempt = e.ReconnectAttempt;
            IsConnected = e.NewState == SessionState.Connected;
            IsConnecting = e.NewState == SessionState.Connecting;
            IsReconnecting = e.NewState == SessionState.Reconnecting;
            IsConfigEditable = e.NewState == SessionState.Disconnected;
            RefreshActionText();
            OnPropertyChanged(nameof(CanToggleConnection));
            OnPropertyChanged(nameof(IsSessionActive));
            OnPropertyChanged(nameof(SessionStatusText));

            if (e.Port is not null)
            {
                var matching = Ports.FirstOrDefault(p => p.Descriptor.PortName.Equals(e.Port.PortName, StringComparison.OrdinalIgnoreCase));
                if (matching is not null && !ReferenceEquals(SelectedPortItem, matching))
                {
                    SelectedPortItem = matching;
                }
            }
        });

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            EmptyPortPlaceholder = _localization.GetString("ConnectionBar_PortPicker.PlaceholderText");
            BaudRatePlaceholder = _localization.GetString("ConnectionBar_BaudRatePlaceholder");
            if (!HasValidBaud)
            {
                BaudValidationError = _localization.Format(
                    "ConnectionBar_InvalidBaudError",
                    BaudRateRules.MinBaudRate,
                    BaudRateRules.MaxBaudRate);
            }

            RebuildConfigSummary();
            UpdateSelectedPortDisplay(SelectedPortItem);
            RefreshActionText();
            OnPropertyChanged(nameof(IsSessionActive));
            OnPropertyChanged(nameof(SessionStatusText));
        });

    private void UpdateSelectedPortDisplay(PortPickerItem? item)
    {
        HasSelectedPort = item is not null;
        if (item is null)
        {
            SelectedPortPrimaryLabel = string.Empty;
            SelectedPortTooltip = EmptyPortPlaceholder;
            return;
        }

        SelectedPortPrimaryLabel = item.PrimaryLabel.Contains(item.Descriptor.PortName, StringComparison.OrdinalIgnoreCase)
            ? item.PrimaryLabel
            : $"{item.Descriptor.PortName} · {item.PrimaryLabel}";
        SelectedPortTooltip = string.IsNullOrWhiteSpace(item.SecondaryLabel)
            ? item.PrimaryLabel
            : $"{item.PrimaryLabel}\n{item.SecondaryLabel}";
    }

    public void Dispose()
    {
        if (_profileSaveDebounceCts is not null)
        {
            try
            {
                _profileSaveDebounceCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            _profileSaveDebounceCts.Dispose();
            _profileSaveDebounceCts = null;
        }

        _discovery.PortsChanged -= OnPortsChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.DemoModeChanged -= OnDemoModeChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}
