using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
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

    /// <summary>Minimal modern-era MCP discovery request used to prove the endpoint is ours.</summary>
    private const string DiscoverRequestBody =
        """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""";

    private const int HttpPortDebounceMs = 250;

    private readonly IMcpSettingsStore _settingsStore;
    private readonly McpHostManager _hostManager;
    private readonly McpAuditLog _auditLog;
    private readonly IStoragePaths _storagePaths;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly ITabShellCoordinator _tabCoordinator;
    private readonly SemaphoreSlim _persistGate = new(1, 1);

    private CancellationTokenSource? _httpPortDebounceCts;
    private bool _isSyncing;
    private bool _isViewActive;
    private bool _disposed;
    private string? _tokenPersistenceError;
    private string? _persistenceError;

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
    public partial bool EnableHttpTransport { get; set; }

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
        ITabShellCoordinator tabCoordinator)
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

        RefreshFromModel(preserveInvalidHttpPort: false);
        RefreshAuditEntries();
    }

    /// <summary>
    /// Attaches live subscriptions and resets transient UI state (token reveal &amp; test diagnostics)
    /// when the Settings window opens (Audit H1).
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
        }

        IsTokenRevealed = false;
        TestEndpointResultText = string.Empty;
        IsTestEndpointResultError = false;
        _persistenceError = null;
        RefreshFromModel(preserveInvalidHttpPort: false);
        RefreshAuditEntries();
    }

    /// <summary>
    /// Detaches live subscriptions and hides any revealed bearer token when the Settings window closes,
    /// avoiding background UI-thread work and visual-tree retention across open/close cycles.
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
        }

        IsTokenRevealed = false;
        TestEndpointResultText = string.Empty;
        IsTestEndpointResultError = false;
    }

    public ObservableCollection<McpAuditEntryItem> AuditEntries { get; }

    public bool IsPerTabScope => Scope == McpAccessScope.PerTab;

    public bool IsAllPortsScope => Scope == McpAccessScope.AllPorts;

    public bool IsFullOutputMode => OutputMode == McpOutputMode.Full;

    public bool IsConciseOutputMode => OutputMode == McpOutputMode.ConciseText;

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

    public string? CopyBearerToken() => _settingsStore.GetBearerToken();

    [RelayCommand]
    public void SelectPerTabScope() => Scope = McpAccessScope.PerTab;

    [RelayCommand]
    public void SelectAllPortsScope() => Scope = McpAccessScope.AllPorts;

    [RelayCommand]
    public void SelectFullOutput() => OutputMode = McpOutputMode.Full;

    [RelayCommand]
    public void SelectConciseOutput() => OutputMode = McpOutputMode.ConciseText;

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
            RefreshTemplates();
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

    [RelayCommand]
    public void RefreshAuditEntries()
    {
        var recent = _auditLog.GetRecent(MaxAuditEntries);
        AuditEntries.Clear();
        foreach (var entry in recent)
        {
            AuditEntries.Add(new McpAuditEntryItem
            {
                TimestampText = entry.Timestamp.ToLocalTime()
                    .ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{entry.Transport} · {entry.OperationName} · {(entry.Succeeded ? "OK" : entry.ErrorCode)} · {entry.ElapsedMs} ms"),
            });
        }

        HasAuditEntries = AuditEntries.Count > 0;
    }

    [RelayCommand]
    public async Task TestLocalEndpointAsync()
    {
        if (IsTestEndpointRunning)
        {
            return;
        }

        IsTestEndpointRunning = true;
        TestEndpointResultText = string.Empty;
        IsTestEndpointResultError = false;
        try
        {
            var pipeName = McpPipeName.ComputePipeName(
                Process.GetCurrentProcess().SessionId,
                _storagePaths.IsPortableMode,
                _storagePaths.DataDirectory);

            var pipeReachable = await ProbePipeAsync(pipeName).ConfigureAwait(true);
            var status = _hostManager.Status;
            string httpState;
            var httpReachable = true;

            if (status.HttpRunning && status.HttpPort is int port)
            {
                httpReachable = await ProbeHttpAsync(port, _settingsStore.GetBearerToken()).ConfigureAwait(true);
                httpState = _localization.GetString(
                    httpReachable ? "McpSettings_TestResultOk" : "McpSettings_TestResultUnavailable");
            }
            else
            {
                // HTTP is an explicit opt-in: when the user enabled it but the host is not bound,
                // the test must fail rather than silently report a partial success.
                httpReachable = !_settingsStore.Current.EnableHttpTransport;
                httpState = _localization.GetString("McpSettings_TestResultNotRunning");
            }

            TestEndpointResultText = _localization.Format(
                "McpSettings_TestResultFormat",
                _localization.GetString(pipeReachable ? "McpSettings_TestResultOk" : "McpSettings_TestResultUnavailable"),
                httpState);
            var expectPipe = _settingsStore.Current.IsEnabled;
            IsTestEndpointResultError = (expectPipe && !pipeReachable) || !httpReachable;
        }
        finally
        {
            IsTestEndpointRunning = false;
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

    partial void OnEnableHttpTransportChanged(bool value) =>
        PersistIfUserChange(s => s with { EnableHttpTransport = value });

    partial void OnIsTokenRevealedChanged(bool value)
    {
        TokenRevealButtonText = _localization.GetString(
            value ? "McpSettings_TokenHide" : "McpSettings_TokenReveal");
        RefreshTokenDisplay();
        RefreshTemplates();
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
        RefreshTemplates();

        var cts = new CancellationTokenSource();
        _httpPortDebounceCts = cts;
        DebouncedPersistHttpPortAsync(port.Value, cts).Forget();
    }

    public bool HasHttpPortError => !string.IsNullOrEmpty(HttpPortError);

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

    private void RefreshFromModel(bool preserveInvalidHttpPort = true)
    {
        var keepPortEdit = preserveInvalidHttpPort && HasHttpPortError;
        _isSyncing = true;
        try
        {
            var settings = _settingsStore.Current;
            IsEnabled = settings.IsEnabled;
            AllowRead = settings.AllowRead;
            AllowWrite = settings.AllowWrite;
            AllowHardwareControl = settings.AllowHardwareControl;
            AllowCapture = settings.AllowCapture;
            Scope = settings.Scope;
            AutoLaunchGui = settings.AutoLaunchGui;
            AutoLaunchGuiMinimized = settings.AutoLaunchGuiMinimized;
            OutputMode = settings.OutputMode;
            EnableHttpTransport = settings.EnableHttpTransport;
            if (!keepPortEdit)
            {
                HttpPort = settings.HttpPort;
                HttpPortError = string.Empty;
            }
        }
        finally
        {
            _isSyncing = false;
        }

        OnPropertyChanged(nameof(HasHttpPortError));
        RefreshTokenDisplay();
        RefreshTemplates();
        RefreshStatus();
    }

    private void RefreshTokenDisplay()
    {
        var token = _settingsStore.GetBearerToken();
        if (string.IsNullOrEmpty(token))
        {
            TokenDisplayText = _localization.GetString("McpSettings_TokenNone");
        }
        else if (IsTokenRevealed)
        {
            TokenDisplayText = token;
        }
        else
        {
            TokenDisplayText = McpConfigTemplateBuilder.MaskToken(token);
        }

        OnPropertyChanged(nameof(HasBearerToken));
        HasTokenDecryptWarning = _settingsStore.LastTokenDecryptFailed;
        TokenRevealButtonText = _localization.GetString(
            IsTokenRevealed ? "McpSettings_TokenHide" : "McpSettings_TokenReveal");
    }

    private void RefreshTemplates()
    {
        var isPackaged = WindowsPackageIdentity.Current.IsPackaged;
        var hasMcpAlias = isPackaged
            && WindowsPackageIdentity.TryResolveExistingAppExecutionAliasPath(
                WindowsPackageIdentity.McpExecutionAliasName) is not null;
        var stdioCommand = ResolveStdioCommand(isPackaged, AppContext.BaseDirectory, hasMcpAlias);
        var wsl2ExePath = ResolveWsl2ExecutablePath(
            isPackaged,
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            hasMcpAlias);

        ClaudeCodeTemplate = McpConfigTemplateBuilder.BuildClaudeCodeCommand(stdioCommand);
        CursorTemplate = McpConfigTemplateBuilder.BuildCursorConfig(stdioCommand);
        VsCodeTemplate = McpConfigTemplateBuilder.BuildVsCodeConfig(stdioCommand);
        GenericStdioTemplate = McpConfigTemplateBuilder.BuildGenericStdioConfig(stdioCommand);
        Wsl2Template = McpConfigTemplateBuilder.BuildWsl2Config(wsl2ExePath);

        var port = ResolveValidHttpPort(HttpPort) ?? _settingsStore.Current.HttpPort;
        var token = _settingsStore.GetBearerToken();
        HttpTemplate = McpConfigTemplateBuilder.BuildHttpConfig(
            port,
            IsTokenRevealed ? token : McpConfigTemplateBuilder.MaskToken(token));
        SshTunnelCommand = McpConfigTemplateBuilder.BuildSshReverseTunnelCommand(port);
    }

    /// <summary>
    /// Renders the HTTP template with the real bearer token for clipboard use only; the on-screen
    /// template stays masked while <see cref="IsTokenRevealed"/> is false.
    /// </summary>
    public string GetCopyableHttpTemplate()
    {
        var port = ResolveValidHttpPort(HttpPort) ?? _settingsStore.Current.HttpPort;
        return McpConfigTemplateBuilder.BuildHttpConfig(port, _settingsStore.GetBearerToken());
    }

    private void RefreshStatus()
    {
        var status = _hostManager.Status;
        IsEmergencyPaused = status.IsEmergencyPaused;
        ShowSquatWarning = status.PipeRole == McpPipeHostRole.PipeConflictSquatted;

        HostRoleText = _localization.GetString(status.HostRole switch
        {
            "primary" => "McpSettings_HostRolePrimary",
            "secondary" => "McpSettings_HostRoleSecondary",
            "pipe_conflict" => "McpSettings_HostRolePipeConflict",
            "disabled" => "McpSettings_HostRoleDisabled",
            _ => "McpSettings_HostRoleStopped",
        });

        PipeStatusText = _localization.GetString(status.PipeRole switch
        {
            McpPipeHostRole.Primary => "McpSettings_PipePrimary",
            McpPipeHostRole.Secondary => "McpSettings_PipeSecondary",
            McpPipeHostRole.PipeConflictSquatted => "McpSettings_PipeConflict",
            _ => "McpSettings_PipeStopped",
        });

        HttpStatusText = status.HttpRunning && status.HttpPort is int port
            ? _localization.Format("McpSettings_HttpRunningFormat", port)
            : _localization.GetString("McpSettings_HttpStopped");

        var error = status.LastError ?? _tokenPersistenceError ?? _persistenceError;
        HasStatusError = !string.IsNullOrWhiteSpace(error);
        StatusErrorText = error ?? string.Empty;

        OnPropertyChanged(nameof(HasBearerToken));
    }

    private static async Task<bool> ProbePipeAsync(string pipeName)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(PipeProbeTimeoutMs).ConfigureAwait(true);
            return client.IsConnected;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<bool> ProbeHttpAsync(int port, string? bearerToken)
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(HttpProbeTimeoutMs),
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, McpConfigTemplateBuilder.BuildHttpUrl(port))
            {
                Content = new StringContent(DiscoverRequestBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2026-07-28");
            request.Headers.TryAddWithoutValidation("Mcp-Method", "server/discover");
            request.Headers.Accept.Clear();
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (!string.IsNullOrEmpty(bearerToken))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            }

            using var response = await client.SendAsync(request).ConfigureAwait(true);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return false;
            }

            // The SDK may answer with JSON or a data: event-stream frame; either way the discovery
            // payload must identify this server, so a foreign process on the port is not accepted.
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            return body.Contains(McpCatalog.ServerName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }
    }

    private static int? ResolveValidHttpPort(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return null;
        }

        var port = (int)Math.Round(value);
        return port is >= MinHttpPort and <= MaxHttpPort ? port : null;
    }

    private void OnSettingsChanged(object? sender, McpSettings settings) =>
        _dispatcher.Enqueue(() => RefreshFromModel(preserveInvalidHttpPort: true));

    private void OnHostStatusChanged(object? sender, McpRuntimeStatus status) =>
        _dispatcher.Enqueue(RefreshStatus);

    private void OnAuditLogChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshAuditEntries);

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            if (HasHttpPortError)
            {
                HttpPortError = _localization.GetString("McpSettings_HttpPortInvalid");
            }

            RefreshTokenDisplay();
            RefreshStatus();
        });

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
    }
}
