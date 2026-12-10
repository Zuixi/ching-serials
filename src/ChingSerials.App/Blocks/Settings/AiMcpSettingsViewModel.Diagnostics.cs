using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ChingSerials.App.Mcp;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class AiMcpSettingsViewModel
{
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
        _lastTestResult = null;
        try
        {
            var pipeName = McpPipeName.ComputePipeName(
                Process.GetCurrentProcess().SessionId,
                _storagePaths.IsPortableMode,
                _storagePaths.DataDirectory);

            var pipeReachable = await ProbePipeAsync(pipeName).ConfigureAwait(true);
            var status = _hostManager.Status;
            string httpStateKey;
            bool httpReachable;

            if (status.HttpRunning && status.HttpPort is int port)
            {
                httpReachable = await ProbeHttpAsync(port, _settingsStore.GetBearerToken()).ConfigureAwait(true);
                httpStateKey = httpReachable
                    ? "McpSettings_TestResultOk"
                    : "McpSettings_TestResultUnavailable";
            }
            else
            {
                // HTTP is an explicit opt-in: when the user enabled it but the host is not bound,
                // the test must fail rather than silently report a partial success.
                httpReachable = !_settingsStore.Current.EnableHttpTransport;
                httpStateKey = "McpSettings_TestResultNotRunning";
            }

            _lastTestResult = (pipeReachable, httpStateKey);
            FormatLastTestResult();

            var expectPipe = _settingsStore.Current.IsEnabled;
            IsTestEndpointResultError = (expectPipe && !pipeReachable) || !httpReachable;
        }
        finally
        {
            IsTestEndpointRunning = false;
        }
    }

    /// <summary>
    /// Renders the HTTP template with the real bearer token for clipboard use only; the on-screen
    /// template stays masked while <see cref="IsTokenRevealed"/> is false. Uses the same cached host
    /// as the displayed template so display and clipboard never diverge.
    /// </summary>
    public string GetCopyableHttpTemplate()
    {
        var port = ResolveValidHttpPort(HttpPort) ?? _settingsStore.Current.HttpPort;
        return McpConfigTemplateBuilder.BuildHttpConfig(
            port,
            _settingsStore.GetBearerToken(),
            ResolveHttpTemplateHost());
    }

    private void RefreshFromModel(bool preserveInvalidHttpPort = true)
    {
        var keepPortEdit = preserveInvalidHttpPort && (HasHttpPortError || _httpPortDebounceCts is not null);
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
            HttpBindMode = settings.HttpBindMode;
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
        UpdateLanMonitoring();
        RefreshTokenDisplay();
        RefreshHttpTemplates();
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

    /// <summary>
    /// Computes stdio-only templates once per view activation so port edits, token toggles, and
    /// background LAN host updates never re-stat execution aliases or re-serialize static JSON.
    /// </summary>
    private void RefreshStaticTemplates()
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
    }

    private void RefreshHttpTemplates()
    {
        var port = ResolveValidHttpPort(HttpPort) ?? _settingsStore.Current.HttpPort;
        var host = ResolveHttpTemplateHost();
        var token = _settingsStore.GetBearerToken();
        HttpTemplate = McpConfigTemplateBuilder.BuildHttpConfig(
            port,
            IsTokenRevealed ? token : McpConfigTemplateBuilder.MaskToken(token),
            host);
        SshTunnelCommand = McpConfigTemplateBuilder.BuildSshReverseTunnelCommand(port);
    }

    private string ResolveHttpTemplateHost() =>
        IsLanHttpActive
            ? _lanAddressProvider.CachedLanHost
            : McpConfigTemplateBuilder.LoopbackHost;

    private void RefreshStatus()
    {
        var status = _hostManager.Status;
        IsEmergencyPaused = status.IsEmergencyPaused;
        ShowSquatWarning = status.PipeRole == McpPipeHostRole.PipeConflictSquatted;
        IsLanHttpRunning = status.HttpRunning && status.HttpBindMode == McpHttpBindMode.Lan;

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
            ? _localization.Format(
                status.HttpBindMode == McpHttpBindMode.Lan
                    ? "McpSettings_HttpRunningLanFormat"
                    : "McpSettings_HttpRunningFormat",
                port)
            : _localization.GetString("McpSettings_HttpStopped");

        var error = status.LastError ?? _tokenPersistenceError ?? _persistenceError;
        HasStatusError = !string.IsNullOrWhiteSpace(error);
        StatusErrorText = error ?? string.Empty;

        OnPropertyChanged(nameof(HasBearerToken));
    }

    private void FormatLastTestResult()
    {
        if (_lastTestResult is not { } result)
        {
            return;
        }

        TestEndpointResultText = _localization.Format(
            "McpSettings_TestResultFormat",
            _localization.GetString(result.PipeReachable ? "McpSettings_TestResultOk" : "McpSettings_TestResultUnavailable"),
            _localization.GetString(result.HttpStateKey));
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
        _dispatcher.Enqueue(() =>
        {
            if (IsConfirmingLanExposure)
            {
                _deferredSettingsRefresh = true;
                return;
            }

            RefreshFromModel(preserveInvalidHttpPort: true);
        });

    private void OnHostStatusChanged(object? sender, McpRuntimeStatus status) =>
        _dispatcher.Enqueue(RefreshStatus);

    private void OnAuditLogChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshAuditEntries);

    private void OnLanHostChanged(object? sender, string lanHost) =>
        _dispatcher.Enqueue(RefreshHttpTemplates);

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            if (HasHttpPortError)
            {
                HttpPortError = _localization.GetString("McpSettings_HttpPortInvalid");
            }

            FormatLastTestResult();
            RefreshTokenDisplay();
            RefreshStatus();
        });
}
