using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.Mcp.Relay;

/// <summary>Tuning seams for <see cref="GuiPipeUpstreamConnector"/> (Spec 12 §7.3).</summary>
internal sealed record GuiPipeConnectorOptions
{
    /// <summary>Override the computed session-scoped pipe name (tests).</summary>
    public string? PipeName { get; init; }

    /// <summary>Override the computed launch single-flight mutex name (tests).</summary>
    public string? LaunchMutexName { get; init; }

    public int SessionId { get; init; } = Environment.ProcessId == 0
        ? 0
        : System.Diagnostics.Process.GetCurrentProcess().SessionId;

    public TimeSpan DirectConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan ExistingGuiPollTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan LaunchReadinessTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan LaunchMutexWait { get; init; } = TimeSpan.FromSeconds(25);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(100);
}

/// <summary>
/// Persistent lazy relay upstream (Spec 12 §7.3). It never exits because the GUI is absent, never
/// launches a duplicate window, and distinguishes busy/foreign-owner pipes from "no server".
/// </summary>
internal sealed class GuiPipeUpstreamConnector : IMcpUpstreamConnector
{
    private const string GuiUnavailableCode = McpErrorCodes.GuiUnavailable;

    private readonly GuiPipeConnectorOptions _options;
    private readonly IMcpSettingsStore _settingsStore;
    private readonly IPipeClientConnector _pipeClient;
    private readonly ISessionProcessProbe _processProbe;
    private readonly GuiLaunchWorkflow _launchWorkflow;
    private readonly string _pipeName;

    public GuiPipeUpstreamConnector(
        GuiPipeConnectorOptions options,
        IMcpSettingsStore settingsStore,
        IPipeClientConnector pipeClient,
        ISessionProcessProbe processProbe,
        IGuiExecutableValidator validator,
        IDetachedGuiLauncher launcher,
        IStoragePaths storagePaths)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(pipeClient);
        ArgumentNullException.ThrowIfNull(processProbe);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(storagePaths);

        _options = options;
        _settingsStore = settingsStore;
        _pipeClient = pipeClient;
        _processProbe = processProbe;

        _pipeName = options.PipeName
            ?? McpPipeName.ComputePipeName(
                options.SessionId,
                storagePaths.IsPortableMode,
                storagePaths.DataDirectory);

        var mutexName = options.LaunchMutexName
            ?? McpPipeName.ComputeLaunchMutexName(
                options.SessionId,
                storagePaths.IsPortableMode,
                storagePaths.DataDirectory);

        _launchWorkflow = new GuiLaunchWorkflow(
            _pipeName,
            mutexName,
            pipeClient,
            processProbe,
            validator,
            launcher,
            options);
    }

    public string PipeName => _pipeName;

    public async Task<IMcpUpstreamConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _pipeClient
                .ConnectAsync(_pipeName, _options.DirectConnectTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PipeConnectException ex) when (ex.Failure == PipeConnectFailure.Busy)
        {
            // All 8 instances are occupied. Never launch another GUI in this case.
            throw new McpRelayUpstreamException(
                GuiUnavailableCode,
                "All Ching Serials MCP pipe slots are busy; retry shortly.",
                ex);
        }
        catch (PipeConnectException ex) when (ex.Failure == PipeConnectFailure.AccessDenied)
        {
            // A foreign-owner pipe squat or an integrity-level mismatch. Never launch.
            throw new McpRelayUpstreamException(
                GuiUnavailableCode,
                "Unable to access the Ching Serials MCP pipe (pipe owner or elevation/integrity level mismatch).",
                ex);
        }
        catch (PipeConnectException ex) when (ex.Failure is PipeConnectFailure.NotFound or PipeConnectFailure.Timeout)
        {
            // No listener: fall through to the lazy launch policy below.
            _ = ex;
        }

        McpSettings settings;
        try
        {
            await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            settings = _settingsStore.Current;
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            throw new McpRelayUpstreamException(
                GuiUnavailableCode,
                "Unable to read the Ching Serials MCP settings.",
                ex);
        }

        if (!settings.IsEnabled)
        {
            throw new McpRelayUpstreamException(
                McpErrorCodes.McpDisabled,
                "MCP integration is disabled in Ching Serials Settings.");
        }

        if (!settings.AutoLaunchGui)
        {
            throw new McpRelayUpstreamException(
                GuiUnavailableCode,
                "Ching Serials is not running and auto-launch is disabled. Start Ching Serials to connect.");
        }

        if (_processProbe.IsGuiProcessRunningInCurrentSession())
        {
            // A GUI is already running but MCP is not listening yet (starting up or disabled).
            // Poll briefly, then ask the user to enable MCP instead of launching a duplicate window.
            var existing = await PollAsync(_options.ExistingGuiPollTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            throw new McpRelayUpstreamException(
                GuiUnavailableCode,
                "Ching Serials is already running in this session; enable MCP in Settings.");
        }

        return await _launchWorkflow
            .LaunchAndConnectAsync(settings.AutoLaunchGuiMinimized, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IMcpUpstreamConnection?> PollAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await _pipeClient
                    .ConnectAsync(_pipeName, _options.DirectConnectTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (PipeConnectException ex) when (ex.Failure is PipeConnectFailure.Busy or PipeConnectFailure.AccessDenied)
            {
                throw new McpRelayUpstreamException(GuiUnavailableCode, ex.Message, ex);
            }
            catch (PipeConnectException ex) when (ex.Failure is PipeConnectFailure.NotFound or PipeConnectFailure.Timeout)
            {
                _ = ex;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(_options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }
}
