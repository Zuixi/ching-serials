using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// A UDP endpoint actor. One socket is always bound to the rule's exact <c>BindHost:ListenPort</c>
/// (an ephemeral port when <c>ListenPort == 0</c>); there is no implicit <see cref="IPAddress.Any"/>
/// bind. The socket serves both directions: inbound datagrams feed the shared inbound write gate and
/// outbound serial frames are split into datagrams sent to the learned reply-to peers and/or the
/// configured unicast target.
/// </summary>
internal sealed class UdpForwardEndpoint : IForwardEndpoint
{
    private readonly ForwardRule _rule;
    private readonly ForwardInboundAsync _onInbound;
    private readonly Action<ForwardRuleSnapshot> _onSnapshotChanged;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<ReadOnlyMemory<byte>> _egress;
    private readonly Lock _stateLock = new();
    private readonly Lock _stopGate = new();
    private readonly CancellationTokenSource _ruleCts = new();
    private readonly UdpPeerRegistry? _peers;

    private Socket? _socket;
    private IPEndPoint? _unicastTarget;
    private IPEndPoint[] _singleTargetTargets = [];
    private Task? _receiveTask;
    private Task? _writeTask;
    private Task? _stopTask;
    private long _lastThrottledNotifyTimestamp;
    private int _started;
    private int _stopRequested;
    private int _disposed;
    private int? _boundPort;
    private ForwardRuleState _state = ForwardRuleState.Stopped;
    private string? _lastErrorKey;
    private DateTimeOffset? _lastStateChangeUtc;
    private long _bytesSerialToNetwork;
    private long _bytesNetworkToSerial;
    private long _droppedOutbound;
    private long _suppressedInbound;
    private long _inboundWriteFailures;

    internal UdpForwardEndpoint(
        ForwardRule rule,
        ForwardInboundAsync onInbound,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        _rule = rule;
        _onInbound = onInbound ?? throw new ArgumentNullException(nameof(onInbound));
        _onSnapshotChanged = onSnapshotChanged ?? throw new ArgumentNullException(nameof(onSnapshotChanged));
        _timeProvider = timeProvider ?? TimeProvider.System;

        _egress = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(ForwardingLimits.EndpointEgressCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false,
            },
            itemDropped: _ => Interlocked.Increment(ref _droppedOutbound));

