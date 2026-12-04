using System.Net;
using System.Net.Sockets;
using ChingSerials.Core.Forwarding;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class TcpServerForwardEndpointTests
{
    private static readonly TimeSpan _defaultWait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task StartAsync_EphemeralPort_ReportsActualBoundPort()
    {
        var rule = CreateRule(listenPort: 0);
        await using var endpoint = CreateEndpoint(rule);

        await endpoint.StartAsync(CancellationToken.None);

        Assert.Equal(ForwardRuleState.Listening, endpoint.Snapshot.State);
        Assert.True(endpoint.Snapshot.BoundPort is > 0);
        Assert.Equal(0, endpoint.Snapshot.ActiveClients);
    }

    [Fact]
    public async Task EnqueueOutbound_BroadcastsToEveryConnectedClient()
    {
        await using var endpoint = CreateEndpoint(CreateRule());
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using var first = await ConnectAsync(port);
        using var second = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 2);

        var payload = new byte[] { 0x01, 0x02, 0x03, 0xFE, 0xFF };
        endpoint.EnqueueOutbound(payload);

        var receivedFirst = await ReadExactAsync(first.GetStream(), payload.Length, _defaultWait);
        var receivedSecond = await ReadExactAsync(second.GetStream(), payload.Length, _defaultWait);

        Assert.Equal(payload, receivedFirst);
        Assert.Equal(payload, receivedSecond);
        Assert.Equal(2, endpoint.Snapshot.ClientsAccepted);
        Assert.True(endpoint.Snapshot.BytesSerialToNetwork >= payload.Length * 2);
    }

    [Fact]
    public async Task AcceptClient_WhenMaxClientsReached_RejectsExtraSocketAndKeepsExistingClients()
    {
        await using var endpoint = CreateEndpoint(CreateRule(maxClients: 1));
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using var first = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 1);

        using var rejected = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ClientsRejected >= 1);

        Assert.Equal(1, endpoint.Snapshot.ActiveClients);
        Assert.True(await IsClosedBeforeTimeoutAsync(rejected.GetStream(), TimeSpan.FromSeconds(5)));

        var payload = new byte[] { 0x42, 0x43 };
        endpoint.EnqueueOutbound(payload);
        Assert.Equal(payload, await ReadExactAsync(first.GetStream(), payload.Length, _defaultWait));
    }

    [Fact]
    public async Task ClientEof_CancelsClientCtsWithoutDrainingQueuedFrames()
    {
        await using var endpoint = CreateEndpoint(CreateRule(maxClients: 1));
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        const int frameCount = ForwardingLimits.EndpointEgressCapacity;
        const int frameSize = 16_384;
        var frame = new byte[frameSize];

        using (var client = new TcpClient())
        {
            client.ReceiveBufferSize = 512;
            await client.ConnectAsync(IPAddress.Loopback, port, CancellationToken.None);
            await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 1);

            for (var i = 0; i < frameCount; i++)
            {
                endpoint.EnqueueOutbound(frame);
            }

            // Close immediately without reading: teardown must cancel the client CTS promptly
            // rather than draining every queued egress frame.
            client.Client.Shutdown(SocketShutdown.Both);
            client.Close();
        }

        await WaitUntilAsync(
            () => endpoint.ActiveClientCountSnapshot == 0
                && endpoint.InFlightTeardownTaskCount == 0,
            TimeSpan.FromSeconds(3),
            "Teardown should cancel the client CTS on EOF instead of draining the queue.");

        Assert.True(endpoint.Snapshot.BytesSerialToNetwork < frameCount * frameSize);
        Assert.Equal(ForwardRuleState.Listening, endpoint.Snapshot.State);
    }

    [Fact]
    public async Task SlowConsumer_DropsOnlyItsOwnFramesWhileFastClientReceivesEverything()
    {
        const int frameCount = 300;
        const int frameSize = ForwardingLimits.ReceiveBufferBytes;

        await using var endpoint = CreateEndpoint(CreateRule(maxClients: 2));
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using var fast = await ConnectAsync(port);
        using var slow = new TcpClient();
        slow.Client.ReceiveBufferSize = 1024;
        await slow.ConnectAsync(IPAddress.Loopback, port);
        await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 2);

        var expected = BuildFrameStream(frameCount, frameSize);
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fastReader = ReadExactAsync(fast.GetStream(), expected.Length, readCts.Token);

        for (var i = 0; i < frameCount; i++)
        {
            endpoint.EnqueueOutbound(expected.AsMemory(i * frameSize, frameSize));
            await Task.Delay(1, CancellationToken.None);
        }

        var received = await fastReader;
        Assert.Equal(expected, received);

        await WaitUntilAsync(() => endpoint.Snapshot.DroppedOutbound > 0);
        Assert.Equal(0, endpoint.Snapshot.InboundWriteFailures);
    }

    [Fact]
    public async Task BidirectionalInbound_RoutesThroughInboundGate()
    {
        var received = new List<byte[]>();
        var inbound = new ValueTask<InboundWriteOutcome>(InboundWriteOutcome.Written);
        ValueTask<InboundWriteOutcome> OnInbound(
            ForwardRule rule,
            ReadOnlyMemory<byte> chunk,
            CancellationToken ct)
        {
            lock (received)
            {
                received.Add(chunk.ToArray());
            }

            return inbound;
        }

        await using var endpoint = CreateEndpoint(
            CreateRule(direction: ForwardDirection.Bidirectional),
            OnInbound);
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using var client = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 1);

        var payload = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
        await client.GetStream().WriteAsync(payload, CancellationToken.None);

        await WaitUntilAsync(() => endpoint.Snapshot.BytesNetworkToSerial == payload.Length);
        lock (received)
        {
            var chunk = Assert.Single(received);
            Assert.Equal(payload, chunk);
        }

        Assert.Equal(0, endpoint.Snapshot.SuppressedInbound);
    }

    [Fact]
    public async Task SerialToNetworkOnlyInbound_DiscardsAndCountsSuppressedBytes()
    {
        var inboundCalls = 0;
        ValueTask<InboundWriteOutcome> OnInbound(
            ForwardRule rule,
            ReadOnlyMemory<byte> chunk,
            CancellationToken ct)
        {
            Interlocked.Increment(ref inboundCalls);
            return ValueTask.FromResult(InboundWriteOutcome.Written);
        }

        await using var endpoint = CreateEndpoint(CreateRule(), OnInbound);
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using var client = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 1);

        var payload = new byte[] { 1, 2, 3, 4, 5 };
        await client.GetStream().WriteAsync(payload, CancellationToken.None);

        await WaitUntilAsync(() => endpoint.Snapshot.SuppressedInbound == payload.Length);
        Assert.Equal(0, Volatile.Read(ref inboundCalls));
        Assert.Equal(0, endpoint.Snapshot.BytesNetworkToSerial);
    }

    [Fact]
    public async Task ClientDisconnect_ReturnsServerToListeningAndFreesSlot()
    {
        await using var endpoint = CreateEndpoint(CreateRule(maxClients: 1));
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using (var client = await ConnectAsync(port))
        {
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);
            client.Close();
        }

        await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Listening);
        Assert.Equal(0, endpoint.ActiveClientCountSnapshot);
        await WaitUntilAsync(() => endpoint.InFlightTeardownTaskCount == 0);

        using var replacement = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 1);
    }

    [Fact]
    public async Task StopAsync_ReleasesPortForImmediateRebind()
    {
        await using var endpoint = CreateEndpoint(CreateRule());
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        await endpoint.StopAsync(CancellationToken.None);

        Assert.Equal(ForwardRuleState.Stopped, endpoint.Snapshot.State);
        Assert.Equal(0, endpoint.Snapshot.ActiveClients);
        Assert.Null(endpoint.Snapshot.BoundPort);

        var rebinder = new TcpListener(IPAddress.Loopback, port);
        try
        {
            rebinder.Start();
            Assert.Equal(port, ((IPEndPoint)rebinder.LocalEndpoint).Port);
        }
        finally
        {
            rebinder.Stop();
        }
    }

    [Fact]
    public async Task StartAsync_WhenPortAlreadyInUse_TransitionsToFaultedWithoutThrowing()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;

        try
        {
            await using var endpoint = CreateEndpoint(CreateRule(listenPort: port));

            var exception = await Record.ExceptionAsync(() => endpoint.StartAsync(CancellationToken.None));

            Assert.Null(exception);
            Assert.Equal(ForwardRuleState.Faulted, endpoint.Snapshot.State);
            Assert.Equal(ForwardRuleValidator.ErrorBindFailed, endpoint.Snapshot.LastErrorKey);
            Assert.Null(endpoint.Snapshot.BoundPort);
        }
        finally
        {
            blocker.Stop();
        }
    }

    [Fact]
    public async Task ThrowingSnapshotCallback_DoesNotBreakAcceptLoopOrRejects()
    {
        var callbackCount = 0;
        await using var endpoint = new TcpServerForwardEndpoint(
            CreateRule(maxClients: 1),
            NoopInbound,
            snapshot =>
            {
                if (Interlocked.Increment(ref callbackCount) > 1)
                {
                    throw new InvalidOperationException("status observer failure");
                }
            });

        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using var first = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ActiveClients == 1);

        using var second = await ConnectAsync(port);
        await WaitUntilAsync(() => endpoint.Snapshot.ClientsRejected >= 1);

        var payload = new byte[] { 0x5A, 0x5B };
        endpoint.EnqueueOutbound(payload);
        Assert.Equal(payload, await ReadExactAsync(first.GetStream(), payload.Length, _defaultWait));
    }

    [Fact]
    public async Task Ipv6WildcardListener_DoesNotAcceptIpv4DualStackConnections()
    {
        await using var endpoint = CreateEndpoint(CreateRule(bindHost: "::"));
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        Assert.False(endpoint.ListenerDualModeSnapshot);

        using var v4Probe = new TcpClient(AddressFamily.InterNetwork);
        await Assert.ThrowsAnyAsync<SocketException>(
            () => v4Probe.ConnectAsync(IPAddress.Loopback, port));
    }

    private static TcpServerForwardEndpoint CreateEndpoint(
        ForwardRule rule,
        ForwardInboundAsync? inbound = null,
        TimeProvider? timeProvider = null) =>
        new(
            rule,
            inbound ?? NoopInbound,
            static _ => { },
            timeProvider);

    private static ValueTask<InboundWriteOutcome> NoopInbound(
        ForwardRule rule,
        ReadOnlyMemory<byte> chunk,
        CancellationToken ct) =>
        ValueTask.FromResult(InboundWriteOutcome.Written);

    private static ForwardRule CreateRule(
        int listenPort = 0,
        int maxClients = 2,
        ForwardDirection direction = ForwardDirection.SerialToNetworkOnly,
        string bindHost = "127.0.0.1") =>
        new(
            Id: Guid.NewGuid().ToString("N"),
            Name: "Tcp server test rule",
            Mode: ForwardMode.TcpServer,
            Direction: direction,
            BindHost: bindHost,
            ListenPort: listenPort,
            MaxClients: maxClients);

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, CancellationToken.None);
        return client;
    }

    private static byte[] BuildFrameStream(int frameCount, int frameSize)
    {
        var buffer = new byte[frameCount * frameSize];
        for (var frame = 0; frame < frameCount; frame++)
        {
            buffer.AsSpan(frame * frameSize, frameSize).Fill((byte)(frame % 251));
        }

        return buffer;
    }

    private static async Task<byte[]> ReadExactAsync(
        NetworkStream stream,
        int count,
        TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await ReadExactAsync(stream, count, cts.Token);
    }

    private static async Task<byte[]> ReadExactAsync(
        NetworkStream stream,
        int count,
        CancellationToken ct)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read == 0)
            {
                throw new InvalidOperationException($"EOF after {offset} of {count} bytes.");
            }

            offset += read;
        }

        return buffer;
    }

    private static async Task<bool> IsClosedBeforeTimeoutAsync(NetworkStream stream, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var buffer = new byte[16];
            var read = await stream.ReadAsync(buffer, cts.Token);
            return read == 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return true;
        }
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan? timeout = null,
        string? because = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? _defaultWait);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new Xunit.Sdk.XunitException(
                    because ?? "Timed out waiting for the endpoint to reach the expected state.");
            }

            await Task.Delay(10, CancellationToken.None);
        }
    }
}
