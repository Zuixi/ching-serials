using System.Collections.ObjectModel;
using System.Diagnostics;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.Settings;

/// <summary>Flattened, redacted audit row for the Settings list (never contains payloads or tokens).</summary>
public sealed class McpAuditEntryItem
{
    public required string TimestampText { get; init; }

    public required string Summary { get; init; }
}

/// <summary>
/// Settings -&gt; AI / MCP surface. Owns all <c>mcp.json</c> mutations through
/// <see cref="IMcpSettingsStore.UpdateAsync"/> and mirrors <see cref="McpHostManager.Status"/> plus the
/// redacted <see cref="McpAuditLog"/>. Registered as a root singleton alongside the Settings window.
/// </summary>
public sealed partial class AiMcpSettingsViewModel : ObservableObject, IDisposable
{
    private const int MaxAuditEntries = 50;
    private const int MinHttpPort = 1024;
    private const int MaxHttpPort = 65_535;
    private const int PipeProbeTimeoutMs = 750;
    private const int HttpProbeTimeoutMs = 1_500;
    private const int HttpPortDebounceMs = 250;

    /// <summary>Minimal modern-era MCP discovery request used to prove the endpoint is ours.</summary>
    private const string DiscoverRequestBody =
        """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""";

    private readonly IMcpSettingsStore _settingsStore;
    private readonly McpHostManager _hostManager;
    private readonly McpAuditLog _auditLog;
    private readonly IStoragePaths _storagePaths;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly ITabShellCoordinator _tabCoordinator;
    private readonly ILanAddressProvider _lanAddressProvider;
    private readonly bool _ownsLanAddressProvider;
    private readonly SemaphoreSlim _persistGate = new(1, 1);

    private CancellationTokenSource? _httpPortDebounceCts;
    private bool _isSyncing;
    private bool _deferredSettingsRefresh;
    private bool _isViewActive;
    private bool _disposed;
    private string? _tokenPersistenceError;
    private string? _persistenceError;
    private (bool PipeReachable, string HttpStateKey)? _lastTestResult;

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool AllowRead { get; set; }

    [ObservableProperty]
    public partial bool AllowWrite { get; set; }

    [ObservableProperty]
    public partial bool AllowHardwareControl { get; set; }

