using System.Diagnostics;
using System.Runtime.ExceptionServices;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.App.Mcp;

/// <summary>
/// Root MCP host singleton (Spec 12 §7.2): owns the pipe election/host and the lazily constructed
/// opt-in Streamable HTTP listener. While MCP is disabled it only watches <c>mcp.json</c> — no pipe,
/// no ASP.NET Core, no MCP SDK types are constructed (<c>Z1</c>/<c>Z2</c>/<c>Z9</c>).
/// </summary>
public sealed class McpHostManager : IAsyncDisposable
{
    private readonly IMcpSettingsStore _settingsStore;
    private readonly McpOperationCoordinator _operationCoordinator;
    private readonly McpResourceSubscriptionHub _resourceHub;
    private readonly McpHostRoleProvider _roleProvider;
    private readonly ISerialAgentService _agentService;
    private readonly GuiSerialAgentService? _guiAgent;
    private readonly IStoragePaths _storagePaths;
    private readonly Func<IMcpHttpHost> _httpHostFactory;
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private McpSettingsWatcher? _watcher;
    private McpPipeHost? _pipeHost;
    private IMcpHttpHost? _httpHost;
    private McpRuntimeStatus _status = McpRuntimeStatus.Initial;
    private bool _started;
    private bool _disposed;
    private string? _lastError;
    private int? _activeHttpPort;
    private string? _activeHttpToken;

    public McpHostManager(
        IMcpSettingsStore settingsStore,
        McpOperationCoordinator operationCoordinator,
        McpResourceSubscriptionHub resourceHub,
        McpHostRoleProvider roleProvider,
        ISerialAgentService agentService,
        IStoragePaths storagePaths,
        Func<IMcpHttpHost>? httpHostFactory = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(operationCoordinator);
        ArgumentNullException.ThrowIfNull(resourceHub);
        ArgumentNullException.ThrowIfNull(roleProvider);
        ArgumentNullException.ThrowIfNull(agentService);
        ArgumentNullException.ThrowIfNull(storagePaths);

        _settingsStore = settingsStore;
        _operationCoordinator = operationCoordinator;
        _resourceHub = resourceHub;
        _roleProvider = roleProvider;
        _agentService = agentService;
        _guiAgent = agentService as GuiSerialAgentService;
        _storagePaths = storagePaths;
        _httpHostFactory = httpHostFactory
            ?? (() => Http.McpHttpHostFactory.Create(
                _agentService,
                _operationCoordinator,
                () => _settingsStore.Current.OutputMode));
    }

    public McpRuntimeStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public event EventHandler<McpRuntimeStatus>? StatusChanged;

    /// <summary>
    /// Loads <c>mcp.json</c> (read-only when absent), starts the settings watcher, and applies the
    /// enabled/disabled state. Safe to call more than once.
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        await _settingsStore.LoadAsync(ct).ConfigureAwait(false);

        _watcher ??= new McpSettingsWatcher(_storagePaths.McpSettingsFilePath, _settingsStore);
        _watcher.Changed += OnSettingsFileChanged;
        _watcher.Start();

