using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Outbound TCP dialer endpoint: re-resolves and dials <see cref="ForwardRule.RemoteHost"/> on every
/// attempt, streams serial frames through one bounded egress channel, and retries with a
/// deterministic capped exponential backoff. See Spec 12 sections 3.4.2, 4.2 and 5.2.
/// </summary>
internal sealed class TcpClientForwardEndpoint : IForwardEndpoint
{
    private readonly ForwardRule _rule;
    private readonly ForwardInboundAsync _onInbound;
    private readonly Action<ForwardRuleSnapshot> _onSnapshotChanged;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _ruleCts = new();
    private readonly Channel<ReadOnlyMemory<byte>> _egress;
    private readonly Lock _stateLock = new();
    private readonly byte[] _buffer = new byte[ForwardingLimits.ReceiveBufferBytes];

    private Socket? _activeSocket;
    private Task? _dialLoopTask;
    private Task? _stopTask;
    private long _bytesSerialToNetwork;
    private long _bytesNetworkToSerial;
    private long _droppedOutbound;
    private long _suppressedInbound;
    private long _inboundWriteFailures;
    private long _clientsAccepted;
    private long _lastThrottledNotifyTimestamp;
    private long _dialAttempts;
    private ForwardRuleState _state = ForwardRuleState.Stopped;
    private string? _lastErrorKey;
    private DateTimeOffset? _lastStateChangeUtc;
    private int _started;
    private int _stopRequested;
    private int _disposed;