        // Passive reply-to learning is active for a passive-only rule (no unicast target) or a
        // hybrid rule with a real passive port. A unicast-only rule (remote target, ephemeral port)
        // never adopts reply peers as send targets.
        var passivePeersEnabled = string.IsNullOrWhiteSpace(_rule.RemoteHost) || _rule.ListenPort > 0;
        if (passivePeersEnabled)
        {
            _peers = new UdpPeerRegistry(
                TimeSpan.FromSeconds(_rule.UdpPeerIdleTtlSeconds),
                _timeProvider);
        }
    }

    public string RuleId => _rule.Id;

    public bool MirrorLocalTx => _rule.MirrorLocalTx;

    /// <summary>Exposes the bound endpoint to tests so loopback binding can be asserted exactly.</summary>
    internal IPEndPoint? LocalEndPointForTests => _socket?.LocalEndPoint as IPEndPoint;

    public ForwardRuleSnapshot Snapshot => BuildSnapshot();

    public Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Interlocked.Exchange(ref _started, 1) != 0 || Volatile.Read(ref _stopRequested) != 0)
        {
            return Task.CompletedTask;
        }

        IPAddress bindAddress;
        try
        {
            bindAddress = IPAddress.Parse(_rule.BindHost?.Trim() ?? string.Empty);
        }
        catch (FormatException)
        {
            SetFaulted(ForwardRuleValidator.ErrorBindFailed);
            return Task.CompletedTask;
        }

        Socket? socket = null;
        try
        {
            socket = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            if (bindAddress.AddressFamily == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = false;
            }

            ForwardSocketOptions.DisableUdpConnectionReset(socket);
            socket.Bind(new IPEndPoint(bindAddress, _rule.ListenPort));
        }
        catch (SocketException)
        {
            socket?.Dispose();
            SetFaulted(ForwardRuleValidator.ErrorBindFailed);
            return Task.CompletedTask;
        }
        catch (ArgumentException)
        {
            socket?.Dispose();
            SetFaulted(ForwardRuleValidator.ErrorBindFailed);
            return Task.CompletedTask;
        }

        _socket = socket;
        CancellationToken ruleToken;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _stopRequested) != 0)
            {
                _socket = null;
                socket.Dispose();
                return Task.CompletedTask;
            }

            _boundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            ruleToken = _ruleCts.Token;
        }

        var requiresUnicastTarget = !string.IsNullOrWhiteSpace(_rule.RemoteHost);
        var needsAsyncDns = false;
        if (requiresUnicastTarget)
        {
            if (IPAddress.TryParse(_rule.RemoteHost, out var literal))
            {
                if (literal.AddressFamily != bindAddress.AddressFamily)
                {
                    _socket = null;
                    socket.Dispose();
                    SetFaulted(ForwardRuleValidator.ErrorConnectFailed);
                    return Task.CompletedTask;
                }

                var target = new IPEndPoint(literal, _rule.RemotePort!.Value);
                _unicastTarget = target;
                _singleTargetTargets = [target];
                SetState(ForwardRuleState.Connected);
            }
            else
            {
                // Defer hostname DNS off StartAsync so slow resolvers never block _lifecycleLock.
                needsAsyncDns = true;
                SetState(ForwardRuleState.Connecting);
            }
        }
        else
        {
            SetState(ForwardRuleState.Listening);
        }

        _receiveTask = RunReceiveLoopAsync(socket, ruleToken);
        _writeTask = RunWriteLoopAsync(socket, bindAddress.AddressFamily, needsAsyncDns, ruleToken);
        return Task.CompletedTask;
    }

    public void EnqueueOutbound(ReadOnlyMemory<byte> payload) => _egress.Writer.TryWrite(payload);

    public Task StopAsync(CancellationToken ct)
    {
        lock (_stopGate)
        {
            return _stopTask ??= StopCoreAsync();
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return new(StopAsync(CancellationToken.None));
    }

    private async Task<IPEndPoint?> ResolveUnicastTargetAsync(
        AddressFamily socketAddressFamily,
        CancellationToken ct)
    {
        var host = _rule.RemoteHost!;
        var port = _rule.RemotePort!.Value;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }

        foreach (var address in addresses)
        {
            if (address.AddressFamily == socketAddressFamily)
            {
                return new IPEndPoint(address, port);
            }
        }

        return null;
    }

    private async Task RunReceiveLoopAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[ForwardingLimits.ReceiveBufferBytes];
        EndPoint anyRemote = socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, anyRemote, ct)
                        .ConfigureAwait(false);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // ICMP Port Unreachable from an earlier send (WSAECONNRESET / 10054).
                    continue;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
                {
                    // The datagram exceeded the 4096-byte buffer (WSAEMSGSIZE / 10040 on Windows).
                    // Count a conservative lower bound and keep the loop alive.
                    Interlocked.Add(ref _suppressedInbound, ForwardingLimits.ReceiveBufferBytes);
                    RaiseSnapshot();
                    continue;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    FaultAndCloseSocket(ForwardRuleValidator.ErrorConnectFailed);
                    return;
                }

                var receivedBytes = result.ReceivedBytes;
                var peerAddedOrChanged = false;
                if (result.RemoteEndPoint is IPEndPoint peer && _peers is not null)
                {
                    peerAddedOrChanged = _peers.RecordOrRefresh(peer);
                }

                if (receivedBytes > 0)
                {
                    await ProcessInboundAsync(buffer, receivedBytes, ct).ConfigureAwait(false);
                }

                if (peerAddedOrChanged)
                {
                    RaiseSnapshot();
                }
                else
                {
                    NotifySnapshotThrottled();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception)
        {
            FaultAndCloseSocket(ForwardRuleValidator.ErrorConnectFailed);
        }
    }

    private async ValueTask ProcessInboundAsync(byte[] buffer, int receivedBytes, CancellationToken ct)
    {
        if (_rule.Direction == ForwardDirection.SerialToNetworkOnly)
        {
            Interlocked.Add(ref _suppressedInbound, receivedBytes);
            return;
        }

        // Owned copy of exactly n bytes: the reusable receive buffer is never retained by a
        // DataFrame or by an in-flight write.
        var owned = buffer.AsSpan(0, receivedBytes).ToArray();
        InboundWriteOutcome outcome;
        try
        {
            outcome = await _onInbound(_rule, owned, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            outcome = InboundWriteOutcome.Failed;
        }

        switch (outcome)
        {
            case InboundWriteOutcome.Written:
                Interlocked.Add(ref _bytesNetworkToSerial, receivedBytes);
                break;
            case InboundWriteOutcome.Suppressed:
                Interlocked.Add(ref _suppressedInbound, receivedBytes);
                break;
            default:
                Interlocked.Increment(ref _inboundWriteFailures);
                break;
        }
    }

    private async Task RunWriteLoopAsync(
        Socket socket,
        AddressFamily socketAddressFamily,
        bool requiresUnicastTarget,
        CancellationToken ct)
    {
        try
        {
            if (requiresUnicastTarget)
            {
                IPEndPoint? target;
                try
                {
                    target = await ResolveUnicastTargetAsync(socketAddressFamily, ct).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    FaultAndCloseSocket(ForwardRuleValidator.ErrorConnectFailed);
                    return;
                }

                if (target is null)
                {
                    FaultAndCloseSocket(ForwardRuleValidator.ErrorConnectFailed);
                    return;
                }

                _unicastTarget = target;
                _singleTargetTargets = [target];
                SetState(ForwardRuleState.Connected);
            }

            await foreach (var payload in _egress.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (payload.IsEmpty)
                {
                    continue;
                }

                var targets = GetTargets();
                if (targets.Length == 0)
                {
                    continue;
                }

                await SendPayloadAsync(socket, payload, targets, ct).ConfigureAwait(false);
                NotifySnapshotThrottled();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Socket torn down by StopAsync.
        }
        catch (Exception)
        {
            FaultAndCloseSocket(ForwardRuleValidator.ErrorConnectFailed);
        }
    }

    private IPEndPoint[] GetTargets()
    {
        if (_peers is not null)
        {
            return _peers.GetTargetsSnapshot(_unicastTarget);
        }

        return _singleTargetTargets;
    }

    private async Task SendPayloadAsync(
        Socket socket,
        ReadOnlyMemory<byte> payload,
        IPEndPoint[] targets,
        CancellationToken ct)
    {
        var offset = 0;
        while (offset < payload.Length)
        {
            var length = Math.Min(ForwardingLimits.MaxOutboundDatagramBytes, payload.Length - offset);
            var datagram = payload.Slice(offset, length);
            var sentToAnyTarget = false;

            foreach (var target in targets)
            {
                try
                {
                    await socket.SendToAsync(datagram, SocketFlags.None, target, ct).ConfigureAwait(false);
                    sentToAnyTarget = true;
                }
                catch (SocketException)
                {
                    // Transient send failure (port/host unreachable, transient network error):
                    // tolerate per target and keep the write loop alive.
                }
                catch (ArgumentException)
                {
                    // Address-family mismatch for this target; skip it.
                }
            }

            if (sentToAnyTarget)
            {
                Interlocked.Add(ref _bytesSerialToNetwork, length);
            }

            offset += length;
        }
    }

    private async Task StopCoreAsync()
    {
        Volatile.Write(ref _stopRequested, 1);
        CancelRuleToken();
        var socket = Interlocked.Exchange(ref _socket, null);
        socket?.Dispose();
        _egress.Writer.TryComplete();

        var loops = new List<Task>(2);
        if (_receiveTask is not null)
        {
            loops.Add(_receiveTask);
        }

        if (_writeTask is not null)
        {
            loops.Add(_writeTask);
        }

        if (loops.Count > 0)
        {
            var all = Task.WhenAll(loops);
            using var graceCts = new CancellationTokenSource();
            var grace = Task.Delay(TimeSpan.FromMilliseconds(ForwardingLimits.TeardownGraceMs), graceCts.Token);
            var completed = await Task.WhenAny(all, grace).ConfigureAwait(false);
            graceCts.Cancel();
            if (!ReferenceEquals(completed, all))
            {
                // Force-abort the already-disposed socket and bound the trailing wait so tab close cannot hang.
                socket?.Dispose();
                using var finalGraceCts = new CancellationTokenSource();
                var finalGrace = Task.Delay(TimeSpan.FromMilliseconds(ForwardingLimits.TeardownGraceMs), finalGraceCts.Token);
                await Task.WhenAny(all, finalGrace).ConfigureAwait(false);
                finalGraceCts.Cancel();
            }

            if (all.IsCompleted)
            {
                try
                {
                    await all.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Cancellation and a socket already torn down are both normal shutdown paths.
                }
            }
            else
            {
                _ = all.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        lock (_stateLock)
        {
            _state = ForwardRuleState.Stopped;
            _lastErrorKey = null;
            _boundPort = null;
            _lastStateChangeUtc = _timeProvider.GetUtcNow();
        }

        _ruleCts.Dispose();
        RaiseSnapshot();
    }

    private void CancelRuleToken()
    {
        try
        {
            _ruleCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }
    }

    private void SetState(ForwardRuleState state)
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _stopRequested) != 0)
            {
                return;
            }

            _state = state;
            _lastErrorKey = null;
            _lastStateChangeUtc = _timeProvider.GetUtcNow();
        }

        RaiseSnapshot();
    }

    private void FaultAndCloseSocket(string errorKey)
    {
        CancelRuleToken();
        var active = Interlocked.Exchange(ref _socket, null);
        active?.Dispose();
        _egress.Writer.TryComplete();
        SetFaulted(errorKey);
    }

    private void SetFaulted(string errorKey)
    {
        lock (_stateLock)
        {
            _state = ForwardRuleState.Faulted;
            _lastErrorKey = errorKey;
            _boundPort = null;
            _lastStateChangeUtc = _timeProvider.GetUtcNow();
        }

        RaiseSnapshot();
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
            RaiseSnapshot();
        }
    }

    private void RaiseSnapshot()
    {
        ForwardRuleSnapshot snapshot;
        try
        {
            snapshot = BuildSnapshot();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            _onSnapshotChanged(snapshot);
        }
        catch (Exception)
        {
            // The callback belongs to the engine; a bug there must never kill a socket loop.
        }
    }

    private ForwardRuleSnapshot BuildSnapshot()
    {
        int? boundPort;
        ForwardRuleState state;
        string? lastErrorKey;
        DateTimeOffset? lastStateChangeUtc;
        lock (_stateLock)
        {
            boundPort = _boundPort;
            state = _state;
            lastErrorKey = _lastErrorKey;
            lastStateChangeUtc = _lastStateChangeUtc;
        }

        return new ForwardRuleSnapshot(
            RuleId: _rule.Id,
            Mode: _rule.Mode,
            State: state,
            BoundPort: boundPort,
            ActiveClients: 0,
            UdpPeerCount: _peers?.Count ?? 0,
            BytesSerialToNetwork: Interlocked.Read(ref _bytesSerialToNetwork),
            BytesNetworkToSerial: Interlocked.Read(ref _bytesNetworkToSerial),
            DroppedOutbound: Interlocked.Read(ref _droppedOutbound),
            SuppressedInbound: Interlocked.Read(ref _suppressedInbound),
            InboundWriteFailures: Interlocked.Read(ref _inboundWriteFailures),
            ClientsAccepted: 0,
            ClientsRejected: 0,
            LastErrorKey: lastErrorKey,
            LastStateChangeUtc: lastStateChangeUtc);
    }
}
