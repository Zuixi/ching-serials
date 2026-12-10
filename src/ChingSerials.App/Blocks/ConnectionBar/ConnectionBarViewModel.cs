using System.Collections.ObjectModel;
using System.Diagnostics;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.ConnectionBar;

public sealed partial class PortPickerItem : ObservableObject
{
    public required PortDescriptor Descriptor { get; init; }

    public required string PrimaryLabel { get; init; }

    [ObservableProperty]
    public partial string LeaseBadgeText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectable))]
    public partial bool IsLeasedByOtherTab { get; set; }

    [ObservableProperty]
    public partial Guid? LeaseOwnerTabId { get; set; }

    /// <summary>A port leased by another tab can never be selected.</summary>
    public bool IsSelectable => !IsLeasedByOtherTab;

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
    private const int ProfileSaveDebounceMs = 400;

    private readonly ISessionWorkspace _workspace;
    private readonly IPortDiscoveryService _discovery;
    private readonly IPortLeaseRegistry _leaseRegistry;
    private readonly IDeviceProfileStore _profileStore;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly IMcpSettingsStore _mcpSettingsStore;
    private readonly McpHostManager _mcpHostManager;

    private bool _isUpdatingFromProfile;
    private bool _isAutoSelectingPort;
    private string? _preferredPortName;
    private string? _preferredFingerprint;
    private CancellationTokenSource? _profileSaveDebounceCts;
    private int[] _recentBaudRates = [];

    [ObservableProperty]
    public partial PortPickerItem? SelectedPortItem { get; set; }

    [ObservableProperty]
    public partial bool HasPorts { get; set; }

    [ObservableProperty]
    public partial bool IsAllPortsLeased { get; set; }

    [ObservableProperty]
    public partial bool HasSelectedPort { get; set; }

    [ObservableProperty]
    public partial string SelectedPortPrimaryLabel { get; set; }

    [ObservableProperty]
    public partial string SelectedPortName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedPortDeviceSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedPortTooltip { get; set; }

    [ObservableProperty]
    public partial string EmptyPortPlaceholder { get; set; }

    [ObservableProperty]
    public partial SessionState SessionState { get; set; }

    [ObservableProperty]
    public partial int ReconnectAttempt { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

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

    public ConnectionBarViewModel(
        ISessionWorkspace workspace,
        IPortDiscoveryService discovery,
        IPortLeaseRegistry leaseRegistry,
        IDeviceProfileStore profileStore,
        IAppSettingsStore settingsStore,
        ISettingsWindowService settingsWindowService,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IMessenger messenger,
        IMcpSettingsStore mcpSettingsStore,
        McpHostManager mcpHostManager)
    {
        _workspace = workspace;
        _discovery = discovery;
        _leaseRegistry = leaseRegistry;
        _profileStore = profileStore;
        _settingsStore = settingsStore;
        _settingsWindowService = settingsWindowService;
        _localization = localization;
        _dispatcher = dispatcher;
        _messenger = messenger;
        _mcpSettingsStore = mcpSettingsStore;
        _mcpHostManager = mcpHostManager;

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
            AutoReconnect = _settingsStore.Current.AutoReconnect;
            _recentBaudRates = _settingsStore.Current.RecentBaudRates ?? [];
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
        _leaseRegistry.Changed += OnPortLeasesChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.DemoModeChanged += OnDemoModeChanged;
        _settingsStore.Changed += OnAppSettingsChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        _workspace.CenterLayoutChanged += OnWorkspaceCenterLayoutChanged;
        CenterLayout = _workspace.CenterLayout;
        _messenger.Register(this);

        _workspace.McpStateChanged += OnMcpStateChanged;
        _workspace.TabMetadataChanged += OnTabMetadataChanged;
        _mcpSettingsStore.Changed += OnMcpSettingsChanged;
        _mcpHostManager.StatusChanged += OnMcpHostStatusChanged;

        RefreshActionText();
        RebuildBaudRateOptions();
        RebuildConfigSummary();
        RefreshMcpBadge();
        RefreshFlashBanner();
    }

    public ObservableCollection<PortPickerItem> Ports { get; }

    /// <summary>Raised on the UI thread after lease badges / selectability were recomputed.</summary>
    public event EventHandler? PortSelectabilityChanged;

    public bool CanToggleConnection =>
        (SessionState is SessionState.Connected or SessionState.Reconnecting)
        || (!IsBusy && SelectedPortItem is { IsSelectable: true } && HasValidBaud);

    public void InitializeFromSettings(AppSettings settings, IReadOnlyList<PortDescriptor>? preloadedPorts = null)
    {
        AutoReconnect = settings.AutoReconnect;
        _workspace.Session.AutoReconnectEnabled = settings.AutoReconnect;
        _recentBaudRates = settings.RecentBaudRates ?? [];
        RebuildBaudRateOptions();
        if (preloadedPorts is not null)
        {
            ApplyPortsList(preloadedPorts);
        }
        else
        {
            RefreshPorts();
        }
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

        if (SelectedPortItem is not { IsSelectable: true } || !HasValidBaud)
        {
            return;
        }

        ApplyConfigToWorkspace();
        _workspace.SelectedPort = SelectedPortItem.Descriptor;
        _workspace.Session.AutoReconnectEnabled = AutoReconnect;

        IsBusy = true;
        OnPropertyChanged(nameof(CanToggleConnection));
        AppSettings? settingsToPersist = null;
        var connectStartedAt = Stopwatch.GetTimestamp();
        try
        {
            await _workspace.ConnectSelectedAsync();

            if (_workspace.Session.State != SessionState.Connected)
            {
                return;
            }

            var connectElapsedMs = Stopwatch.GetElapsedTime(connectStartedAt).TotalMilliseconds;
            Trace.TraceInformation(
                $"[ChingSerials.App] ConnectSelectedAsync({SelectedPortItem.Descriptor.PortName}) completed in {connectElapsedMs:F1} ms.");

            // Persist each concern only when its value actually changed, avoiding redundant
            // AtomicJsonStore writes on repeat connects to the same device and baud rate.
            var current = _settingsStore.Current;
            var updated = current;

            if (BaudRateRules.TryParse(BaudRateText, out var openedBaud))
            {
                var nextRecent = BaudRateRules.RecordRecent(_recentBaudRates, openedBaud);
                if (!nextRecent.AsSpan().SequenceEqual(_recentBaudRates))
                {
                    _recentBaudRates = nextRecent;
                    RebuildBaudRateOptions();
                    updated = updated with { RecentBaudRates = _recentBaudRates };
                }
            }

            var fingerprint = SelectedPortItem.Descriptor.Identity.Fingerprint;
            if (!string.IsNullOrWhiteSpace(fingerprint)
                && !fingerprint.Equals(SwitchableSerialTransportFactory.DemoFingerprint, StringComparison.OrdinalIgnoreCase)
                && (!string.Equals(updated.LastDeviceFingerprint, fingerprint, StringComparison.Ordinal)
                    || updated.AutoReconnect != AutoReconnect))
            {
                updated = updated with
                {
                    LastDeviceFingerprint = fingerprint,
                    AutoReconnect = AutoReconnect,
                };
            }

            if (!ReferenceEquals(updated, current))
            {
                settingsToPersist = updated;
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

        if (settingsToPersist is not null)
        {
            PersistPostConnectSettingsAsync(settingsToPersist).Forget();
        }
    }

    private async Task PersistPostConnectSettingsAsync(AppSettings updated)
    {
        try
        {
            await _settingsStore.SaveAsync(updated).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // App shutting down.
        }
        catch (StorageException ex)
        {
            _dispatcher.Enqueue(() => SurfaceStorageError(ex));
        }
    }

    [RelayCommand]
    public void OpenSettingsDialog() => _settingsWindowService.ShowOrActivate();

    public void Receive(ToggleConnectMessage message) =>
        _dispatcher.Enqueue(() => ToggleConnectAsync().Forget());

    partial void OnSelectedPortItemChanged(PortPickerItem? value)
    {
        if (value is not null && !_isAutoSelectingPort)
        {
            // Remember the user's intent so an automatic fallback (preferred port leased elsewhere)
            // can restore it once the port is released.
            _preferredPortName = value.Descriptor.PortName;
            _preferredFingerprint = value.Descriptor.Identity.Fingerprint;
        }

        _workspace.SelectedPort = value?.Descriptor;
        UpdateSelectedPortDisplay(value);
        OnPropertyChanged(nameof(CanToggleConnection));
        RefreshMcpBadge();

        if (value is null || SessionState != SessionState.Disconnected)
        {
            return;
        }

        var profile = _profileStore.FindByFingerprint(value.Descriptor.Identity.Fingerprint);
        if (profile is not null)
        {
            ApplyDeviceProfile(profile);
        }
        else
        {
            _workspace.ApplyProfileSendLineEnding(null);
        }
    }

    private void SurfaceStorageError(StorageException ex) =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
            InfoBarSeverity.Error));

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
        var preferredPortName = _preferredPortName ?? previousPortName;
        var preferredFingerprint = _preferredFingerprint
            ?? SelectedPortItem?.Descriptor.Identity.Fingerprint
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
            var item = new PortPickerItem { Descriptor = combined[i], PrimaryLabel = labels[i] };
            UpdatePortLeaseBadge(item);
            Ports.Add(item);
        }

        HasPorts = Ports.Count > 0;
        UpdateAllPortsLeasedState();

        // Ports leased by another tab are never selectable; selection falls back to the first free port or null.
        var chosen = PortSelectionPolicy.Choose(
            combined,
            p => Ports.First(i => ReferenceEquals(i.Descriptor, p)).IsSelectable,
            preferredPortName,
            preferredFingerprint,
            previousPortName);

        SetSelectedPortAutomatically(chosen >= 0 ? Ports[chosen] : null);
    }

    private void SetSelectedPortAutomatically(PortPickerItem? item)
    {
        _isAutoSelectingPort = true;
        try
        {
            SelectedPortItem = item;
        }
        finally
        {
            _isAutoSelectingPort = false;
        }
    }

    private void UpdateAllPortsLeasedState()
    {
        var allLeased = Ports.Count > 0 && Ports.All(static p => !p.IsSelectable);
        IsAllPortsLeased = allLeased;
        EmptyPortPlaceholder = allLeased
            ? _localization.GetString("ConnectionBar_AllPortsInUsePlaceholder")
            : _localization.GetString("ConnectionBar_PortPicker.PlaceholderText");
        if (SelectedPortItem is null)
        {
            SelectedPortTooltip = EmptyPortPlaceholder;
        }
    }

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e) =>
        _dispatcher.Enqueue(() => ApplyPortsList(e.CurrentPorts));

    private void OnPortLeasesChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshPortLeaseBadges);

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
            RefreshMcpBadge();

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
            UpdateAllPortsLeasedState();
            BaudRatePlaceholder = _localization.GetString("ConnectionBar_BaudRatePlaceholder");
            if (!HasValidBaud)
            {
                BaudValidationError = _localization.Format(
                    "ConnectionBar_InvalidBaudError",
                    BaudRateRules.MinBaudRate,
                    BaudRateRules.MaxBaudRate);
            }

            RebuildConfigSummary();
            RefreshPortLeaseBadges();
            RefreshActionText();
            OnPropertyChanged(nameof(IsSessionActive));
            OnPropertyChanged(nameof(SessionStatusText));
            RefreshMcpBadge();
            RefreshFlashBanner();
        });

    private void RefreshPortLeaseBadges()
    {
        for (var i = 0; i < Ports.Count; i++)
        {
            UpdatePortLeaseBadge(Ports[i]);
        }

        UpdateAllPortsLeasedState();

        // Only an idle tab may be re-pointed; a Connected/Reconnecting tab owns its own lease.
        if (SessionState == SessionState.Disconnected)
        {
            var descriptors = Ports.Select(static p => p.Descriptor).ToList();
            var chosen = PortSelectionPolicy.Choose(
                descriptors,
                p => Ports.First(i => ReferenceEquals(i.Descriptor, p)).IsSelectable,
                _preferredPortName ?? SelectedPortItem?.Descriptor.PortName,
                _preferredFingerprint ?? SelectedPortItem?.Descriptor.Identity.Fingerprint,
                SelectedPortItem?.Descriptor.PortName);
            var target = chosen >= 0 ? Ports[chosen] : null;
            if (!ReferenceEquals(target, SelectedPortItem))
            {
                SetSelectedPortAutomatically(target);
            }
        }

        UpdateSelectedPortDisplay(SelectedPortItem);
        OnPropertyChanged(nameof(CanToggleConnection));
        PortSelectabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdatePortLeaseBadge(PortPickerItem item)
    {
        var owner = _leaseRegistry.TryGetOwner(item.Descriptor.PortName);
        if (owner is { } lease && lease.OwnerTabId != _workspace.TabId)
        {
            var ownerTitle = string.IsNullOrWhiteSpace(lease.OwnerTabTitle)
                ? _localization.GetString("Tab_NewSessionTitle")
                : lease.OwnerTabTitle;
            item.IsLeasedByOtherTab = true;
            item.LeaseOwnerTabId = lease.OwnerTabId;
            item.LeaseBadgeText = _localization.Format("ConnectionBar_PortInUseBadgeFormat", ownerTitle);
        }
        else
        {
            item.IsLeasedByOtherTab = false;
            item.LeaseOwnerTabId = null;
            item.LeaseBadgeText = string.Empty;
        }
    }

    private void UpdateSelectedPortDisplay(PortPickerItem? item)
    {
        HasSelectedPort = item is not null;
        if (item is null)
        {
            SelectedPortPrimaryLabel = string.Empty;
            SelectedPortName = string.Empty;
            SelectedPortDeviceSummary = string.Empty;
            SelectedPortTooltip = EmptyPortPlaceholder;
            return;
        }

        SelectedPortName = item.Descriptor.PortName;
        SelectedPortDeviceSummary = ExtractDeviceSummary(item.PrimaryLabel, item.Descriptor.PortName);
        SelectedPortPrimaryLabel = string.IsNullOrWhiteSpace(SelectedPortDeviceSummary)
            ? SelectedPortName
            : $"{SelectedPortName} · {SelectedPortDeviceSummary}";
        var baseTooltip = string.IsNullOrWhiteSpace(item.SecondaryLabel)
            ? item.PrimaryLabel
            : $"{item.PrimaryLabel}\n{item.SecondaryLabel}";
        SelectedPortTooltip = item.IsLeasedByOtherTab && !string.IsNullOrWhiteSpace(item.LeaseBadgeText)
            ? $"{baseTooltip}\n{item.LeaseBadgeText}"
            : baseTooltip;
    }

    private static string ExtractDeviceSummary(string primaryLabel, string portName)
    {
        if (string.IsNullOrWhiteSpace(primaryLabel))
        {
            return string.Empty;
        }

        var trimmed = primaryLabel.Trim();
        if (string.Equals(trimmed, portName, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var suffix = $"({portName})";
        if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^suffix.Length].Trim();
        }

        return trimmed;
    }

    private void OnAppSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher.Enqueue(() =>
        {
            var previousFlag = _isUpdatingFromProfile;
            _isUpdatingFromProfile = true;
            try
            {
                if (AutoReconnect != settings.AutoReconnect)
                {
                    AutoReconnect = settings.AutoReconnect;
                }

                var updatedRecent = settings.RecentBaudRates ?? [];
                if (!_recentBaudRates.SequenceEqual(updatedRecent))
                {
                    _recentBaudRates = updatedRecent;
                    RebuildBaudRateOptions();
                }
            }
            finally
            {
                _isUpdatingFromProfile = previousFlag;
            }
        });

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
        _leaseRegistry.Changed -= OnPortLeasesChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.DemoModeChanged -= OnDemoModeChanged;
        _settingsStore.Changed -= OnAppSettingsChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _workspace.CenterLayoutChanged -= OnWorkspaceCenterLayoutChanged;
        _workspace.McpStateChanged -= OnMcpStateChanged;
        _workspace.TabMetadataChanged -= OnTabMetadataChanged;
        _mcpSettingsStore.Changed -= OnMcpSettingsChanged;
        _mcpHostManager.StatusChanged -= OnMcpHostStatusChanged;
        _messenger.UnregisterAll(this);
    }
}
