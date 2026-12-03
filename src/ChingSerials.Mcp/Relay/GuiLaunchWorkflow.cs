using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.Mcp.Relay;

/// <summary>
/// Single-flight automatic GUI launch (Spec 12 §7.3.3). The mutex has thread affinity, so the whole
/// acquire → re-check → validate → launch → poll → release sequence runs on one dedicated thread.
/// </summary>
internal sealed class GuiLaunchWorkflow
{
    private readonly string _pipeName;
    private readonly string _mutexName;
    private readonly IPipeClientConnector _pipeClient;
    private readonly ISessionProcessProbe _processProbe;
    private readonly IGuiExecutableValidator _validator;
    private readonly IDetachedGuiLauncher _launcher;
    private readonly TimeSpan _directConnectTimeout;
    private readonly TimeSpan _readinessTimeout;
    private readonly TimeSpan _mutexWait;
    private readonly TimeSpan _pollInterval;

    public GuiLaunchWorkflow(
        string pipeName,
        string mutexName,
        IPipeClientConnector pipeClient,
        ISessionProcessProbe processProbe,
        IGuiExecutableValidator validator,
        IDetachedGuiLauncher launcher,
        GuiPipeConnectorOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);
        ArgumentNullException.ThrowIfNull(pipeClient);
        ArgumentNullException.ThrowIfNull(processProbe);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(options);

        _pipeName = pipeName;
        _mutexName = mutexName;
        _pipeClient = pipeClient;
        _processProbe = processProbe;
        _validator = validator;
        _launcher = launcher;
        _directConnectTimeout = options.DirectConnectTimeout;
        _readinessTimeout = options.LaunchReadinessTimeout;
        _mutexWait = options.LaunchMutexWait;
        _pollInterval = options.PollInterval;
    }

    public Task<IMcpUpstreamConnection> LaunchAndConnectAsync(bool minimized, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<IMcpUpstreamConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() => Run(minimized, completion, cancellationToken))
        {
            IsBackground = true,
            Name = "ChingSerials.Mcp.Launch",
        };

        thread.Start();
        return completion.Task;
    }

    private void Run(
        bool minimized,
        TaskCompletionSource<IMcpUpstreamConnection> completion,
        CancellationToken cancellationToken)
    {
        try
        {
            using var mutex = new Mutex(initiallyOwned: false, name: _mutexName);

            bool acquired;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var waitIndex = WaitHandle.WaitAny([mutex, cancellationToken.WaitHandle], _mutexWait);
                if (waitIndex == 1)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }

                acquired = waitIndex == 0;
            }
            catch (AbandonedMutexException)
            {
                // The previous owner died mid-launch; the mutex is now owned by this thread.
                acquired = true;
            }

            if (!acquired)
            {
                completion.TrySetException(
                    new McpRelayUpstreamException(
                        McpErrorCodes.GuiUnavailable,
                        "Timed out waiting for another Ching Serials launch to finish; retry shortly."));
                return;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Another concurrent relay may have launched the GUI while we waited.
                var existing = TryConnect(cancellationToken);
                if (existing is not null)
                {
                    completion.TrySetResult(existing);
                    return;
                }

                // Re-check whether a GUI process appeared in this session while waiting on the
                // launch mutex so two relays or a manual user launch never spawn a duplicate window.
                if (_processProbe.IsGuiProcessRunningInCurrentSession())
                {
                    var existingConnection = PollForConnection(cancellationToken);
                    if (existingConnection is not null)
                    {
                        completion.TrySetResult(existingConnection);
                        return;
                    }

                    completion.TrySetException(
                        new McpRelayUpstreamException(
                            McpErrorCodes.GuiUnavailable,
                            "Ching Serials is already running in this session; enable MCP in Settings."));
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var validation = _validator.Validate();
                if (!validation.IsValid || string.IsNullOrEmpty(validation.ResolvedPath))
                {
                    completion.TrySetException(
                        new McpRelayUpstreamException(
                            McpErrorCodes.GuiUnavailable,
                            validation.Reason ?? "The Ching Serials executable failed validation."));
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var outcome = _launcher.Launch(
                    validation.ResolvedPath,
                    minimized ? "--minimized" : null,
                    minimized);

                if (!outcome.Launched)
                {
                    completion.TrySetException(
                        new McpRelayUpstreamException(
                            McpErrorCodes.GuiUnavailable,
                            outcome.ErrorMessage ?? "Unable to launch Ching Serials."));
                    return;
                }

                var connection = PollForConnection(cancellationToken);
                if (connection is null)
                {
                    completion.TrySetException(
                        new McpRelayUpstreamException(
                            McpErrorCodes.GuiUnavailable,
                            "Ching Serials was launched but did not become ready; enable MCP in Settings."));
                    return;
                }

                completion.TrySetResult(connection);
            }
            finally
            {
                // Release on the same thread that acquired it.
                mutex.ReleaseMutex();
            }
        }
        catch (OperationCanceledException)
        {
            completion.TrySetCanceled(cancellationToken);
        }
        catch (McpRelayUpstreamException ex)
        {
            completion.TrySetException(ex);
        }
        catch (Exception ex)
        {
            completion.TrySetException(
                new McpRelayUpstreamException(
                    McpErrorCodes.GuiUnavailable,
                    $"Automatic GUI launch failed: {ex.Message}",
                    ex));
        }
    }

    private IMcpUpstreamConnection? TryConnect(CancellationToken cancellationToken)
    {
        try
        {
            return _pipeClient
                .ConnectAsync(_pipeName, _directConnectTimeout, cancellationToken)
                .GetAwaiter()
                .GetResult();
        }
        catch (PipeConnectException ex) when (ex.Failure is PipeConnectFailure.Busy or PipeConnectFailure.AccessDenied)
        {
            throw new McpRelayUpstreamException(McpErrorCodes.GuiUnavailable, ex.Message, ex);
        }
        catch (PipeConnectException)
        {
            return null;
        }
    }

    private IMcpUpstreamConnection? PollForConnection(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + _readinessTimeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var connection = TryConnect(cancellationToken);
            if (connection is not null)
            {
                return connection;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            Task.Delay(_pollInterval, cancellationToken).GetAwaiter().GetResult();
        }
    }
}
