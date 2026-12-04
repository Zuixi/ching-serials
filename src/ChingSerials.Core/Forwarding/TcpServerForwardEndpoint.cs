using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Threading.Channels;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// TCP listener endpoint: binds the rule's exact <see cref="ForwardRule.BindHost"/> address family,
/// broadcasts serial frames to every attached client, and (in bidirectional mode) relays client
/// bytes through the engine's inbound gate. See Spec 12 sections 3.4.1, 4.2.1 and 5.2.
/// </summary>
internal sealed partial class TcpServerForwardEndpoint : IForwardEndpoint
{
    private const int ListenBacklog = 32;

    private readonly ForwardRule _rule;
    private readonly ForwardInboundAsync _onInbound;
    private readonly Action<ForwardRuleSnapshot> _onSnapshotChanged;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _ruleCts = new();
    private readonly Lock _clientsLock = new();
    private readonly Dictionary<long, TcpClientConnection> _clients = [];
    private readonly HashSet<Task> _teardownTasks = [];

    private Socket? _listener;
    private Task? _acceptLoopTask;
    private Task? _stopTask;
    private long _nextClientId;
    private long _bytesSerialToNetwork;
    private long _bytesNetworkToSerial;
    private long _droppedOutbound;
    private long _suppressedInbound;
    private long _inboundWriteFailures;
    private long _clientsAccepted;
    private long _clientsRejected;
    private long _lastThrottledNotifyTimestamp;
    private ForwardRuleState _state = ForwardRuleState.Stopped;
    private int? _boundPort;
    private string? _lastErrorKey;
    private DateTimeOffset? _lastStateChangeUtc;
    private int _started;
    private int _stopRequested;
    private int _disposed;

    internal TcpServerForwardEndpoint(
        ForwardRule rule,
        ForwardInboundAsync onInbound,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(onInbound);
        ArgumentNullException.ThrowIfNull(onSnapshotChanged);

        _rule = rule;
        _onInbound = onInbound;
        _onSnapshotChanged = onSnapshotChanged;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastStateChangeUtc = _timeProvider.GetUtcNow();
    }

    public string RuleId => _rule.Id;

    public bool MirrorLocalTx => _rule.MirrorLocalTx;

    public ForwardRuleSnapshot Snapshot
    {
        get
        {
            lock (_clientsLock)
            {
                return CreateSnapshotLocked();
            }
        }
    }

    /// <summary>Number of live client connections, for leak assertions.</summary>
    internal int ActiveClientCountSnapshot
    {
        get
        {
            lock (_clientsLock)
            {
                return _clients.Count;
            }
        }
    }

    /// <summary>Number of in-flight per-client teardown tasks, for leak assertions.</summary>
    internal int InFlightTeardownTaskCount
    {
        get
        {
            lock (_clientsLock)
            {
                return _teardownTasks.Count;
            }
        }
    }

    /// <summary>Exposes DualMode of the live listener socket so tests can verify single-stack binding.</summary>
    internal bool? ListenerDualModeSnapshot
    {
        get
        {
            lock (_clientsLock)
            {
                return _listener is { AddressFamily: AddressFamily.InterNetworkV6 } v6Listener
                    ? v6Listener.DualMode
                    : null;
            }
        }
    }

