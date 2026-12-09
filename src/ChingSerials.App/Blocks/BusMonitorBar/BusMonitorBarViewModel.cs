using System.Collections.ObjectModel;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Blocks.BusMonitorBar;

public sealed partial class BusChannelPortItem : ObservableObject
{
    public required PortDescriptor Descriptor { get; init; }

    public required string PrimaryLabel { get; init; }

    [ObservableProperty]
    public partial string LeaseBadgeText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectable))]
    public partial bool IsLeasedByOtherTab { get; set; }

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

            if (!Descriptor.DisplayName.Contains(Descriptor.PortName, StringComparison.OrdinalIgnoreCase))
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

public sealed partial class BusMonitorBarViewModel : ObservableObject,
    IRecipient<ToggleConnectMessage>,
    IRecipient<BusModbusDecoderStateChangedMessage>,
    IDisposable
{
    internal const int MaxAliasLength = 8;

    private readonly IBusMonitorWorkspace _workspace;
    private readonly IPortDiscoveryService _discovery;
    private readonly IPortLeaseRegistry _leaseRegistry;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly IMcpSettingsStore _mcpSettingsStore;
    private readonly McpHostManager _mcpHostManager;

    private bool _isInitializing;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedPortA))]
    public partial BusChannelPortItem? SelectedPortAItem { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedPortB))]
    public partial BusChannelPortItem? SelectedPortBItem { get; set; }

    [ObservableProperty]
    public partial string AliasAText { get; set; }

    [ObservableProperty]
    public partial string AliasBText { get; set; }

    [ObservableProperty]
    public partial string PortConflictError { get; set; }

    [ObservableProperty]
    public partial bool HasPortConflict { get; set; }

    [ObservableProperty]
    public partial bool HasPorts { get; set; }

    [ObservableProperty]
    public partial string EmptyPortPlaceholder { get; set; }

    [ObservableProperty]
    public partial BusMonitorState MonitorState { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string PrimaryActionLabel { get; set; }

    [ObservableProperty]
    public partial bool IsDemoBusRunning { get; set; }

    [ObservableProperty]
    public partial bool IsModbusDecoderOpen { get; set; }

    public BusMonitorBarViewModel(
        IBusMonitorWorkspace workspace,
        IPortDiscoveryService discovery,
        IPortLeaseRegistry leaseRegistry,
        ISettingsWindowService settingsWindowService,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IMessenger messenger,
        IMcpSettingsStore mcpSettingsStore,
        McpHostManager mcpHostManager)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(leaseRegistry);
        ArgumentNullException.ThrowIfNull(settingsWindowService);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(messenger);
        ArgumentNullException.ThrowIfNull(mcpSettingsStore);
        ArgumentNullException.ThrowIfNull(mcpHostManager);

        _workspace = workspace;
        _discovery = discovery;
        _leaseRegistry = leaseRegistry;
        _settingsWindowService = settingsWindowService;
        _localization = localization;
        _dispatcher = dispatcher;
        _messenger = messenger;
        _mcpSettingsStore = mcpSettingsStore;
        _mcpHostManager = mcpHostManager;

        PortAOptions = new ObservableCollection<BusChannelPortItem>();
        PortBOptions = new ObservableCollection<BusChannelPortItem>();

        AliasAText = string.Empty;
        AliasBText = string.Empty;
        PortConflictError = string.Empty;
        EmptyPortPlaceholder = string.Empty;
        PrimaryActionLabel = string.Empty;

        InitializeConfiguration();

        _discovery.PortsChanged += OnPortsChanged;
        _leaseRegistry.Changed += OnLeaseRegistryChanged;
        _workspace.MonitorSession.StateChanged += OnMonitorStateChanged;
        _workspace.MonitorSession.PinsChanged += OnPinsChanged;
        _workspace.CenterLayoutChanged += OnWorkspaceCenterLayoutChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        _messenger.RegisterAll(this);

        _workspace.McpStateChanged += OnMcpStateChanged;
        _mcpSettingsStore.Changed += OnMcpSettingsChanged;
        _mcpHostManager.StatusChanged += OnMcpHostStatusChanged;

        _isInitializing = true;
        try
        {
            AliasAText = _workspace.AliasA;
            AliasBText = _workspace.AliasB;
        }
        finally
        {
            _isInitializing = false;
        }

        MonitorState = _workspace.MonitorSession.State;
        IsDemoBusRunning = _workspace.IsDemoBusRunning;
        RefreshPorts();
        RefreshPins();
        RefreshActionText();
        RefreshMcpBadge();
    }

    public ObservableCollection<BusChannelPortItem> PortAOptions { get; }

    public ObservableCollection<BusChannelPortItem> PortBOptions { get; }

    public bool IsActive => MonitorState != BusMonitorState.Disconnected;

    public bool HasSelectedPortA => SelectedPortAItem is not null;

    public bool HasSelectedPortB => SelectedPortBItem is not null;

    public bool IsConfigEditable => MonitorState == BusMonitorState.Disconnected;

    public bool CanSwapChannels => IsConfigEditable;

    public bool CanStartMonitoring =>
        MonitorState == BusMonitorState.Disconnected
        && SelectedPortAItem is { IsSelectable: true }
        && SelectedPortBItem is { IsSelectable: true }
        && !HasPortConflict
        && HasValidConfig;

    public bool CanToggleMonitoring => IsActive || CanStartMonitoring;

    public void InitializeFromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _workspace.MonitorSession.AutoReconnectEnabled = settings.AutoReconnect;
        RefreshPorts();
    }

    [RelayCommand]
    public void RefreshPorts()
    {
        var rawPorts = _discovery.GetPorts();
        ApplyPortsList(rawPorts);
    }

    [RelayCommand]
    public void ApplyAliasPresetA(string? preset) => ApplyAliasPreset(isChannelA: true, preset);

    [RelayCommand]
    public void ApplyAliasPresetB(string? preset) => ApplyAliasPreset(isChannelA: false, preset);

    [RelayCommand]
    public void SwapChannels()
    {
        if (!CanSwapChannels)
        {
            return;
        }

        _workspace.SwapChannels();
        _isInitializing = true;
        try
        {
            AliasAText = _workspace.AliasA;
            AliasBText = _workspace.AliasB;
            SelectedPortAItem = FindByName(_workspace.SelectedPortA?.PortName);
            SelectedPortBItem = FindByName(_workspace.SelectedPortB?.PortName);
        }
        finally
        {
            _isInitializing = false;
        }

        ValidateSelection();
        OnPropertyChanged(nameof(CanStartMonitoring));
        OnPropertyChanged(nameof(CanToggleMonitoring));
    }

    [RelayCommand]
    public async Task ToggleMonitoringAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (IsActive)
        {
            IsBusy = true;
            try
            {
                await _workspace.StopMonitoringAsync();
            }
            finally
            {
                IsBusy = false;
                RefreshActionText();
                OnPropertyChanged(nameof(CanStartMonitoring));
                OnPropertyChanged(nameof(CanToggleMonitoring));
            }

            return;
        }

        if (!CanStartMonitoring)
        {
            return;
        }

        ApplyConfigurationToWorkspace();
        // Auto-selected picker items bypass the property-changed hooks, so sync explicitly
        // before the workspace reads its selected ports.
        _workspace.SelectedPortA = SelectedPortAItem?.Descriptor;
        _workspace.SelectedPortB = SelectedPortBItem?.Descriptor;
        IsBusy = true;
        OnPropertyChanged(nameof(CanStartMonitoring));
        OnPropertyChanged(nameof(CanToggleMonitoring));
        try
        {
            await _workspace.StartMonitoringAsync();
        }
        catch (SerialTransportException)
        {
            // Classified and surfaced by BusMonitorSession.ErrorOccurred -> InfoBar banner.
        }
        catch (ArgumentException)
        {
            // Guarded by inline validation; never let an invalid config crash the tab.
        }
        finally
        {
            IsBusy = false;
            RefreshActionText();
            OnPropertyChanged(nameof(CanStartMonitoring));
            OnPropertyChanged(nameof(CanToggleMonitoring));
        }
    }

    [RelayCommand]
    public async Task ToggleDemoBusAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (_workspace.IsDemoBusRunning)
            {
                await _workspace.StopMonitoringAsync();
            }
            else
            {
                if (IsActive)
                {
                    await _workspace.StopMonitoringAsync();
                }

                await _workspace.ToggleDemoBusAsync();
            }
        }
        finally
        {
            IsBusy = false;
            IsDemoBusRunning = _workspace.IsDemoBusRunning;
            _isInitializing = true;
            try
            {
                AliasAText = _workspace.AliasA;
                AliasBText = _workspace.AliasB;
            }
            finally
            {
                _isInitializing = false;
            }

            RefreshPorts();
            RefreshPins();
            RefreshActionText();
            OnPropertyChanged(nameof(CanStartMonitoring));
            OnPropertyChanged(nameof(CanToggleMonitoring));
        }
    }

    [RelayCommand]
    public void OpenSettingsDialog() => _settingsWindowService.ShowOrActivate();

    public void Receive(ToggleConnectMessage message) =>
        _dispatcher.Enqueue(() => ToggleMonitoringAsync().Forget());

    partial void OnSelectedPortAItemChanged(BusChannelPortItem? value)
    {
        if (_isInitializing)
        {
            return;
        }

        _workspace.SelectedPortA = value?.Descriptor;
        ValidateSelection();
    }

    partial void OnSelectedPortBItemChanged(BusChannelPortItem? value)
    {
        if (_isInitializing)
        {
            return;
        }

        _workspace.SelectedPortB = value?.Descriptor;
        ValidateSelection();
    }

    partial void OnAliasATextChanged(string value) =>
        HandleAliasChanged(isChannelA: true, value);

    partial void OnAliasBTextChanged(string value) =>
        HandleAliasChanged(isChannelA: false, value);

    private void HandleAliasChanged(bool isChannelA, string value)
    {
        if (_isInitializing || _disposed)
        {
            return;
        }

        if (value.Length > MaxAliasLength)
        {
            value = value[..MaxAliasLength];
            _isInitializing = true;
            try
            {
                if (isChannelA)
                {
                    AliasAText = value;
                }
                else
                {
                    AliasBText = value;
                }
            }
            finally
            {
                _isInitializing = false;
            }
        }

        // An empty alias falls back to the default channel name instead of blocking Start.
        if (string.IsNullOrWhiteSpace(value))
        {
            value = isChannelA ? "CH-A" : "CH-B";
            _isInitializing = true;
            try
            {
                if (isChannelA)
                {
                    AliasAText = value;
                }
                else
                {
                    AliasBText = value;
                }
            }
            finally
            {
                _isInitializing = false;
            }
        }

        if (isChannelA)
        {
            _workspace.AliasA = value;
        }
        else
        {
            _workspace.AliasB = value;
        }

        RefreshPins();
    }

    private void ApplyAliasPreset(bool isChannelA, string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset) || !IsConfigEditable)
        {
            return;
        }

        if (isChannelA)
        {
            AliasAText = preset;
        }
        else
        {
            AliasBText = preset;
        }
    }

    private void ValidateSelection()
    {
        var portA = SelectedPortAItem?.Descriptor.PortName;
        var portB = SelectedPortBItem?.Descriptor.PortName;
        var same = !string.IsNullOrWhiteSpace(portA)
            && !string.IsNullOrWhiteSpace(portB)
            && string.Equals(
                DeviceIdentityParser.NormalizePortName(portA),
                DeviceIdentityParser.NormalizePortName(portB),
                StringComparison.OrdinalIgnoreCase);

        HasPortConflict = same;
        PortConflictError = same ? _localization.GetString("Error_BusMonitorSamePort") : string.Empty;

        OnPropertyChanged(nameof(CanStartMonitoring));
        OnPropertyChanged(nameof(CanToggleMonitoring));
        RefreshMcpBadge();
    }

    private void ApplyPortsList(IReadOnlyList<PortDescriptor> rawPorts)
    {
        // The workspace is authoritative (demo mode and Swap set it directly); fall back to
        // the picker only when the workspace has no selection yet.
        var selectedAName = _workspace.SelectedPortA?.PortName ?? SelectedPortAItem?.Descriptor.PortName;
        var selectedBName = _workspace.SelectedPortB?.PortName ?? SelectedPortBItem?.Descriptor.PortName;

        // Demo descriptors are only pinned into the pickers while a demo bus is running.
        var includeDemoPorts = _workspace.IsDemoBusRunning;
        var combined = new List<PortDescriptor>(rawPorts.Count + 2);
        foreach (var port in rawPorts)
        {
            if (includeDemoPorts || !IsDemoPortName(port.PortName))
            {
                combined.Add(port);
            }
        }

        AddDescriptorIfMissing(combined, _workspace.SelectedPortA, includeDemoPorts);
        AddDescriptorIfMissing(combined, _workspace.SelectedPortB, includeDemoPorts);

        var labels = DeviceIdentityParser.DisambiguateDisplayNames(combined);
        var items = new List<BusChannelPortItem>(combined.Count);
        for (var i = 0; i < combined.Count; i++)
        {
            var item = new BusChannelPortItem { Descriptor = combined[i], PrimaryLabel = labels[i] };
            UpdateLeaseBadge(item);
            items.Add(item);
        }

        PopulateOptions(PortAOptions, items);
        PopulateOptions(PortBOptions, items);

        HasPorts = items.Count > 0;
        EmptyPortPlaceholder = HasPorts
            ? _localization.GetString("ConnectionBar_AllPortsInUsePlaceholder")
            : _localization.GetString("ConnectionBar_PortPicker.PlaceholderText");

        _isInitializing = true;
        try
        {
            SelectedPortAItem = FindInOptions(PortAOptions, selectedAName) ?? FirstSelectable(PortAOptions, null);
            SelectedPortBItem = FindInOptions(PortBOptions, selectedBName)
                ?? FirstSelectable(PortBOptions, SelectedPortAItem?.Descriptor.PortName);
        }
        finally
        {
            _isInitializing = false;
        }

        // Auto-selection bypasses the changed hooks; keep the workspace in sync so Start works.
        _workspace.SelectedPortA = SelectedPortAItem?.Descriptor;
        _workspace.SelectedPortB = SelectedPortBItem?.Descriptor;

        ValidateSelection();
        OnPropertyChanged(nameof(CanStartMonitoring));
        OnPropertyChanged(nameof(CanToggleMonitoring));
    }

    private static void PopulateOptions(
        ObservableCollection<BusChannelPortItem> target,
        IReadOnlyList<BusChannelPortItem> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private static BusChannelPortItem? FindInOptions(
        ObservableCollection<BusChannelPortItem> options,
        string? portName) =>
        string.IsNullOrWhiteSpace(portName)
            ? null
            : options.FirstOrDefault(o => AreSamePort(o.Descriptor.PortName, portName));

    private BusChannelPortItem? FindByName(string? portName) =>
        FindInOptions(PortAOptions, portName) ?? FindInOptions(PortBOptions, portName);

    private static BusChannelPortItem? FirstSelectable(
        ObservableCollection<BusChannelPortItem> options,
        string? excludePortName) =>
        options.FirstOrDefault(o =>
            o.IsSelectable
            && (string.IsNullOrWhiteSpace(excludePortName) || !AreSamePort(o.Descriptor.PortName, excludePortName)));

    private static void AddDescriptorIfMissing(
        List<PortDescriptor> combined,
        PortDescriptor? descriptor,
        bool includeDemoPorts)
    {
        if (descriptor is null)
        {
            return;
        }

        if (!includeDemoPorts && IsDemoPortName(descriptor.PortName))
        {
            return;
        }

        if (!combined.Any(p => AreSamePort(p.PortName, descriptor.PortName)))
        {
            combined.Add(descriptor);
        }
    }

    private static bool IsDemoPortName(string? portName) =>
        string.Equals(portName, DemoBusPorts.ChannelA, StringComparison.OrdinalIgnoreCase)
        || string.Equals(portName, DemoBusPorts.ChannelB, StringComparison.OrdinalIgnoreCase);

    private void UpdateLeaseBadge(BusChannelPortItem item)
    {
        var owner = _leaseRegistry.TryGetOwner(item.Descriptor.PortName);
        if (owner is { } lease && lease.OwnerTabId != _workspace.TabId)
        {
            var ownerTitle = string.IsNullOrWhiteSpace(lease.OwnerTabTitle)
                ? _localization.GetString("Tab_NewSessionTitle")
                : lease.OwnerTabTitle;
            item.IsLeasedByOtherTab = true;
            item.LeaseBadgeText = _localization.Format("ConnectionBar_PortInUseBadgeFormat", ownerTitle);
        }
        else
        {
            item.IsLeasedByOtherTab = false;
            item.LeaseBadgeText = string.Empty;
        }
    }

    private void RefreshPortLeaseBadges()
    {
        // PortAOptions and PortBOptions share the same item instances.
        foreach (var item in PortAOptions)
        {
            UpdateLeaseBadge(item);
        }

        ValidateSelection();
    }

    private void RefreshActionText()
    {
        PrimaryActionLabel = _localization.GetString(
            IsActive ? "BusMonitorBar_StopAction" : "BusMonitorBar_StartAction");
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsConfigEditable));
        OnPropertyChanged(nameof(CanSwapChannels));
    }

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e) =>
        _dispatcher.Enqueue(() => ApplyPortsList(e.CurrentPorts));

    private void OnLeaseRegistryChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshPortLeaseBadges);

    private void OnMonitorStateChanged(object? sender, BusMonitorStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            MonitorState = e.NewState;
            IsDemoBusRunning = _workspace.IsDemoBusRunning;
            RefreshActionText();
            OnPropertyChanged(nameof(CanStartMonitoring));
            OnPropertyChanged(nameof(CanToggleMonitoring));
        });

    private void OnPinsChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshPins);

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            EmptyPortPlaceholder = HasPorts
                ? _localization.GetString("ConnectionBar_AllPortsInUsePlaceholder")
                : _localization.GetString("ConnectionBar_PortPicker.PlaceholderText");
            ValidateSelection();
            RefreshConfigSummary();
            RefreshPins();
            RefreshActionText();
            RefreshMcpBadge();
        });

    [RelayCommand]
    public void ToggleModbusDecoder() =>
        _messenger.Send(new ToggleBusModbusDecoderMessage());

    public void Receive(BusModbusDecoderStateChangedMessage message) =>
        _dispatcher.Enqueue(() => IsModbusDecoderOpen = message.IsOpen);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _discovery.PortsChanged -= OnPortsChanged;
        _leaseRegistry.Changed -= OnLeaseRegistryChanged;
        _workspace.MonitorSession.StateChanged -= OnMonitorStateChanged;
        _workspace.MonitorSession.PinsChanged -= OnPinsChanged;
        _workspace.CenterLayoutChanged -= OnWorkspaceCenterLayoutChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _workspace.McpStateChanged -= OnMcpStateChanged;
        _mcpSettingsStore.Changed -= OnMcpSettingsChanged;
        _mcpHostManager.StatusChanged -= OnMcpHostStatusChanged;
        _messenger.UnregisterAll(this);
    }

    private static bool AreSamePort(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(
            DeviceIdentityParser.NormalizePortName(left),
            DeviceIdentityParser.NormalizePortName(right),
            StringComparison.OrdinalIgnoreCase);
    }
}
