using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Windows.Win32;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Multi-connection Named Pipe host implementing Spec 12 §7.2 and ADR-0011 §1.1/§2.5.
/// The first pipe instance takes part in the primary election; every accepted connection is served
/// by its own <c>McpServer.Create(new StreamServerTransport(...))</c> session (never the DI
/// singleton <c>WithStreamServerTransport</c>).
/// </summary>
public sealed class McpPipeHost : IAsyncDisposable
{
    /// <summary>Default maximum number of concurrent pipe instances (Spec 12 §2.3).</summary>
    public const int DefaultMaxInstances = 8;

    private const int ErrorAccessDenied = 5;
    private const int ErrorSemTimeout = 121;
    private const int ErrorPipeBusy = 231;

    private static readonly TimeSpan _defaultIdleTimeout = TimeSpan.FromMinutes(30);

    private readonly Func<McpConnectionContext, McpServerOptions> _optionsFactory;
    private readonly IServiceProvider? _services;
    private readonly Microsoft.Extensions.Logging.ILoggerFactory? _loggerFactory;
    private readonly int _maxInstances;
    private readonly TimeSpan _idleTimeout;
    private readonly McpPipeElectionOptions _electionOptions;
    private readonly Core.Mcp.McpOperationCoordinator? _operationCoordinator;
    private readonly Action<string>? _onConnectionClosed;

    private readonly SemaphoreSlim _capacity;
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, McpConnectionContext> _activeConnections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _connectionTasks = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();

    private TaskCompletionSource _listeningSignal = CreateSignal();
    private TaskCompletionSource _electionSettledSignal = CreateSignal();
    private Task? _runTask;
    private McpPipeHostRole _role = McpPipeHostRole.Stopped;
    private bool _stopped;
    private bool _disposed;

    public McpPipeHost(
        string pipeName,
        Func<McpConnectionContext, McpServerOptions> optionsFactory,
        IServiceProvider? services = null,
        Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null,
        int maxInstances = DefaultMaxInstances,
        TimeSpan? idleTimeout = null,
        McpPipeElectionOptions? electionOptions = null,
        Core.Mcp.McpOperationCoordinator? operationCoordinator = null,
        Action<string>? onConnectionClosed = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(optionsFactory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInstances, 1);

        PipeName = pipeName;
        _optionsFactory = optionsFactory;
        _services = services;
        _loggerFactory = loggerFactory;
        _maxInstances = maxInstances;
        _idleTimeout = idleTimeout ?? _defaultIdleTimeout;
        _electionOptions = electionOptions ?? new McpPipeElectionOptions();
        _operationCoordinator = operationCoordinator;
        _onConnectionClosed = onConnectionClosed;
        _capacity = new SemaphoreSlim(maxInstances, maxInstances);
    }

    public string PipeName { get; }

    public int MaxInstances => _maxInstances;

    public McpPipeHostRole Role
    {
        get
        {
            lock (_stateLock)
            {
                return _role;
            }
        }
    }

    public event EventHandler<McpPipeHostRole>? RoleChanged;

    public event EventHandler<McpConnectionContext>? ConnectionAccepted;

    public IReadOnlyList<McpConnectionContext> ActiveConnections
    {
        get
        {
            lock (_stateLock)
            {
                return _activeConnections.Values.ToArray();
            }
        }
    }

    /// <summary>Starts the election/accept loop and returns without blocking.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runTask is not null || _stopped)
            {
                throw new InvalidOperationException("The MCP pipe host has already been started.");
            }