        await ApplyAsync(ct).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
        }

        if (_watcher is not null)
        {
            _watcher.Changed -= OnSettingsFileChanged;
            _watcher.Stop();
        }

        await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopHttpCoreAsync(ct).ConfigureAwait(false);
            await StopPipeCoreAsync().ConfigureAwait(false);
            if (_guiAgent is not null)
            {
                _guiAgent.StopRuntime();
                await _guiAgent.StopCapturesAsync(ct).ConfigureAwait(false);
            }

            _operationCoordinator.CancelServer();
            _roleProvider.SetHostRole("disabled");
            SetStatus(_status with
            {
                IsEnabled = false,
                HostRole = "disabled",
                PipeRole = McpPipeHostRole.Stopped,
                HttpRunning = false,
                HttpPort = null,
                LastError = _lastError,
            });
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>
    /// Cancels every in-flight MCP operation synchronously, then persists the pause (Spec 12 §4).
    /// A persistence failure leaves the process paused and surfaces the error.
    /// </summary>
    public async Task TriggerEmergencyPauseAsync(CancellationToken ct = default)
    {
        await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ExceptionDispatchInfo? persistenceFailure = null;
            try
            {
                await _operationCoordinator.TriggerEmergencyPauseAsync(_settingsStore, ct).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                // The in-memory pause is already active; keep tearing down and surface the failure.
                _lastError = ex.Message;
                persistenceFailure = ExceptionDispatchInfo.Capture(ex);
            }

            if (_guiAgent is not null)
            {
                await _guiAgent.StopCapturesAsync(ct).ConfigureAwait(false);
            }

            await StopHttpCoreAsync(ct).ConfigureAwait(false);
            SetStatus(_status with
            {
                IsEmergencyPaused = true,
                HttpRunning = false,
                HttpPort = null,
                LastError = _lastError,
            });

            persistenceFailure?.Throw();
        }
        finally
        {
            _applyLock.Release();
        }
    }

    public async Task ResumeAsync(CancellationToken ct = default)
    {
        await _settingsStore
            .UpdateAsync(static settings => settings with { IsEmergencyPaused = false }, ct)
            .ConfigureAwait(false);
        _operationCoordinator.ClearEmergencyPause();
        _operationCoordinator.CancelServer();
        await ApplyAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _disposed = true;

        _watcher?.Dispose();
        _watcher = null;
        _applyLock.Dispose();
    }

    private void OnSettingsFileChanged(object? sender, McpSettingsChange change)
    {
        _ = change;
        _ = ApplyFromWatcherAsync();
    }

    private async Task ApplyFromWatcherAsync()
    {
        try
        {
            await ApplyAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Trace.TraceError($"[MCP] Failed applying mcp.json change: {ex}");
            RefreshStatus();
        }
    }

    private async Task ApplyAsync(CancellationToken ct)
    {
        await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || !_started)
            {
                return;
            }

            var settings = _settingsStore.Current;
            var paused = _operationCoordinator.IsEmergencyPaused || settings.IsEmergencyPaused;

            if (!settings.IsEnabled)
            {
                if (_guiAgent is not null)
                {
                    _guiAgent.StopRuntime();
                    await _guiAgent.StopCapturesAsync(ct).ConfigureAwait(false);
                }

                await StopHttpCoreAsync(ct).ConfigureAwait(false);
                await StopPipeCoreAsync().ConfigureAwait(false);
                _operationCoordinator.CancelServer();
                _roleProvider.SetHostRole("disabled");
                _lastError = null;
                RefreshStatus();
                return;
            }

            if (paused)
            {
                // Pause does not tear down the pipe (clients receive PAUSED); it stops writes. The pipe
                // must still be reachable when the file was edited before the GUI finished starting.
                await EnsurePipeCoreAsync(ct).ConfigureAwait(false);

                if (_guiAgent is not null)
                {
                    await _guiAgent.StopCapturesAsync(ct).ConfigureAwait(false);
                }

                await StopHttpCoreAsync(ct).ConfigureAwait(false);
                _operationCoordinator.CancelServer();
                RefreshStatus();
                return;
            }

            _guiAgent?.StartRuntime();
            await EnsurePipeCoreAsync(ct).ConfigureAwait(false);
            await EnsureHttpCoreAsync(settings, ct).ConfigureAwait(false);
            RefreshStatus();
        }
        finally
        {
            _applyLock.Release();
        }
    }

    private async Task EnsurePipeCoreAsync(CancellationToken ct)
    {
        if (_pipeHost is not null)
        {
            return;
        }

        var pipeName = McpPipeName.ComputePipeName(
            Process.GetCurrentProcess().SessionId,
            _storagePaths.IsPortableMode,
            _storagePaths.DataDirectory);

        var host = new McpPipeHost(
            pipeName,
            BuildPipeOptions,
            services: null,
            loggerFactory: null,
            operationCoordinator: _operationCoordinator);

        host.RoleChanged += OnPipeRoleChanged;
        host.ConnectionAccepted += OnConnectionAccepted;
        _pipeHost = host;

        try
        {
            await host.StartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _lastError = ex.Message;
            Trace.TraceWarning($"[MCP] Unable to start the pipe host: {ex.Message}");
        }
    }

    private McpServerOptions BuildPipeOptions(McpConnectionContext connection) =>
        McpServerOptionsFactory.Create(
            _agentService,
            new McpServerHostConfig
            {
                Transport = McpTransportKind.NamedPipe,
                ConnectionId = connection.ConnectionId,
                ClientProcessId = connection.ClientProcessId,
                OutputModeProvider = () => _settingsStore.Current.OutputMode,
                SubscriptionHub = _resourceHub,
            });

    private async Task EnsureHttpCoreAsync(McpSettings settings, CancellationToken ct)
    {
        // Spec 12 §7.2: HTTP may still run when another window squats the pipe; requests are then
        // served only through the loopback listener.
        var pipeAllowsHttp = _pipeHost?.Role is McpPipeHostRole.Primary
            or McpPipeHostRole.PipeConflictSquatted;
        var wantHttp = settings.IsEnabled
            && settings.EnableHttpTransport
            && pipeAllowsHttp
            && !_operationCoordinator.IsEmergencyPaused
            && !settings.IsEmergencyPaused;

        if (!wantHttp)
        {
            await StopHttpCoreAsync(ct).ConfigureAwait(false);
            return;
        }

        var token = _settingsStore.GetBearerToken();
        if (string.IsNullOrEmpty(token))
        {
            try
            {
                token = await _settingsStore.RegenerateBearerTokenAsync(ct).ConfigureAwait(false);
            }
            catch (StorageException ex)
            {
                _lastError = ex.Message;
                await StopHttpCoreAsync(ct).ConfigureAwait(false);
                return;
            }
        }

        if (_httpHost is null)
        {
            _httpHost = _httpHostFactory();
        }

        var portChanged = _activeHttpPort != settings.HttpPort;
        var tokenChanged = !string.Equals(_activeHttpToken, token, StringComparison.Ordinal);
        if (_httpHost.IsRunning && !portChanged && !tokenChanged)
        {
            _lastError = _httpHost.LastError;
            return;
        }

        if (_httpHost.IsRunning && (portChanged || tokenChanged))
        {
            // A restarted listener must not keep serving the old port/token generation.
            _operationCoordinator.CancelHttp();
        }

        await _httpHost.StartAsync(settings.HttpPort, token, ct).ConfigureAwait(false);
        _activeHttpPort = settings.HttpPort;
        _activeHttpToken = token;
        _lastError = _httpHost.IsRunning ? null : _httpHost.LastError;
    }

    private async Task StopHttpCoreAsync(CancellationToken ct)
    {
        _activeHttpPort = null;
        _activeHttpToken = null;

        if (_httpHost is null)
        {
            return;
        }

        try
        {
            await _httpHost.StopAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Trace.TraceWarning($"[MCP] HTTP host stop failed: {ex.Message}");
        }
    }

    private async Task StopPipeCoreAsync()
    {
        var host = _pipeHost;
        if (host is null)
        {
            return;
        }

        _pipeHost = null;
        host.RoleChanged -= OnPipeRoleChanged;
        host.ConnectionAccepted -= OnConnectionAccepted;

        try
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Trace.TraceWarning($"[MCP] Pipe host shutdown failed: {ex.Message}");
        }
    }

    private void OnPipeRoleChanged(object? sender, McpPipeHostRole role)
    {
        _roleProvider.SetHostRole(role switch
        {
            McpPipeHostRole.Primary => "primary",
            McpPipeHostRole.Secondary => "secondary",
            McpPipeHostRole.PipeConflictSquatted => "pipe_conflict",
            _ => "stopped",
        });

        RefreshStatus();

        // HTTP may only run on the primary window; promote or demote accordingly.
        _ = Task.Run(async () =>
        {
            try
            {
                await ApplyAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"[MCP] Failed applying a pipe role change: {ex}");
            }
        });
    }

    private void OnConnectionAccepted(object? sender, McpConnectionContext connection)
    {
        _ = connection;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var settings = _settingsStore.Current;
        var role = _pipeHost?.Role ?? McpPipeHostRole.Stopped;
        var httpRunning = _httpHost?.IsRunning ?? false;

        SetStatus(new McpRuntimeStatus(
            SettingsLoaded: true,
            IsEnabled: settings.IsEnabled,
            IsEmergencyPaused: _operationCoordinator.IsEmergencyPaused || settings.IsEmergencyPaused,
            HostRole: _roleProvider.HostRole,
            PipeRole: role,
            HttpRunning: httpRunning,
            HttpPort: httpRunning ? _httpHost?.BoundPort : null,
            LastError: _lastError));
    }

    private void SetStatus(McpRuntimeStatus status)
    {
        McpRuntimeStatus previous;
        lock (_stateLock)
        {
            previous = _status;
            _status = status;
        }

        if (previous != status)
        {
            StatusChanged?.Invoke(this, status);
        }
    }
}