    public Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Interlocked.Exchange(ref _started, 1) != 0 || Volatile.Read(ref _stopRequested) != 0)
        {
            return Task.CompletedTask;
        }

        if (!IPAddress.TryParse(_rule.BindHost?.Trim(), out var address))
        {
            FaultWithBindFailure();
            return Task.CompletedTask;
        }

        Socket? listener = null;
        try
        {
            listener = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                listener.DualMode = false;
            }

            listener.Bind(new IPEndPoint(address, _rule.ListenPort));
            listener.Listen(ListenBacklog);

            var boundPort = ((IPEndPoint)listener.LocalEndPoint!).Port;

            ForwardRuleSnapshot snapshot;
            CancellationToken ruleToken;
            lock (_clientsLock)
            {
                if (Volatile.Read(ref _stopRequested) != 0)
                {
                    listener.Dispose();
                    return Task.CompletedTask;
                }

                _listener = listener;
                _boundPort = boundPort;
                ruleToken = _ruleCts.Token;
                SetStateLocked(ForwardRuleState.Listening);
                snapshot = CreateSnapshotLocked();
            }

            // Publish the listening state before the accept loop can race a Connected snapshot.
            InvokeSnapshotChangedSafe(snapshot);

            lock (_clientsLock)
            {
                if (Volatile.Read(ref _stopRequested) != 0)
                {
                    return Task.CompletedTask;
                }

                _acceptLoopTask = RunAcceptLoopAsync(ruleToken);
            }
        }
        catch (Exception ex) when (ex is SocketException or SecurityException or ArgumentException)
        {
            listener?.Dispose();
            FaultWithBindFailure();
        }

        return Task.CompletedTask;
    }

    /// <summary>Non-blocking broadcast to every live client. Never awaits and never blocks.</summary>
    public void EnqueueOutbound(ReadOnlyMemory<byte> payload)
    {
        lock (_clientsLock)
        {
            foreach (var connection in _clients.Values)
            {
                connection.TryEnqueue(payload);
            }
        }
    }

    public Task StopAsync(CancellationToken ct)
    {
        lock (_clientsLock)
        {
            // The first caller owns the stop; concurrent callers await the same task.
            _stopTask ??= StopCoreAsync(ct);
        }

        return _stopTask;
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket accepted;
                try
                {
                    var listener = Volatile.Read(ref _listener);
                    if (listener is null)
                    {
                        return;
                    }

                    accepted = await listener.AcceptAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException)
                {
                    MarkFaulted(ForwardRuleValidator.ErrorBindFailed);
                    return;
                }

                AcceptClient(accepted, ct);
            }
        }
        catch (Exception)
        {
            // The accept loop must never fault its tracked task; a listener failure is a rule fault.
            MarkFaulted(ForwardRuleValidator.ErrorBindFailed);
        }
    }

    private void AcceptClient(Socket accepted, CancellationToken ruleToken)
    {
        try
        {
            ForwardSocketOptions.ApplyTcpSocketOptions(accepted);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            accepted.Dispose();
            return;
        }

        TcpClientConnection? connection = null;
        ForwardRuleSnapshot? snapshotToRaise = null;
        var rejected = false;

        lock (_clientsLock)
        {
            if (Volatile.Read(ref _stopRequested) != 0 || _state == ForwardRuleState.Faulted)
            {
                accepted.Dispose();
                return;
            }

            var maxClients = Math.Clamp(_rule.MaxClients, 1, ForwardingLimits.HardMaxClients);
            if (_clients.Count >= maxClients)
            {
                accepted.Dispose();
                Interlocked.Increment(ref _clientsRejected);
                rejected = true;
                snapshotToRaise = CreateSnapshotLocked();
            }
            else
            {
                var id = ++_nextClientId;
                connection = new TcpClientConnection(
                    id,
                    accepted,
                    CancellationTokenSource.CreateLinkedTokenSource(ruleToken),
                    CreateEgressChannel());
                _clients.Add(id, connection);
                Interlocked.Increment(ref _clientsAccepted);
                SetStateLocked(ForwardRuleState.Connected);
                snapshotToRaise = CreateSnapshotLocked();
            }
        }

        if (rejected)
        {
            InvokeSnapshotChangedSafe(snapshotToRaise!.Value);
            return;
        }

        if (connection is null)
        {
            return;
        }

        InvokeSnapshotChangedSafe(snapshotToRaise!.Value);

        StartClientLoops(connection);
    }

    private Channel<ReadOnlyMemory<byte>> CreateEgressChannel() =>
        Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(ForwardingLimits.EndpointEgressCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false,
            },
            itemDropped: _ => Interlocked.Increment(ref _droppedOutbound));

    private void StartClientLoops(TcpClientConnection connection)
    {
        // Capture the token before a loop can complete synchronously and schedule teardown.
        var token = connection.Cts.Token;
        try
        {
            connection.ReadLoopTask = RunClientReadLoopAsync(connection, token);
            connection.WriteLoopTask = RunClientWriteLoopAsync(connection, token);
        }
        finally
        {
            // The teardown task awaits this before it reads either loop task or disposes the CTS.
            connection.LoopsStarted.TrySetResult();
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        await Task.Yield();

        Volatile.Write(ref _stopRequested, 1);
        TryCancel(_ruleCts);

        Socket? listener;
        TcpClientConnection[] clients;
        lock (_clientsLock)
        {
            listener = _listener;
            _listener = null;
            clients = [.. _clients.Values];
        }

        // Dispose the listener first: this releases the OS port immediately and unblocks AcceptAsync.
        listener?.Dispose();

        foreach (var connection in clients)
        {
            ScheduleTeardown(connection);
        }

        // Bounded wait: one grace period, then force-close survivors, then one more bounded await.
        for (var pass = 0; pass < 2; pass++)
        {
            var pending = SnapshotPendingTasks();
            if (pending.Length == 0)
            {
                break;
            }

            var all = Task.WhenAll(pending);
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var completed = await Task.WhenAny(
                all,
                Task.Delay(TimeSpan.FromMilliseconds(ForwardingLimits.TeardownGraceMs), delayCts.Token))
                .ConfigureAwait(false);
            delayCts.Cancel();

            if (ReferenceEquals(completed, all))
            {
                await AwaitLoopsAsync(all).ConfigureAwait(false);
                break;
            }

            if (pass == 0)
            {
                TcpClientConnection[] survivors;
                lock (_clientsLock)
                {
                    survivors = [.. _clients.Values];
                }

                foreach (var connection in survivors)
                {
                    TryCancel(connection.Cts);
                    ShutdownAndDispose(connection.Socket);
                }
            }
        }

        var acceptLoop = Volatile.Read(ref _acceptLoopTask);
        if (acceptLoop is not null)
        {
            await AwaitLoopsAsync(acceptLoop).ConfigureAwait(false);
        }

        _ruleCts.Dispose();

        ForwardRuleSnapshot snapshot;
        lock (_clientsLock)
        {
            SetStateLocked(ForwardRuleState.Stopped);
            snapshot = CreateSnapshotLocked();
        }

        InvokeSnapshotChangedSafe(snapshot);
    }

    private Task[] SnapshotPendingTasks()
    {
        lock (_clientsLock)
        {
            var tasks = new List<Task>(_teardownTasks.Count + 1);
            tasks.AddRange(_teardownTasks);
            if (_acceptLoopTask is { } acceptLoop)
            {
                tasks.Add(acceptLoop);
            }

            return [.. tasks];
        }
    }

    private void MarkFaulted(string errorKey)
    {
        Socket? listenerToDispose;
        TcpClientConnection[] activeClients;
        ForwardRuleSnapshot snapshot;
        lock (_clientsLock)
        {
            if (Volatile.Read(ref _stopRequested) != 0 || _state == ForwardRuleState.Faulted)
            {
                return;
            }

            listenerToDispose = _listener;
            _listener = null;
            _boundPort = null;
            activeClients = [.. _clients.Values];
            SetStateLocked(ForwardRuleState.Faulted, errorKey);
            snapshot = CreateSnapshotLocked();
        }

        listenerToDispose?.Dispose();
        TryCancel(_ruleCts);
        foreach (var connection in activeClients)
        {
            ScheduleTeardown(connection);
        }

        InvokeSnapshotChangedSafe(snapshot);
    }

    private void FaultWithBindFailure()
    {
        ForwardRuleSnapshot snapshot;
        lock (_clientsLock)
        {
            SetStateLocked(ForwardRuleState.Faulted, ForwardRuleValidator.ErrorBindFailed);
            snapshot = CreateSnapshotLocked();
        }

        InvokeSnapshotChangedSafe(snapshot);
    }

    private void NotifySnapshot()
    {
        ForwardRuleSnapshot snapshot;
        lock (_clientsLock)
        {
            snapshot = CreateSnapshotLocked();
        }

        InvokeSnapshotChangedSafe(snapshot);
    }

    private void InvokeSnapshotChangedSafe(ForwardRuleSnapshot snapshot)
    {
        try
        {
            _onSnapshotChanged(snapshot);
        }
        catch (Exception)
        {
            // Observer failures must never break listener loops, teardown, or StopAsync.
        }
    }

    private void NotifySnapshotThrottled()
    {
        var timestamp = _timeProvider.GetTimestamp();
        var previous = Interlocked.Read(ref _lastThrottledNotifyTimestamp);
        if (previous != 0
            && _timeProvider.GetElapsedTime(previous, timestamp)
                < TimeSpan.FromMilliseconds(ForwardingLimits.StatusThrottleMs))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastThrottledNotifyTimestamp, timestamp, previous) == previous)
        {
            NotifySnapshot();
        }
    }

    private ForwardRuleSnapshot CreateSnapshotLocked() => new(
        _rule.Id,
        _rule.Mode,
        _state,
        _boundPort,
        _clients.Count,
        UdpPeerCount: 0,
        Interlocked.Read(ref _bytesSerialToNetwork),
        Interlocked.Read(ref _bytesNetworkToSerial),
        Interlocked.Read(ref _droppedOutbound),
        Interlocked.Read(ref _suppressedInbound),
        Interlocked.Read(ref _inboundWriteFailures),
        Interlocked.Read(ref _clientsAccepted),
        Interlocked.Read(ref _clientsRejected),
        _lastErrorKey,
        _lastStateChangeUtc);

    private void SetStateLocked(ForwardRuleState state, string? errorKey = null)
    {
        _state = state;
        _lastErrorKey = errorKey;
        if (state is ForwardRuleState.Stopped or ForwardRuleState.Faulted)
        {
            _boundPort = null;
        }

        _lastStateChangeUtc = _timeProvider.GetUtcNow();
    }

    private static async Task AwaitLoopsAsync(params Task[] loops)
    {
        try
        {
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Loops are already wrapped; this is the final observation point.
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down.
        }
    }

    private static void ShutdownAndDispose(Socket? socket)
    {
        if (socket is null)
        {
            return;
        }

        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception)
        {
            // Not connected / already closed.
        }

        try
        {
            socket.Dispose();
        }
        catch (Exception)
        {
            // Already disposed.
        }
    }
}