            _listeningSignal = CreateSignal();
            _electionSettledSignal = CreateSignal();
            _runTask = Task.Run(() => RunAsync(cancellationToken), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <summary>Completes once the first pipe instance is listening (or the host stops).</summary>
    public Task WaitUntilListeningAsync(CancellationToken cancellationToken = default)
    {
        Task signal;
        lock (_stateLock)
        {
            signal = _listeningSignal.Task;
        }

        return signal.WaitAsync(cancellationToken);
    }

    /// <summary>Completes once the first election pass has classified Primary, Secondary, or Conflict.</summary>
    public Task WaitUntilElectionSettledAsync(CancellationToken cancellationToken = default)
    {
        Task signal;
        lock (_stateLock)
        {
            signal = _electionSettledSignal.Task;
        }

        return signal.WaitAsync(cancellationToken);
    }

    public async Task StopAsync()
    {
        Task? runTask;
        lock (_stateLock)
        {
            if (_disposed || _stopped)
            {
                return;
            }

            _stopped = true;
            runTask = _runTask;
            _runTask = null;
        }

        _disposeCts.Cancel();

        if (runTask is not null)
        {
            try
            {
                await runTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Shutdown is best effort; never let a faulting accept loop escape StopAsync.
                Trace.TraceWarning($"[MCP] Pipe host accept loop did not stop cleanly: {ex.Message}");
            }
        }

        Task[] pendingConnections;
        lock (_stateLock)
        {
            pendingConnections = [.. _connectionTasks.Values];
        }

        if (pendingConnections.Length > 0)
        {
            try
            {
                await Task.WhenAll(pendingConnections)
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Bounded drain so shutdown never hangs indefinitely or fails on a faulted connection.
                Trace.TraceWarning($"[MCP] Pipe host connection drain did not complete cleanly: {ex.Message}");
            }
        }

        // Preserve terminal security state (PipeConflictSquatted) so Settings UI still reports it.
        if (Role != McpPipeHostRole.PipeConflictSquatted)
        {
            SetRole(McpPipeHostRole.Stopped);
        }

        SignalListening();
        SignalElectionSettled();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _disposeCts.Dispose();
        _capacity.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _disposeCts.Token);
        var token = linked.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? first = null;
                await _capacity.WaitAsync(token).ConfigureAwait(false);
                try
                {
#pragma warning disable CA2000 // Ownership transfers to AcceptLoopAsync.
                    first = CreatePipeInstance(useFirstInstanceFlag: true);
#pragma warning restore CA2000
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ReleaseCapacitySafe();
                    var probe = await ProbeAsync(token).ConfigureAwait(false);
                    if (probe == McpPipeProbeResult.ForeignOwner)
                    {
                        SetRole(McpPipeHostRole.PipeConflictSquatted);
                        SignalElectionSettled();
                        return;
                    }

                    if (probe == McpPipeProbeResult.Connected)
                    {
                        SetRole(McpPipeHostRole.Secondary);
                        SignalElectionSettled();
                    }

                    await DelayRetryAsync(token).ConfigureAwait(false);
                    continue;
                }

                SetRole(McpPipeHostRole.Primary);
                SignalListening();
                SignalElectionSettled();

                try
                {
                    // AcceptLoopAsync exclusively owns 'first' and its capacity slot.
                    await AcceptLoopAsync(first, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning($"[MCP] Pipe accept loop for '{PipeName}' ended: {ex.Message}");
                }

                SetRole(McpPipeHostRole.Stopped);

                if (!token.IsCancellationRequested)
                {
                    await DelayRetryAsync(token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            lock (_stateLock)
            {
                // A foreign-owner pipe conflict is a terminal security state and must stay visible
                // to the Settings UI; do not overwrite it on shutdown.
                if (_role != McpPipeHostRole.PipeConflictSquatted)
                {
                    _role = McpPipeHostRole.Stopped;
                }
            }

            SignalListening();
            SignalElectionSettled();
        }
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream first, CancellationToken token)
    {
        NamedPipeServerStream? listener = first;
        var hasCapacitySlot = true;

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (listener is null)
                {
                    await _capacity.WaitAsync(token).ConfigureAwait(false);
                    hasCapacitySlot = true;
                    try
                    {
#pragma warning disable CA2000 // Ownership transfers to listener / accepted connection.
                        listener = CreatePipeInstance(useFirstInstanceFlag: false);
#pragma warning restore CA2000
                    }
                    catch
                    {
                        hasCapacitySlot = false;
                        ReleaseCapacitySafe();
                        throw;
                    }
                }

                SignalListening();

                try
                {
                    await listener.WaitForConnectionAsync(token).ConfigureAwait(false);
                }
                catch (IOException ex) when (!token.IsCancellationRequested)
                {
                    // Transient client abort before WaitForConnection completed: recycle this
                    // instance without dropping Primary role or killing existing connections.
                    Trace.TraceWarning($"[MCP] Transient pipe accept failure on '{PipeName}': {ex.Message}");
                    listener.Dispose();
                    listener = null;
                    hasCapacitySlot = false;
                    ReleaseCapacitySafe();
                    continue;
                }

                // Ownership of both the pipe and capacity slot moves to HandleConnectionAsync.
                var accepted = listener;
                listener = null;
                hasCapacitySlot = false;
                StartConnectionTask(accepted, token);
            }
        }
        finally
        {
            if (listener is not null)
            {
                listener.Dispose();
                listener = null;
            }

            if (hasCapacitySlot)
            {
                ReleaseCapacitySafe();
            }
        }
    }

