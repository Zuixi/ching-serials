using System.Diagnostics;
using System.Runtime.ExceptionServices;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.App.Mcp;

/// <summary>
/// Root MCP host singleton (Spec 12 §7.2): owns the pipe election/host and the lazily constructed
/// opt-in Streamable HTTP listener. While MCP is disabled no pipe, no ASP.NET Core assemblies, no
/// server/session instances, and no background timers are created (<c>Z1</c>/<c>Z2</c>/<c>Z9</c>).
/// </summary>
public sealed class McpHostManager : IAsyncDisposable
{
    private static readonly TimeSpan _electionSettleTimeout = TimeSpan.FromMilliseconds(500);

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
    private bool _settingsLoadFailed;
    private string? _lastError;
    private string? _httpLastError;
    private int? _activeHttpPort;
    private McpHttpBindMode? _activeHttpBindMode;
    private string? _activeHttpToken;

    public McpHostManager(
        IMcpSettingsStore settingsStore,
        McpOperationCoordinator operationCoordinator,
        McpResourceSubscriptionHub resourceHub,
        McpHostRoleProvider roleProvider,
        ISerialAgentService agentService,
        IStoragePaths storagePaths,
        Func<IMcpHttpHost>? httpHostFactory = null,
        IMcpAuditSink? auditSink = null)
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
                () => _settingsStore.Current.OutputMode,
                _resourceHub,
                () => _settingsStore.Current.DefaultMaxReadBytes,
                OnHttpConnectionClosed,
                auditSink));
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
    /// Loads <c>mcp.json</c> (read-only when absent), subscribes to in-process store updates,
    /// always starts the read-only <see cref="McpSettingsWatcher"/> (Spec 12 §2.1), and applies the
    /// enabled/disabled state. The watcher creates no files, directories, or pipes; it lets a window
    /// started while MCP is disabled observe another window (or the user) enabling MCP and observe an
    /// Emergency Pause. Safe to call more than once.
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
        }

        try
        {
            await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            // A persistently unreadable mcp.json must not brick the host: keep the in-memory default
            // (disabled), surface the reason, and stay subscribed so a later fix is observed.
            Volatile.Write(ref _settingsLoadFailed, true);
            SetLastError(ex.Message);
            Trace.TraceError($"[MCP] Unable to load mcp.json: {ex.Message}");
        }

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
        }

        _settingsStore.Changed += OnSettingsStoreChanged;

        EnsureWatcherStartedIfNeeded();
        RefreshStatus();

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

        _settingsStore.Changed -= OnSettingsStoreChanged;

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
            UpdateStatus(current => current with
            {
                IsEnabled = false,
                HostRole = "disabled",
                PipeRole = McpPipeHostRole.Stopped,
                HttpRunning = false,
                HttpPort = null,
                HttpBindMode = null,
                LastError = GetLastError(),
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
                SetLastError(ex.Message);
                persistenceFailure = ExceptionDispatchInfo.Capture(ex);
            }

            if (_guiAgent is not null)
            {
                await _guiAgent.StopCapturesAsync(ct).ConfigureAwait(false);
            }

            await StopHttpCoreAsync(ct).ConfigureAwait(false);
            UpdateStatus(current => current with
            {
                IsEmergencyPaused = true,
                HttpRunning = false,
                HttpPort = null,
                HttpBindMode = null,
                LastError = GetLastError(),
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
        await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _settingsStore
                .UpdateAsync(static settings => settings with { IsEmergencyPaused = false }, ct)
                .ConfigureAwait(false);
            _operationCoordinator.ClearEmergencyPause();
            _operationCoordinator.CancelServer();
            await ApplyCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
        }

        await StopAsync().ConfigureAwait(false);

        IMcpHttpHost? httpHost;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            httpHost = _httpHost;
            _httpHost = null;
        }

        if (httpHost is not null)
        {
            await httpHost.DisposeAsync().ConfigureAwait(false);
        }

        _watcher?.Dispose();
        _watcher = null;
        _applyLock.Dispose();
    }

    private void EnsureWatcherStartedIfNeeded()
    {
        lock (_stateLock)
        {
            if (_disposed || !_started)
            {
                return;
            }

            if (_watcher is null)
            {
                _watcher = new McpSettingsWatcher(_storagePaths.McpSettingsFilePath, _settingsStore);
                _watcher.Changed += OnSettingsFileChanged;
            }
        }

        // Read-only watcher: creates no files, directories, or pipes. It must run even while MCP is
        // disabled so a first enable (or Emergency Pause) from another window is observed (Spec 12 §2.1).
        _watcher.Start();
    }

    private void OnSettingsStoreChanged(object? sender, McpSettings settings)
    {
        _ = settings;
        Volatile.Write(ref _settingsLoadFailed, false);
        EnsureWatcherStartedIfNeeded();
        _ = ApplyFromCallbackAsync();
    }

    private void OnSettingsFileChanged(object? sender, McpSettingsChange change)
    {
        _ = change;
        _ = ApplyFromCallbackAsync();
    }

    private async Task ApplyFromCallbackAsync()
    {
        try
        {
            await ApplyAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Host manager was disposed concurrently.
        }
        catch (Exception ex)
        {
            SetLastError(ex.Message);
            Trace.TraceError($"[MCP] Failed applying mcp.json change: {ex}");
            RefreshStatus();
        }
    }

    internal async Task ApplyAsync(CancellationToken ct = default)
    {
        try
        {
            await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await ApplyCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _applyLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently.
            }
        }
    }

    private async Task ApplyCoreAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_disposed || !_started)
            {
                return;
            }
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
            if (!Volatile.Read(ref _settingsLoadFailed))
            {
                SetLastError(null);
            }

            RefreshStatus();
            return;
        }

        EnsureWatcherStartedIfNeeded();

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
            operationCoordinator: _operationCoordinator,
            onConnectionClosed: OnPipeConnectionClosed);

        host.RoleChanged += OnPipeRoleChanged;
        host.ConnectionAccepted += OnConnectionAccepted;
        lock (_stateLock)
        {
            _pipeHost = host;
        }

        try
        {
            await host.StartAsync(ct).ConfigureAwait(false);

            // Wait briefly for the first election pass to settle so HTTP startup immediately sees
            // the deterministic Primary/Secondary role on initial launch.
            try
            {
                await host.WaitUntilElectionSettledAsync(ct).WaitAsync(_electionSettleTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // RoleChanged callback will reconcile HTTP once election finishes.
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            SetLastError(ex.Message);
            Trace.TraceWarning($"[MCP] Unable to start the pipe host: {ex.Message}");
        }
    }

    private void OnPipeConnectionClosed(string connectionId)
    {
        _resourceHub.RemoveSession(connectionId);
        _guiAgent?.OnConnectionClosed(connectionId);
    }

    private void OnHttpConnectionClosed(string connectionId) =>
        _guiAgent?.OnConnectionClosed(connectionId);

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
                DefaultMaxReadBytesProvider = () => _settingsStore.Current.DefaultMaxReadBytes,
            });

    private async Task EnsureHttpCoreAsync(McpSettings settings, CancellationToken ct)
    {
        // Spec 12 §7.2: HTTP may still run when another window squats the pipe; requests are then
        // served only through the Streamable HTTP listener.
        var pipeRole = GetPipeRole();
        var pipeAllowsHttp = pipeRole is McpPipeHostRole.Primary
            or McpPipeHostRole.PipeConflictSquatted;
        var wantHttp = settings.IsEnabled
            && settings.EnableHttpTransport
            && pipeAllowsHttp
            && !_operationCoordinator.IsEmergencyPaused
            && !settings.IsEmergencyPaused;

        if (!wantHttp)
        {
            ClearHttpOwnedError();
            await StopHttpCoreAsync(ct).ConfigureAwait(false);
            return;
        }

        // Spec 12 §2.1: refuse HTTP on UNC / network share storage paths (fail closed).
        if (McpFileSecurity.IsUncOrRemotePath(_storagePaths.DataDirectory))
        {
            SetHttpOwnedError("HTTP transport is disabled when storage resides on a UNC or network path.");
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
                SetHttpOwnedError(ex.Message);
                await StopHttpCoreAsync(ct).ConfigureAwait(false);
                return;
            }
        }

        IMcpHttpHost httpHost;
        lock (_stateLock)
        {
            _httpHost ??= _httpHostFactory();
            httpHost = _httpHost;
        }

        var portChanged = _activeHttpPort != settings.HttpPort;
        var bindModeChanged = _activeHttpBindMode != settings.HttpBindMode;
        var tokenChanged = !string.Equals(_activeHttpToken, token, StringComparison.Ordinal);
        if (httpHost.IsRunning && !portChanged && !bindModeChanged && !tokenChanged)
        {
            SetHttpOwnedError(httpHost.LastError);
            return;
        }

        if (httpHost.IsRunning && (portChanged || bindModeChanged || tokenChanged))
        {
            // A restarted listener must not keep serving the old port/bind-mode/token generation.
            _operationCoordinator.CancelHttp();
        }

        await httpHost.StartAsync(settings.HttpPort, token, settings.HttpBindMode, ct).ConfigureAwait(false);
        var snapshot = httpHost.GetSnapshot();
        if (snapshot.IsRunning)
        {
            _activeHttpPort = settings.HttpPort;
            _activeHttpBindMode = settings.HttpBindMode;
            _activeHttpToken = token;
            ClearHttpOwnedError();
        }
        else
        {
            _activeHttpPort = null;
            _activeHttpBindMode = null;
            _activeHttpToken = null;
            SetHttpOwnedError(snapshot.LastError);
        }
    }

    private async Task StopHttpCoreAsync(CancellationToken ct)
    {
        _activeHttpPort = null;
        _activeHttpBindMode = null;
        _activeHttpToken = null;

        IMcpHttpHost? httpHost;
        lock (_stateLock)
        {
            httpHost = _httpHost;
        }

        if (httpHost is null)
        {
            return;
        }

        _operationCoordinator.CancelHttp();

        try
        {
            await httpHost.StopAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Trace.TraceWarning($"[MCP] HTTP host stop failed: {ex.Message}");
        }
    }

    private async Task StopPipeCoreAsync()
    {
        McpPipeHost? host;
        lock (_stateLock)
        {
            host = _pipeHost;
            _pipeHost = null;
        }

        if (host is null)
        {
            return;
        }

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
            catch (ObjectDisposedException)
            {
                // Disposed concurrently.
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

    private McpPipeHostRole GetPipeRole()
    {
        lock (_stateLock)
        {
            return _pipeHost?.Role ?? McpPipeHostRole.Stopped;
        }
    }

    private string? GetLastError()
    {
        lock (_stateLock)
        {
            return _lastError;
        }
    }

    private void SetLastError(string? error)
    {
        lock (_stateLock)
        {
            _lastError = error;
        }
    }

    private void SetHttpOwnedError(string? error)
    {
        lock (_stateLock)
        {
            if (error is null)
            {
                if (string.Equals(_lastError, _httpLastError, StringComparison.Ordinal))
                {
                    _lastError = null;
                }

                _httpLastError = null;
                return;
            }

            _httpLastError = error;
            _lastError = error;
        }
    }

    private void ClearHttpOwnedError() => SetHttpOwnedError(null);

    private void RefreshStatus()
    {
        McpRuntimeStatus previous;
        McpRuntimeStatus updated;
        lock (_stateLock)
        {
            var settings = _settingsStore.Current;
            var role = _pipeHost?.Role ?? McpPipeHostRole.Stopped;
            var httpSnapshot = _httpHost?.GetSnapshot() ?? default;
            previous = _status;
            updated = new McpRuntimeStatus(
                SettingsLoaded: true,
                IsEnabled: settings.IsEnabled,
                IsEmergencyPaused: _operationCoordinator.IsEmergencyPaused || settings.IsEmergencyPaused,
                HostRole: _roleProvider.HostRole,
                PipeRole: role,
                HttpRunning: httpSnapshot.IsRunning,
                HttpPort: httpSnapshot.IsRunning ? httpSnapshot.BoundPort : null,
                LastError: _lastError,
                HttpBindMode: httpSnapshot.IsRunning ? httpSnapshot.BoundBindMode : null);
            _status = updated;
        }

        if (previous != updated)
        {
            StatusChanged?.Invoke(this, updated);
        }
    }

    private void UpdateStatus(Func<McpRuntimeStatus, McpRuntimeStatus> updater)
    {
        McpRuntimeStatus previous;
        McpRuntimeStatus updated;
        lock (_stateLock)
        {
            previous = _status;
            updated = updater(previous);
            _status = updated;
        }

        if (previous != updated)
        {
            StatusChanged?.Invoke(this, updated);
        }
    }
}