    [ObservableProperty]
    public partial bool AllowCapture { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPerTabScope))]
    [NotifyPropertyChangedFor(nameof(IsAllPortsScope))]
    public partial McpAccessScope Scope { get; set; }

    [ObservableProperty]
    public partial bool AutoLaunchGui { get; set; }

    [ObservableProperty]
    public partial bool AutoLaunchGuiMinimized { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullOutputMode))]
    [NotifyPropertyChangedFor(nameof(IsConciseOutputMode))]
    public partial McpOutputMode OutputMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHttpDetailsVisible))]
    [NotifyPropertyChangedFor(nameof(IsLanHttpActive))]
    public partial bool EnableHttpTransport { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHttpDetailsVisible))]
    [NotifyPropertyChangedFor(nameof(IsLanHttpActive))]
    public partial bool IsConfirmingLanExposure { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoopbackBindMode))]
    [NotifyPropertyChangedFor(nameof(IsLanBindMode))]
    [NotifyPropertyChangedFor(nameof(IsLanHttpActive))]
    public partial McpHttpBindMode HttpBindMode { get; set; }

    [ObservableProperty]
    public partial bool IsLanHttpRunning { get; set; }

    [ObservableProperty]
    public partial double HttpPort { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHttpPortError))]
    public partial string HttpPortError { get; set; }

    [ObservableProperty]
    public partial bool IsTokenRevealed { get; set; }

    [ObservableProperty]
    public partial string TokenDisplayText { get; set; }

    [ObservableProperty]
    public partial string TokenRevealButtonText { get; set; }

    [ObservableProperty]
    public partial bool HasTokenDecryptWarning { get; set; }

    [ObservableProperty]
    public partial bool HasAuditEntries { get; set; }

    [ObservableProperty]
    public partial string ClaudeCodeTemplate { get; set; }

    [ObservableProperty]
    public partial string CursorTemplate { get; set; }

    [ObservableProperty]
    public partial string VsCodeTemplate { get; set; }

    [ObservableProperty]
    public partial string GenericStdioTemplate { get; set; }

    [ObservableProperty]
    public partial string Wsl2Template { get; set; }

    [ObservableProperty]
    public partial string HttpTemplate { get; set; }

    [ObservableProperty]
    public partial string SshTunnelCommand { get; set; }

    [ObservableProperty]
    public partial string HostRoleText { get; set; }

    [ObservableProperty]
    public partial string PipeStatusText { get; set; }

    [ObservableProperty]
    public partial string HttpStatusText { get; set; }

    [ObservableProperty]
    public partial bool ShowSquatWarning { get; set; }

    [ObservableProperty]
    public partial bool IsEmergencyPaused { get; set; }

    [ObservableProperty]
    public partial string StatusErrorText { get; set; }

    [ObservableProperty]
    public partial bool HasStatusError { get; set; }

    [ObservableProperty]
    public partial bool IsTestEndpointRunning { get; set; }

    [ObservableProperty]
    public partial string TestEndpointResultText { get; set; }

    [ObservableProperty]
    public partial bool IsTestEndpointResultError { get; set; }

    public AiMcpSettingsViewModel(
        IMcpSettingsStore settingsStore,
        McpHostManager hostManager,
        McpAuditLog auditLog,
        IStoragePaths storagePaths,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        ITabShellCoordinator tabCoordinator,
        ILanAddressProvider? lanAddressProvider = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(hostManager);
        ArgumentNullException.ThrowIfNull(auditLog);
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(tabCoordinator);

        _settingsStore = settingsStore;
        _hostManager = hostManager;
        _auditLog = auditLog;
        _storagePaths = storagePaths;
        _localization = localization;
        _dispatcher = dispatcher;
        _tabCoordinator = tabCoordinator;
        _ownsLanAddressProvider = lanAddressProvider is null;
        _lanAddressProvider = lanAddressProvider ?? new SystemLanAddressProvider();

        AuditEntries = new ObservableCollection<McpAuditEntryItem>();

        HttpPortError = string.Empty;
        TokenDisplayText = string.Empty;
        TokenRevealButtonText = string.Empty;
        ClaudeCodeTemplate = string.Empty;
        CursorTemplate = string.Empty;
        VsCodeTemplate = string.Empty;
        GenericStdioTemplate = string.Empty;
        Wsl2Template = string.Empty;
        HttpTemplate = string.Empty;
        SshTunnelCommand = string.Empty;
        HostRoleText = string.Empty;
        PipeStatusText = string.Empty;
        HttpStatusText = string.Empty;
        StatusErrorText = string.Empty;
        TestEndpointResultText = string.Empty;

        RefreshStaticTemplates();
        RefreshFromModel(preserveInvalidHttpPort: false);
        RefreshAuditEntries();
    }

    /// <summary>
    /// Confirmation callback invoked before enabling <see cref="McpHttpBindMode.Lan"/> or re-enabling
    /// HTTP while <see cref="McpHttpBindMode.Lan"/> is persisted. Wired by <see cref="AiMcpSettingsView"/>
    /// to present a gated <c>ContentDialog</c>; fails closed when unset (ADR-0018).
    /// </summary>
    public Func<Task<bool>>? ConfirmLanExposureAsync { get; set; }

    public ObservableCollection<McpAuditEntryItem> AuditEntries { get; }

    public bool IsPerTabScope => Scope == McpAccessScope.PerTab;

    public bool IsAllPortsScope => Scope == McpAccessScope.AllPorts;

    public bool IsFullOutputMode => OutputMode == McpOutputMode.Full;

    public bool IsConciseOutputMode => OutputMode == McpOutputMode.ConciseText;

    public bool IsLoopbackBindMode => HttpBindMode == McpHttpBindMode.Loopback;

    public bool IsLanBindMode => HttpBindMode == McpHttpBindMode.Lan;

    public bool IsHttpDetailsVisible => EnableHttpTransport && !IsConfirmingLanExposure;

    public bool IsLanHttpActive => EnableHttpTransport && !IsConfirmingLanExposure && HttpBindMode == McpHttpBindMode.Lan;

    public bool HasHttpPortError => !string.IsNullOrEmpty(HttpPortError);

    public bool HasBearerToken => !string.IsNullOrEmpty(_settingsStore.GetBearerToken());

    public static string ExePath => ResolveStdioCommand(
        WindowsPackageIdentity.Current.IsPackaged,
        AppContext.BaseDirectory,
        hasMcpExecutionAlias: WindowsPackageIdentity.TryResolveExistingAppExecutionAliasPath(
            WindowsPackageIdentity.McpExecutionAliasName) is not null);

    internal static string ResolveStdioCommand(
        bool isPackaged,
        string baseDirectory,
        bool hasMcpExecutionAlias = true) =>
        isPackaged && hasMcpExecutionAlias
            ? WindowsPackageIdentity.McpExecutionAliasName
            : Path.Combine(baseDirectory, WindowsPackageIdentity.McpExecutionAliasName);

    internal static string ResolveWsl2ExecutablePath(
        bool isPackaged,
        string baseDirectory,
        string localAppDataDirectory,
        bool hasMcpExecutionAlias = true) =>
        isPackaged && hasMcpExecutionAlias
            ? WindowsPackageIdentity.BuildUserAppExecutionAliasPath(
                WindowsPackageIdentity.McpExecutionAliasName,
                localAppDataDirectory)
            : Path.Combine(baseDirectory, WindowsPackageIdentity.McpExecutionAliasName);

    /// <summary>
    /// Attaches live subscriptions, refreshes cached static stdio templates, and resets transient UI
    /// state (token reveal, abandoned confirmation flag, test diagnostics) when Settings opens.
    /// </summary>
    public void OnViewOpened()
    {
        if (_disposed)
        {
            return;
        }

        if (!_isViewActive)
        {
            _isViewActive = true;
            _settingsStore.Changed += OnSettingsChanged;
            _hostManager.StatusChanged += OnHostStatusChanged;
            _auditLog.Changed += OnAuditLogChanged;
            _localization.LanguageChanged += OnLanguageChanged;
            _lanAddressProvider.LanHostChanged += OnLanHostChanged;
        }

        IsConfirmingLanExposure = false;
        _deferredSettingsRefresh = false;
        IsTokenRevealed = false;
        TestEndpointResultText = string.Empty;
        IsTestEndpointResultError = false;
        _lastTestResult = null;
        _persistenceError = null;
        RefreshStaticTemplates();
        RefreshFromModel(preserveInvalidHttpPort: false);
        RefreshAuditEntries();
        UpdateLanMonitoring();

        if (IsLanHttpActive)
        {
            _lanAddressProvider.RequestRefresh();
        }
    }

    /// <summary>
    /// Detaches live subscriptions, stops OS network monitoring, and hides any revealed bearer token
    /// when the Settings window closes so closed windows incur zero background overhead.
    /// </summary>
    public void OnViewClosed()
    {
        if (_isViewActive)
        {
            _isViewActive = false;
            _settingsStore.Changed -= OnSettingsChanged;
            _hostManager.StatusChanged -= OnHostStatusChanged;
            _auditLog.Changed -= OnAuditLogChanged;
            _localization.LanguageChanged -= OnLanguageChanged;
            _lanAddressProvider.LanHostChanged -= OnLanHostChanged;
        }

        _lanAddressProvider.StopMonitoring();
        IsConfirmingLanExposure = false;
        _deferredSettingsRefresh = false;
        IsTokenRevealed = false;
        TestEndpointResultText = string.Empty;
        IsTestEndpointResultError = false;
        _lastTestResult = null;
    }

    public string? CopyBearerToken() => _settingsStore.GetBearerToken();

    internal string GetLocalizedString(string key) => _localization.GetString(key);

    [RelayCommand]
    public void SelectPerTabScope() => Scope = McpAccessScope.PerTab;

    [RelayCommand]
    public void SelectAllPortsScope() => Scope = McpAccessScope.AllPorts;

    [RelayCommand]
    public void SelectFullOutput() => OutputMode = McpOutputMode.Full;

    [RelayCommand]
    public void SelectConciseOutput() => OutputMode = McpOutputMode.ConciseText;

    [RelayCommand]
    public void SelectLoopbackBindMode() => HttpBindMode = McpHttpBindMode.Loopback;

    [RelayCommand]
    public async Task SelectLanBindModeAsync()
    {
        if (HttpBindMode == McpHttpBindMode.Lan || IsConfirmingLanExposure)
        {
            return;
        }

        // Pre-warm LAN host off-thread while the user reads the confirmation dialog so the template
        // rarely flashes <lan-ip> after approval.
        _lanAddressProvider.RequestRefresh();

        var approved = await RequestLanConfirmationAsync().ConfigureAwait(true);
        if (!approved)
        {
            _deferredSettingsRefresh = false;
            RefreshFromModel(preserveInvalidHttpPort: true);
            OnPropertyChanged(nameof(IsLoopbackBindMode));
            OnPropertyChanged(nameof(IsLanBindMode));
            return;
        }

        _isSyncing = true;
        try
        {
            HttpBindMode = McpHttpBindMode.Lan;
        }
        finally
        {
            _isSyncing = false;
        }

        UpdateLanMonitoring();
        RefreshHttpTemplates();
        await PersistAsync(static s => s with { HttpBindMode = McpHttpBindMode.Lan }).ConfigureAwait(true);
        FlushDeferredSettingsRefresh();
    }

    [RelayCommand]
    public void ToggleTokenReveal() => IsTokenRevealed = !IsTokenRevealed;

    [RelayCommand]
    public async Task RegenerateBearerTokenAsync()
    {
        try
        {
            await _settingsStore.RegenerateBearerTokenAsync();
            _tokenPersistenceError = null;
            RefreshTokenDisplay();
            RefreshHttpTemplates();
            RefreshStatus();
            TriggerSavedFeedback();
        }
        catch (StorageException ex)
        {
            _tokenPersistenceError = FormatStorageError(ex);
            RefreshStatus();
            SurfaceStorageError(ex);
        }
    }

    partial void OnIsEnabledChanged(bool value) => PersistIfUserChange(s => s with { IsEnabled = value });

    partial void OnAllowReadChanged(bool value) => PersistIfUserChange(s => s with { AllowRead = value });

    partial void OnAllowWriteChanged(bool value) => PersistIfUserChange(s => s with { AllowWrite = value });

    partial void OnAllowHardwareControlChanged(bool value) =>
        PersistIfUserChange(s => s with { AllowHardwareControl = value });

    partial void OnAllowCaptureChanged(bool value) => PersistIfUserChange(s => s with { AllowCapture = value });

    partial void OnScopeChanged(McpAccessScope value) =>
        PersistIfUserChange(s => s with { Scope = value });

    partial void OnAutoLaunchGuiChanged(bool value) =>
        PersistIfUserChange(s => s with { AutoLaunchGui = value });

    partial void OnAutoLaunchGuiMinimizedChanged(bool value) =>
        PersistIfUserChange(s => s with { AutoLaunchGuiMinimized = value });

    partial void OnOutputModeChanged(McpOutputMode value) =>
        PersistIfUserChange(s => s with { OutputMode = value });

    partial void OnEnableHttpTransportChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        if (value && HttpBindMode == McpHttpBindMode.Lan)
        {
            ConfirmAndPersistEnableHttpInLanModeAsync().Forget();
            return;
        }

        if (!value && HttpBindMode == McpHttpBindMode.Lan)
        {
            // De-escalate back to Loopback when disabling HTTP so the user never gets stuck with
            // a hidden persisted LAN mode that would force re-exposing 0.0.0.0 just to switch back.
            _isSyncing = true;
            try
            {
                HttpBindMode = McpHttpBindMode.Loopback;
            }
            finally
            {
                _isSyncing = false;
            }

            UpdateLanMonitoring();
            RefreshHttpTemplates();
            PersistAsync(static s => s with
            {
                EnableHttpTransport = false,
                HttpBindMode = McpHttpBindMode.Loopback,
            }).Forget();
            return;
        }

        UpdateLanMonitoring();
        RefreshHttpTemplates();
        PersistAsync(s => s with { EnableHttpTransport = value }).Forget();
    }

    private async Task ConfirmAndPersistEnableHttpInLanModeAsync()
    {
        if (IsConfirmingLanExposure)
        {
            RefreshFromModel(preserveInvalidHttpPort: true);
            return;
        }

        _lanAddressProvider.RequestRefresh();
        try
        {
            var approved = await RequestLanConfirmationAsync().ConfigureAwait(true);
            if (!approved)
            {
                _deferredSettingsRefresh = false;
                RefreshFromModel(preserveInvalidHttpPort: true);
                return;
            }

            UpdateLanMonitoring();
            RefreshHttpTemplates();
            await PersistAsync(static s => s with { EnableHttpTransport = true }).ConfigureAwait(true);
            FlushDeferredSettingsRefresh();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[AiMcpSettings] Failed confirming LAN HTTP enable: {ex}");
            _deferredSettingsRefresh = false;
            RefreshFromModel(preserveInvalidHttpPort: true);
        }
    }

    private async Task<bool> RequestLanConfirmationAsync()
    {
        var confirm = ConfirmLanExposureAsync;
        if (confirm is null)
        {
            // Fail closed when no confirmation UI is wired.
            return false;
        }

        IsConfirmingLanExposure = true;
        try
        {
            return await confirm().ConfigureAwait(true);
        }
        finally
        {
            IsConfirmingLanExposure = false;
        }
    }

    private void FlushDeferredSettingsRefresh()
    {
        if (!_deferredSettingsRefresh)
        {
            return;
        }

        _deferredSettingsRefresh = false;
        RefreshFromModel(preserveInvalidHttpPort: true);
    }

    private void UpdateLanMonitoring()
    {
        if (_isViewActive && IsLanHttpActive)
        {
            _lanAddressProvider.StartMonitoring();
        }
        else
        {
            _lanAddressProvider.StopMonitoring();
        }
    }

    partial void OnHttpBindModeChanged(McpHttpBindMode value)
    {
        if (_isSyncing)
        {
            return;
        }

        UpdateLanMonitoring();
        if (IsLanHttpActive)
        {
            _lanAddressProvider.RequestRefresh();
        }

        RefreshHttpTemplates();
        PersistAsync(s => s with { HttpBindMode = value }).Forget();
    }

    partial void OnIsTokenRevealedChanged(bool value)
    {
        TokenRevealButtonText = _localization.GetString(
            value ? "McpSettings_TokenHide" : "McpSettings_TokenReveal");
        RefreshTokenDisplay();
        RefreshHttpTemplates();
    }

    partial void OnHttpPortChanged(double value)
    {
        if (_isSyncing)
        {
            return;
        }

        CancelPendingHttpPortDebounce();
        var port = ResolveValidHttpPort(value);
        if (port is null)
        {
            HttpPortError = _localization.GetString("McpSettings_HttpPortInvalid");
            return;
        }

        HttpPortError = string.Empty;
        RefreshHttpTemplates();

        var cts = new CancellationTokenSource();
        _httpPortDebounceCts = cts;
        DebouncedPersistHttpPortAsync(port.Value, cts).Forget();
    }

    private void PersistIfUserChange(Func<McpSettings, McpSettings> update)
    {
        if (_isSyncing)
        {
            return;
        }

        PersistAsync(update).Forget();
    }

    private async Task DebouncedPersistHttpPortAsync(int port, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(HttpPortDebounceMs, cts.Token).ConfigureAwait(true);
            await PersistAsync(s => s with { HttpPort = port }).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer port edit or disposal.
        }
        finally
        {
            if (ReferenceEquals(_httpPortDebounceCts, cts))
            {
                _httpPortDebounceCts = null;
            }

            cts.Dispose();
        }
    }

    private void CancelPendingHttpPortDebounce()
    {
        var previous = _httpPortDebounceCts;
        _httpPortDebounceCts = null;
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by the debounced task's finally block.
            }
        }
    }

    private async Task PersistAsync(Func<McpSettings, McpSettings> update)
    {
        await _persistGate.WaitAsync().ConfigureAwait(true);
        try
        {
            await _settingsStore.UpdateAsync(update).ConfigureAwait(true);
            if (_persistenceError is not null)
            {
                _persistenceError = null;
                RefreshStatus();
            }
        }
        catch (StorageException ex)
        {
            _persistenceError = FormatStorageError(ex);
            RefreshFromModel(preserveInvalidHttpPort: false);
            SurfaceStorageError(ex);
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private void TriggerSavedFeedback()
    {
        _tabCoordinator.ActiveTabMessenger?.Send(new ShowBannerMessage(
            _localization.GetString("Banner_InfoTitle"),
            _localization.GetString("Settings_SavedBadge"),
            InfoBarSeverity.Success));
    }

    private void SurfaceStorageError(StorageException ex)
    {
        var detail = ErrorMessageMapper.FormatStorageError(
            _localization,
            ex.Kind,
            ex.Message,
            ex.FilePath);
        _tabCoordinator.ActiveTabMessenger?.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            detail,
            InfoBarSeverity.Error));
    }

    private string FormatStorageError(StorageException ex) =>
        ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingHttpPortDebounce();
        OnViewClosed();
        if (_ownsLanAddressProvider)
        {
            _lanAddressProvider.Dispose();
        }
    }
}