    private void StartConnectionTask(NamedPipeServerStream pipe, CancellationToken hostToken)
    {
        var connectionId = $"pipe-{Guid.NewGuid():N}";
        Task? task = null;
        task = Task.Run(
            async () =>
            {
                try
                {
                    await HandleConnectionAsync(connectionId, pipe, hostToken).ConfigureAwait(false);
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _connectionTasks.Remove(connectionId);
                    }
                }
            },
            CancellationToken.None);

        lock (_stateLock)
        {
            if (!task.IsCompleted)
            {
                _connectionTasks[connectionId] = task;
            }
        }
    }

    private async Task HandleConnectionAsync(string connectionId, NamedPipeServerStream pipe, CancellationToken hostToken)
    {
        var context = new McpConnectionContext(connectionId, TryGetClientProcessId(pipe));

        lock (_stateLock)
        {
            _activeConnections[connectionId] = context;
        }

        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        IServiceScope? scope = null;

        try
        {
            // A throwing subscriber must never leak the pipe, the active-connection entry, or the
            // capacity semaphore slot; invoke it inside the protected region.
            RaiseConnectionAccepted(context);

            using var ambient = McpConnectionContextAccessor.Push(context);
            await using var tracked = new ActivityTrackingStream(pipe);

            var options = _optionsFactory(context);
            var serviceProvider = CreateConnectionServices(out scope);

            // The SDK server owns the transport for the lifetime of this connection session.
#pragma warning disable CA2000 // McpServer owns the transport and disposes it with the session.
            var transport = new StreamServerTransport(tracked, tracked, PipeName, _loggerFactory);
            await using var server = McpServer.Create(transport, options, _loggerFactory, serviceProvider);
#pragma warning restore CA2000

            var idleMonitor = MonitorIdleAsync(tracked, connectionCts);
            try
            {
                await server.RunAsync(connectionCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Idle timeout or host shutdown.
            }
            finally
            {
                await connectionCts.CancelAsync().ConfigureAwait(false);
                await SafeAwaitAsync(idleMonitor).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Trace.TraceWarning($"[MCP] Connection '{connectionId}' failed: {ex.Message}");
        }
        finally
        {
            scope?.Dispose();
            _operationCoordinator?.CancelConnection(connectionId);

            try
            {
                _onConnectionClosed?.Invoke(connectionId);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[MCP] Connection close cleanup failed for '{connectionId}': {ex.Message}");
            }

            lock (_stateLock)
            {
                _activeConnections.Remove(connectionId);
            }

            try
            {
                pipe.Dispose();
            }
            catch (IOException)
            {
                // Already broken.
            }

            ReleaseCapacitySafe();
        }
    }

    private void ReleaseCapacitySafe()
    {
        try
        {
            _capacity.Release();
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync completed after a timed-out drain.
        }
    }

    private async Task MonitorIdleAsync(ActivityTrackingStream tracked, CancellationTokenSource connectionCts)
    {
        var interval = TimeSpan.FromMilliseconds(
            Math.Clamp(_idleTimeout.TotalMilliseconds / 4, 25, 5_000));

        try
        {
            while (!connectionCts.IsCancellationRequested)
            {
                await Task.Delay(interval, connectionCts.Token).ConfigureAwait(false);
                if (tracked.IdleFor >= _idleTimeout)
                {
                    await connectionCts.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal connection teardown.
        }
    }

    private NamedPipeServerStream CreatePipeInstance(bool useFirstInstanceFlag)
    {
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        if (useFirstInstanceFlag)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        return new NamedPipeServerStream(
            PipeName,
            PipeDirection.InOut,
            _maxInstances,
            PipeTransmissionMode.Byte,
            options);
    }

    private async Task<McpPipeProbeResult> ProbeAsync(CancellationToken token)
    {
        if (_electionOptions.ProbeAsync is { } customProbe)
        {
            return await customProbe(PipeName, token).ConfigureAwait(false);
        }

        try
        {
            using var probe = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            await probe.ConnectAsync(_electionOptions.ProbeTimeout, token).ConfigureAwait(false);
            return McpPipeProbeResult.Connected;
        }
        catch (UnauthorizedAccessException)
        {
            return McpPipeProbeResult.ForeignOwner;
        }
        catch (TimeoutException)
        {
            return ProbePipeExistenceViaWaitNamedPipe();
        }
        catch (IOException)
        {
            // ERROR_PIPE_BUSY: a same-user server exists but all instances are occupied.
            return McpPipeProbeResult.Connected;
        }
    }

    private McpPipeProbeResult ProbePipeExistenceViaWaitNamedPipe()
    {
        const string prefix = @"\\.\pipe\";
        var fullPipeName = PipeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? PipeName
            : prefix + PipeName;

        // NMPWAIT_NOWAIT (1) returns immediately without blocking.
        if (PInvoke.WaitNamedPipe(fullPipeName, 1) != false)
        {
            return McpPipeProbeResult.Connected;
        }

        return Marshal.GetLastPInvokeError() switch
        {
            ErrorSemTimeout or ErrorPipeBusy => McpPipeProbeResult.Connected,
            ErrorAccessDenied => McpPipeProbeResult.ForeignOwner,
            _ => McpPipeProbeResult.NotListening,
        };
    }

    private async Task DelayRetryAsync(CancellationToken token)
    {
        var delay = _electionOptions.RetryInterval;
        if (!_electionOptions.DisableJitter && delay > TimeSpan.Zero)
        {
            var factor = 0.9 + (Random.Shared.NextDouble() * 0.2);
            delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * factor);
        }

        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }

    private IServiceProvider? CreateConnectionServices(out IServiceScope? scope)
    {
        scope = null;
        if (_services?.GetService(typeof(IServiceScopeFactory)) is not IServiceScopeFactory factory)
        {
            return _services;
        }

        scope = factory.CreateScope();
        return scope.ServiceProvider;
    }

    private static int? TryGetClientProcessId(NamedPipeServerStream pipe)
    {
        try
        {
            if (PInvoke.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId))
            {
                return unchecked((int)processId);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceWarning($"[MCP] Unable to read the pipe client PID: {ex.Message}");
        }

        return null;
    }

    private static async Task SafeAwaitAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected.
        }
    }

    private void SetRole(McpPipeHostRole role)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _role != role;
            _role = role;
        }

        if (changed)
        {
            try
            {
                RoleChanged?.Invoke(this, role);
            }
            catch (Exception ex)
            {
                // A throwing subscriber must never kill the accept loop or StopAsync.
                Trace.TraceWarning($"[MCP] RoleChanged subscriber failed: {ex.Message}");
            }
        }
    }

    private void RaiseConnectionAccepted(McpConnectionContext context)
    {
        try
        {
            ConnectionAccepted?.Invoke(this, context);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[MCP] ConnectionAccepted subscriber failed: {ex.Message}");
        }
    }

    private void SignalListening()
    {
        TaskCompletionSource signal;
        lock (_stateLock)
        {
            signal = _listeningSignal;
        }

        signal.TrySetResult();
    }

    private void SignalElectionSettled()
    {
        TaskCompletionSource signal;
        lock (_stateLock)
        {
            signal = _electionSettledSignal;
        }

        signal.TrySetResult();
    }

    private static TaskCompletionSource CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