    internal TcpClientForwardEndpoint(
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

        _egress = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(ForwardingLimits.EndpointEgressCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false,
            },
            itemDropped: _ => Interlocked.Increment(ref _droppedOutbound));
    }

    public string RuleId => _rule.Id;

    public bool MirrorLocalTx => _rule.MirrorLocalTx;

    public ForwardRuleSnapshot Snapshot
    {
        get
        {
            lock (_stateLock)
            {
                return CreateSnapshotLocked();
            }
        }
    }

    /// <summary>Number of dial attempts, exposed for deterministic backoff assertions.</summary>
    internal int DialAttemptCount => (int)Interlocked.Read(ref _dialAttempts);

    /// <summary>The live dial socket, exposed so tests can assert the mandatory socket options.</summary>
    internal Socket? ActiveSocketSnapshot
    {
        get
        {
            lock (_stateLock)
            {
                return _activeSocket;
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

        var validation = ForwardRuleValidator.Validate(_rule);
        if (!validation.IsValid)
        {
            Transition(ForwardRuleState.Faulted, validation.ErrorKey);
            return Task.CompletedTask;
        }

        ForwardRuleSnapshot snapshot;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _stopRequested) != 0)
            {
                return Task.CompletedTask;
            }

            SetStateLocked(ForwardRuleState.Connecting);
            snapshot = CreateSnapshotLocked();
            _dialLoopTask = RunDialLoopAsync(_ruleCts.Token);
        }

        InvokeSnapshotChangedSafe(snapshot);
        return Task.CompletedTask;
    }

    /// <summary>Non-blocking enqueue; the channel drops its oldest item when full.</summary>
    public void EnqueueOutbound(ReadOnlyMemory<byte> payload) => _egress.Writer.TryWrite(payload);

    public Task StopAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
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

    private async Task RunDialLoopAsync(CancellationToken ct)
    {
        var backoffMs = ForwardingLimits.MinConnectBackoffMs;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket? socket = null;
                try
                {
                    Interlocked.Increment(ref _dialAttempts);
                    socket = await DialAsync(ct).ConfigureAwait(false);
                    ForwardSocketOptions.ApplyTcpSocketOptions(socket);

                    // Discard frames queued while disconnected so a newly dialed peer does not receive
                    // stale serial history before the live stream begins (Spec 12 §3.4.2 / §4.1).
                    while (_egress.Reader.TryRead(out _))
                    {
                        Interlocked.Increment(ref _droppedOutbound);
                    }

                    // A successful dial always restarts the backoff ladder at the minimum.
                    backoffMs = ForwardingLimits.MinConnectBackoffMs;
                    Interlocked.Increment(ref _clientsAccepted);
                    Transition(ForwardRuleState.Connected);

                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var readLoop = RunReadLoopAsync(socket, connCts.Token);
                    var writeLoop = RunWriteLoopAsync(socket, connCts.Token);

                    await Task.WhenAny(readLoop, writeLoop).ConfigureAwait(false);

                    // The connection is dead: stop both loops before disposing anything they use.
                    TryCancel(connCts);
                    ShutdownAndDispose(socket);
                    await AwaitLoopsAsync(readLoop, writeLoop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    // Any dial/session failure is transient: stay Connecting and retry.
                }
                finally
                {
                    if (socket is not null)
                    {
                        ClearActiveSocket(socket);
                        ShutdownAndDispose(socket);
                    }
                }

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                Transition(ForwardRuleState.Connecting, ForwardRuleValidator.ErrorConnectFailed);

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(backoffMs), _timeProvider, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                backoffMs = Math.Min(backoffMs * 2, ForwardingLimits.MaxConnectBackoffMs);
            }
        }
        catch (Exception)
        {
            // Never fault the tracked dial loop task.
        }
        finally
        {
            ClearActiveSocket(null);
        }
    }

    private async Task<Socket> DialAsync(CancellationToken ct)
    {
        var host = _rule.RemoteHost!;
        var port = _rule.RemotePort!.Value;

        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        Exception? lastError = null;
        var triedAny = false;

        foreach (var address in addresses)
        {
            if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            {
                continue;
            }

            triedAny = true;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            StoreActiveSocket(socket);

            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
                return socket;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ClearActiveSocket(socket);
                ShutdownAndDispose(socket);
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                ClearActiveSocket(socket);
                ShutdownAndDispose(socket);
            }
        }

        if (!triedAny || lastError is null)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        throw lastError;
    }

    private async Task RunReadLoopAsync(Socket socket, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                int received;
                try
                {
                    received = await socket.ReceiveAsync(_buffer.AsMemory(), SocketFlags.None, ct)
                        .ConfigureAwait(false);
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
                    return;
                }

                if (received == 0)
                {
                    return;
                }

                if (_rule.Direction == ForwardDirection.SerialToNetworkOnly)
                {
                    Interlocked.Add(ref _suppressedInbound, received);
                    NotifySnapshotThrottled();
                    continue;
                }

                var owned = _buffer.AsSpan(0, received).ToArray();
                InboundWriteOutcome outcome;
                try
                {
                    outcome = await _onInbound(_rule, owned, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _inboundWriteFailures);
                    NotifySnapshotThrottled();
                    continue;
                }

                switch (outcome)
                {
                    case InboundWriteOutcome.Written:
                        Interlocked.Add(ref _bytesNetworkToSerial, received);
                        break;
                    case InboundWriteOutcome.Suppressed:
                        Interlocked.Add(ref _suppressedInbound, received);
                        break;
                    default:
                        Interlocked.Increment(ref _inboundWriteFailures);
                        break;
                }

                NotifySnapshotThrottled();
            }
        }
        catch (Exception)
        {
            // The dial loop observes loop completion and reconnects.
        }
    }

    private async Task RunWriteLoopAsync(Socket socket, CancellationToken ct)
    {
        try
        {
            while (await _egress.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_egress.Reader.TryRead(out var payload))
                {
                    await socket.SendAsync(payload, SocketFlags.None, ct).ConfigureAwait(false);
                    Interlocked.Add(ref _bytesSerialToNetwork, payload.Length);
                    NotifySnapshotThrottled();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (ChannelClosedException)
        {
            // Normal shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Stop closed the socket.
        }
        catch (SocketException)
        {
            // Peer reset: the dial loop reconnects.
        }
        catch (Exception)
        {
            // Never fault the tracked loop.
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        await Task.Yield();

        Volatile.Write(ref _stopRequested, 1);
        TryCancel(_ruleCts);
        _egress.Writer.TryComplete();

        Socket? socket;
        Task? dialLoop;
        lock (_stateLock)
        {
            socket = _activeSocket;
            dialLoop = _dialLoopTask;
        }

        // Dispose the dial socket immediately: this unblocks ConnectAsync / SendAsync /
        // ReceiveAsync at once instead of waiting for the loops to notice cancellation.
        ShutdownAndDispose(socket);

        if (dialLoop is not null)
        {
            await AwaitWithGraceAsync(dialLoop, ct).ConfigureAwait(false);
        }

        _ruleCts.Dispose();

        ForwardRuleSnapshot snapshot;
        lock (_stateLock)
        {
            _activeSocket = null;
            SetStateLocked(ForwardRuleState.Stopped);
            snapshot = CreateSnapshotLocked();
        }

        InvokeSnapshotChangedSafe(snapshot);
    }

    private async Task AwaitWithGraceAsync(Task loop, CancellationToken ct)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                await loop.WaitAsync(
                    TimeSpan.FromMilliseconds(ForwardingLimits.TeardownGraceMs),
                    ct).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                Socket? socket;
                lock (_stateLock)
                {
                    socket = _activeSocket;
                }

                ShutdownAndDispose(socket);
            }
            catch (OperationCanceledException)
            {
                Socket? socket;
                lock (_stateLock)
                {
                    socket = _activeSocket;
                }

                ShutdownAndDispose(socket);
            }
        }
    }

    private void Transition(ForwardRuleState state, string? errorKey = null)
    {
        ForwardRuleSnapshot snapshot;
        var changed = false;

        lock (_stateLock)
        {
            if (_state != state || !string.Equals(_lastErrorKey, errorKey, StringComparison.Ordinal))
            {
                SetStateLocked(state, errorKey);
                changed = true;
            }

            snapshot = CreateSnapshotLocked();
        }

        if (changed)
        {
            InvokeSnapshotChangedSafe(snapshot);
        }
    }

    private void NotifySnapshot()
    {
        ForwardRuleSnapshot snapshot;
        lock (_stateLock)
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
            // Observer failures must never break the dial loop or StopAsync.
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
        BoundPort: null,
        ActiveClients: _state == ForwardRuleState.Connected ? 1 : 0,
        UdpPeerCount: 0,
        Interlocked.Read(ref _bytesSerialToNetwork),
        Interlocked.Read(ref _bytesNetworkToSerial),
        Interlocked.Read(ref _droppedOutbound),
        Interlocked.Read(ref _suppressedInbound),
        Interlocked.Read(ref _inboundWriteFailures),
        Interlocked.Read(ref _clientsAccepted),
        ClientsRejected: 0,
        _lastErrorKey,
        _lastStateChangeUtc);

    private void SetStateLocked(ForwardRuleState state, string? errorKey = null)
    {
        _state = state;
        _lastErrorKey = errorKey;
        _lastStateChangeUtc = _timeProvider.GetUtcNow();
    }

    private void StoreActiveSocket(Socket socket)
    {
        lock (_stateLock)
        {
            _activeSocket = socket;
        }
    }

    private void ClearActiveSocket(Socket? socket)
    {
        lock (_stateLock)
        {
            if (socket is null || ReferenceEquals(_activeSocket, socket))
            {
                _activeSocket = null;
            }
        }
    }

    private static async Task AwaitLoopsAsync(params Task[] loops)
    {
        try
        {
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The loops already swallow their own failures; this is the final observation point.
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
