using System.Net;
using System.Net.Sockets;
using System.Text;
using ChingSerials.Core.Forwarding;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class UdpForwardEndpointTests
{
    private static ForwardRule UdpRule(
        string id = "udp",
        ForwardDirection direction = ForwardDirection.SerialToNetworkOnly,
        string bindHost = "127.0.0.1",
        int listenPort = 0,
        string? remoteHost = null,
        int? remotePort = null,
        int ttlSeconds = ForwardingLimits.DefaultUdpPeerIdleTtlSeconds) =>
        new(
            Id: id,
            Name: "UDP",
            Mode: ForwardMode.Udp,
            Direction: direction,
            BindHost: bindHost,
            ListenPort: listenPort,
            RemoteHost: remoteHost,
            RemotePort: remotePort,
            UdpPeerIdleTtlSeconds: ttlSeconds);

    private static ForwardInboundAsync RecordingInbound(List<byte[]> received, InboundWriteOutcome outcome)
    {
        return (rule, chunk, ct) =>
        {
            received.Add(chunk.ToArray());
            return ValueTask.FromResult(outcome);
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("Timed out waiting for condition.");
    }

    private static Socket CreateLoopbackSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static int GetFreeUdpPort()
    {
        using var socket = CreateLoopbackSocket();
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task<byte[]> ReceiveDatagramAsync(
        Socket socket,
        int bufferSize = ForwardingLimits.MaxOutboundDatagramBytes + 64,
        int timeoutMs = 3000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[bufferSize];
        var result = await socket.ReceiveFromAsync(
            buffer,
            SocketFlags.None,
            new IPEndPoint(IPAddress.Any, 0),
            cts.Token);
        return buffer.AsSpan(0, result.ReceivedBytes).ToArray();
    }

    private static ValueTask<int> SendToAsync(Socket socket, byte[] payload, IPEndPoint target) =>
        socket.SendToAsync(payload, SocketFlags.None, target, CancellationToken.None);

    [Fact]
    public async Task PassiveRule_BindsLoopbackNotAny()
    {
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);

        var snapshot = endpoint.Snapshot;
        Assert.Equal(ForwardRuleState.Listening, snapshot.State);
        Assert.NotNull(snapshot.BoundPort);
        Assert.True(snapshot.BoundPort > 0);

        var localEndPoint = endpoint.LocalEndPointForTests;
        Assert.NotNull(localEndPoint);
        Assert.True(IPAddress.IsLoopback(localEndPoint!.Address));
        Assert.Equal(snapshot.BoundPort, localEndPoint.Port);

        await endpoint.StopAsync(CancellationToken.None);
        Assert.Equal(ForwardRuleState.Stopped, endpoint.Snapshot.State);
        Assert.Null(endpoint.Snapshot.BoundPort);
        Assert.Null(endpoint.LocalEndPointForTests);
    }

    [Fact]
    public async Task UnicastRule_SendsDatagramsToTarget()
    {
        using var listener = CreateLoopbackSocket();
        var targetPort = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(remoteHost: "127.0.0.1", remotePort: targetPort),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        Assert.Equal(ForwardRuleState.Connected, endpoint.Snapshot.State);

        endpoint.EnqueueOutbound(Encoding.ASCII.GetBytes("hello"));

        var received = await ReceiveDatagramAsync(listener);
        Assert.Equal("hello", Encoding.ASCII.GetString(received));
        await WaitUntilAsync(() => endpoint.Snapshot.BytesSerialToNetwork == 5);
    }

    [Fact]
    public async Task OversizedPayload_IsSplitIntoMultipleDatagrams()
    {
        using var listener = CreateLoopbackSocket();
        var targetPort = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(remoteHost: "127.0.0.1", remotePort: targetPort),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);

        var payload = new byte[(ForwardingLimits.MaxOutboundDatagramBytes * 2) + 3616];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        endpoint.EnqueueOutbound(payload);

        var first = await ReceiveDatagramAsync(listener);
        var second = await ReceiveDatagramAsync(listener);
        var third = await ReceiveDatagramAsync(listener);

        Assert.Equal(ForwardingLimits.MaxOutboundDatagramBytes, first.Length);
        Assert.Equal(ForwardingLimits.MaxOutboundDatagramBytes, second.Length);
        Assert.Equal(3616, third.Length);
        Assert.Equal(payload, first.Concat(second).Concat(third).ToArray());
    }

    [Fact]
    public async Task PassiveRule_LearnsReplyPeerAndForwardsInbound()
    {
        var received = new List<byte[]>();
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(direction: ForwardDirection.Bidirectional),
            RecordingInbound(received, InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        var boundPort = endpoint.Snapshot.BoundPort!.Value;

        using var client = CreateLoopbackSocket();
        await SendToAsync(client, Encoding.ASCII.GetBytes("ping"), new IPEndPoint(IPAddress.Loopback, boundPort));

        await WaitUntilAsync(() => received.Count == 1);
        Assert.Equal("ping", Encoding.ASCII.GetString(received[0]));
        Assert.Equal(4, endpoint.Snapshot.BytesNetworkToSerial);
        Assert.Equal(1, endpoint.Snapshot.UdpPeerCount);

        endpoint.EnqueueOutbound(Encoding.ASCII.GetBytes("pong"));
        var reply = await ReceiveDatagramAsync(client);
        Assert.Equal("pong", Encoding.ASCII.GetString(reply));
    }

    [Fact]
    public async Task SerialToNetworkOnly_DiscardsInboundButKeepsLoopAlive()
    {
        var received = new List<byte[]>();
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(),
            RecordingInbound(received, InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        var target = new IPEndPoint(IPAddress.Loopback, endpoint.Snapshot.BoundPort!.Value);

        using var client = CreateLoopbackSocket();
        await SendToAsync(client, [1, 2, 3], target);
        await WaitUntilAsync(() => endpoint.Snapshot.SuppressedInbound == 3);

        await SendToAsync(client, [4, 5, 6, 7, 8], target);
        await WaitUntilAsync(() => endpoint.Snapshot.SuppressedInbound == 8);

        Assert.Empty(received);
        Assert.Equal(ForwardRuleState.Listening, endpoint.Snapshot.State);
    }

    [Fact]
    public async Task HybridRule_SendsToLearnedPeerAndUnicastTarget()
    {
        using var unicastListener = CreateLoopbackSocket();
        var unicastPort = ((IPEndPoint)unicastListener.LocalEndPoint!).Port;
        var passivePort = GetFreeUdpPort();

        var received = new List<byte[]>();
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(
                direction: ForwardDirection.Bidirectional,
                listenPort: passivePort,
                remoteHost: "127.0.0.1",
                remotePort: unicastPort),
            RecordingInbound(received, InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        Assert.Equal(ForwardRuleState.Connected, endpoint.Snapshot.State);
        Assert.Equal(passivePort, endpoint.Snapshot.BoundPort);

        using var client = CreateLoopbackSocket();
        await SendToAsync(client, Encoding.ASCII.GetBytes("hi"), new IPEndPoint(IPAddress.Loopback, passivePort));
        await WaitUntilAsync(() => received.Count == 1);
        Assert.Equal(1, endpoint.Snapshot.UdpPeerCount);

        endpoint.EnqueueOutbound(Encoding.ASCII.GetBytes("both"));

        var toPeer = await ReceiveDatagramAsync(client);
        var toTarget = await ReceiveDatagramAsync(unicastListener);
        Assert.Equal("both", Encoding.ASCII.GetString(toPeer));
        Assert.Equal("both", Encoding.ASCII.GetString(toTarget));
    }

    [Fact]
    public async Task InboundFailure_IncrementsFailureCounter()
    {
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(direction: ForwardDirection.Bidirectional),
            RecordingInbound([], InboundWriteOutcome.Failed),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        var target = new IPEndPoint(IPAddress.Loopback, endpoint.Snapshot.BoundPort!.Value);

        using var client = CreateLoopbackSocket();
        await SendToAsync(client, [1, 2, 3], target);

        await WaitUntilAsync(() => endpoint.Snapshot.InboundWriteFailures == 1);
        Assert.Equal(0, endpoint.Snapshot.BytesNetworkToSerial);
        Assert.Equal(0, endpoint.Snapshot.SuppressedInbound);
    }

    [Fact]
    public async Task MessageSize_AddsReceiveBufferBytesAndKeepsLoopAlive()
    {
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        var target = new IPEndPoint(IPAddress.Loopback, endpoint.Snapshot.BoundPort!.Value);

        using var client = CreateLoopbackSocket();
        await SendToAsync(client, new byte[ForwardingLimits.ReceiveBufferBytes + 1024], target);
        await WaitUntilAsync(() => endpoint.Snapshot.SuppressedInbound >= ForwardingLimits.ReceiveBufferBytes);

        await SendToAsync(client, [9, 9, 9, 9], target);
        await WaitUntilAsync(
            () => endpoint.Snapshot.SuppressedInbound >= ForwardingLimits.ReceiveBufferBytes + 4);

        Assert.Equal(ForwardRuleState.Listening, endpoint.Snapshot.State);
        Assert.Null(endpoint.Snapshot.LastErrorKey);
    }

    [Fact]
    public async Task TransientSendErrors_DoNotFaultEndpointOrStopReceiveLoop()
    {
        var unreachablePort = GetFreeUdpPort();
        var received = new List<byte[]>();

        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(direction: ForwardDirection.Bidirectional, remoteHost: "127.0.0.1", remotePort: unreachablePort),
            RecordingInbound(received, InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        Assert.Equal(ForwardRuleState.Connected, endpoint.Snapshot.State);

        for (var i = 0; i < 8; i++)
        {
            endpoint.EnqueueOutbound(new byte[] { 1, 2, 3, 4 });
        }

        await Task.Delay(250);
        Assert.Equal(ForwardRuleState.Connected, endpoint.Snapshot.State);
        Assert.Null(endpoint.Snapshot.LastErrorKey);

        using var client = CreateLoopbackSocket();
        await SendToAsync(
            client,
            [7, 7],
            new IPEndPoint(IPAddress.Loopback, endpoint.Snapshot.BoundPort!.Value));
        await WaitUntilAsync(() => received.Count == 1);
    }

    [Fact]
    public async Task BindFailure_FaultsWithoutThrowing()
    {
        using var occupied = CreateLoopbackSocket();
        var occupiedPort = ((IPEndPoint)occupied.LocalEndPoint!).Port;

        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(listenPort: occupiedPort),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);

        var snapshot = endpoint.Snapshot;
        Assert.Equal(ForwardRuleState.Faulted, snapshot.State);
        Assert.Equal(ForwardRuleValidator.ErrorBindFailed, snapshot.LastErrorKey);
        Assert.Null(endpoint.LocalEndPointForTests);
    }

    [Fact]
    public async Task UnresolvableAddressFamily_FaultsWithConnectFailed()
    {
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(
                bindHost: "::1",
                remoteHost: "127.0.0.1",
                remotePort: 7000),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);

        var snapshot = endpoint.Snapshot;
        Assert.Equal(ForwardRuleState.Faulted, snapshot.State);
        Assert.Equal(ForwardRuleValidator.ErrorConnectFailed, snapshot.LastErrorKey);
    }

    [Fact]
    public async Task UnicastHostname_ResolvesAsynchronouslyAndFaultsCleanlyOnFailure()
    {
        using var listener = CreateLoopbackSocket();
        var targetPort = ((IPEndPoint)listener.LocalEndPoint!).Port;

        await using var reachable = new UdpForwardEndpoint(
            UdpRule(id: "host-ok", remoteHost: "localhost", remotePort: targetPort),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await reachable.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => reachable.Snapshot.State == ForwardRuleState.Connected);

        reachable.EnqueueOutbound(Encoding.ASCII.GetBytes("dns-ok"));
        var datagram = await ReceiveDatagramAsync(listener);
        Assert.Equal("dns-ok", Encoding.ASCII.GetString(datagram));

        await using var unresolvable = new UdpForwardEndpoint(
            UdpRule(id: "host-bad", remoteHost: "nonexistent.invalid", remotePort: targetPort),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await unresolvable.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => unresolvable.Snapshot.State == ForwardRuleState.Faulted);

        Assert.Equal(ForwardRuleValidator.ErrorConnectFailed, unresolvable.Snapshot.LastErrorKey);
        Assert.Null(unresolvable.LocalEndPointForTests);
    }

    [Fact]
    public async Task PassiveRule_MultiPeerReceive_StreamsToAllPeersOverRealSockets()
    {
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(direction: ForwardDirection.Bidirectional),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        var boundPort = endpoint.Snapshot.BoundPort!.Value;
        var target = new IPEndPoint(IPAddress.Loopback, boundPort);

        using var peerA = CreateLoopbackSocket();
        using var peerB = CreateLoopbackSocket();
        await SendToAsync(peerA, Encoding.ASCII.GetBytes("a"), target);
        await SendToAsync(peerB, Encoding.ASCII.GetBytes("b"), target);

        await WaitUntilAsync(() => endpoint.Snapshot.UdpPeerCount == 2);

        endpoint.EnqueueOutbound(Encoding.ASCII.GetBytes("broadcast"));
        Assert.Equal("broadcast", Encoding.ASCII.GetString(await ReceiveDatagramAsync(peerA)));
        Assert.Equal("broadcast", Encoding.ASCII.GetString(await ReceiveDatagramAsync(peerB)));
    }

    [Fact]
    public async Task Stop_ReleasesPortAndIsIdempotent()
    {
        await using var endpoint = new UdpForwardEndpoint(
            UdpRule(),
            RecordingInbound([], InboundWriteOutcome.Written),
            _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        await endpoint.StopAsync(CancellationToken.None);
        await endpoint.StopAsync(CancellationToken.None);

        using var rebind = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rebind.Bind(new IPEndPoint(IPAddress.Loopback, port));
        Assert.Equal(port, ((IPEndPoint)rebind.LocalEndPoint!).Port);
    }

    [Fact]
    public void PeerRegistry_EvictsLeastRecentlySeenWhenFull()
    {
        var time = new ForwardingManualTimeProvider();
        var registry = new UdpPeerRegistry(TimeSpan.FromSeconds(300), time);

        for (var i = 0; i < ForwardingLimits.MaxUdpPeers; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            registry.RecordOrRefresh(new IPEndPoint(IPAddress.Parse($"10.0.0.{i + 1}"), 1000 + i));
        }

        Assert.Equal(ForwardingLimits.MaxUdpPeers, registry.Count);
        var oldest = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 1000);
        Assert.Contains(oldest, registry.GetTargetsSnapshot(null));

        time.Advance(TimeSpan.FromSeconds(1));
        var youngest = new IPEndPoint(IPAddress.Parse("10.0.0.65"), 2000);
        registry.RecordOrRefresh(youngest);

        Assert.Equal(ForwardingLimits.MaxUdpPeers, registry.Count);
        Assert.DoesNotContain(oldest, registry.GetTargetsSnapshot(null));
        Assert.Contains(youngest, registry.GetTargetsSnapshot(null));
    }

    [Fact]
    public void PeerRegistry_SweepsIdlePeersLazily()
    {
        var time = new ForwardingManualTimeProvider();
        var registry = new UdpPeerRegistry(TimeSpan.FromSeconds(10), time);

        var peer = new IPEndPoint(IPAddress.Loopback, 5000);
        registry.RecordOrRefresh(peer);
        Assert.Contains(peer, registry.GetTargetsSnapshot(null));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, registry.Count);

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(registry.GetTargetsSnapshot(null));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void PeerRegistry_CachesCombinedSnapshotUntilMembershipChanges()
    {
        var time = new ForwardingManualTimeProvider();
        var registry = new UdpPeerRegistry(TimeSpan.FromSeconds(300), time);

        var peer = new IPEndPoint(IPAddress.Loopback, 5001);
        var target = new IPEndPoint(IPAddress.Loopback, 5002);
        registry.RecordOrRefresh(peer);

        var combined = registry.GetTargetsSnapshot(target);
        Assert.Equal(2, combined.Length);
        Assert.Same(combined, registry.GetTargetsSnapshot(target));

        registry.RecordOrRefresh(new IPEndPoint(IPAddress.Loopback, 5003));
        var rebuilt = registry.GetTargetsSnapshot(target);
        Assert.NotSame(combined, rebuilt);
        Assert.Equal(3, rebuilt.Length);
    }
}
