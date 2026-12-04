using System.Net.Sockets;
using System.Threading.Channels;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Per-client read/write loops and the single memoized teardown task for the TCP server endpoint.
/// </summary>
internal sealed partial class TcpServerForwardEndpoint
{
    private async Task RunClientReadLoopAsync(TcpClientConnection connection, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                int received;
                try
                {
                    received = await connection.Socket
                        .ReceiveAsync(connection.Buffer.AsMemory(), SocketFlags.None, ct)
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
                    // Zero-copy discard: the socket is still drained so EOF/reset is observed promptly.
                    Interlocked.Add(ref _suppressedInbound, received);
                    NotifySnapshotThrottled();
                    continue;
                }

                var owned = connection.Buffer.AsSpan(0, received).ToArray();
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
            // A client read failure never faults the listener; teardown frees the slot.
        }
        finally
        {
            ScheduleTeardown(connection);
        }
    }

    private async Task RunClientWriteLoopAsync(TcpClientConnection connection, CancellationToken ct)
    {
        try
        {
            while (await connection.Egress.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (connection.Egress.Reader.TryRead(out var payload))
                {
                    await connection.Socket.SendAsync(payload, SocketFlags.None, ct).ConfigureAwait(false);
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
            // Teardown closed the socket.
        }
        catch (SocketException)
        {
            // Peer reset: teardown frees the slot.
        }
        catch (Exception)
        {
            // Never fault the tracked loop.
        }
        finally
        {
            ScheduleTeardown(connection);
        }
    }

    private void ScheduleTeardown(TcpClientConnection connection)
    {
        lock (_clientsLock)
        {
            if (connection.TeardownScheduled)
            {
                return;
            }

            connection.TeardownScheduled = true;

            // The body starts with Task.Yield, so its synchronous prefix never runs inside this lock.
            var teardownTask = RunConnectionTeardownAsync(connection);
            connection.TeardownTask = teardownTask;
            _teardownTasks.Add(teardownTask);
        }
    }

    private async Task RunConnectionTeardownAsync(TcpClientConnection connection)
    {
        await Task.Yield();

        ForwardRuleSnapshot? snapshotToRaise = null;
        var stateChanged = false;

        try
        {
            // 1. Remove from the active table first so the pump stops writing to this connection.
            lock (_clientsLock)
            {
                _clients.Remove(connection.Id);
            }

            // 2. Cancel first so neither loop attempts a send/write onto the dying socket.
            TryCancel(connection.Cts);

            // 3. Complete the writer and close the socket.
            connection.Egress.Writer.TryComplete();
            ShutdownAndDispose(connection.Socket);

            // 4. Await both loops from outside them, observing every exception. Waiting for the
            //    start signal closes the window where a synchronously-failing read loop could
            //    schedule teardown before the write-loop task was assigned.
            await connection.LoopsStarted.Task.ConfigureAwait(false);
            await AwaitLoopsAsync(connection.ReadLoopTask, connection.WriteLoopTask).ConfigureAwait(false);

            // 5. Dispose the client CTS strictly after both loops have exited.
            connection.Cts.Dispose();
        }
        catch (Exception)
        {
            // Teardown is the final observer: it always completes without faulting.
        }
        finally
        {
            lock (_clientsLock)
            {
                if (connection.TeardownTask is { } teardownTask)
                {
                    _teardownTasks.Remove(teardownTask);
                }

                if (Volatile.Read(ref _stopRequested) == 0
                    && _state == ForwardRuleState.Connected
                    && _clients.Count == 0)
                {
                    SetStateLocked(ForwardRuleState.Listening);
                    stateChanged = true;
                    snapshotToRaise = CreateSnapshotLocked();
                }
            }

            if (stateChanged)
            {
                InvokeSnapshotChangedSafe(snapshotToRaise!.Value);
            }
        }
    }


    private sealed class TcpClientConnection
    {
        internal TcpClientConnection(
            long id,
            Socket socket,
            CancellationTokenSource cts,
            Channel<ReadOnlyMemory<byte>> egress)
        {
            Id = id;
            Socket = socket;
            Cts = cts;
            Egress = egress;
            Buffer = new byte[ForwardingLimits.ReceiveBufferBytes];
            LoopsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal long Id { get; }

        internal Socket Socket { get; }

        internal CancellationTokenSource Cts { get; }

        internal Channel<ReadOnlyMemory<byte>> Egress { get; }

        internal byte[] Buffer { get; }

        internal TaskCompletionSource LoopsStarted { get; }

        internal Task ReadLoopTask { get; set; } = Task.CompletedTask;

        internal Task WriteLoopTask { get; set; } = Task.CompletedTask;

        internal Task? TeardownTask { get; set; }

        internal bool TeardownScheduled { get; set; }

        internal bool TryEnqueue(ReadOnlyMemory<byte> payload) => Egress.Writer.TryWrite(payload);
    }
}
