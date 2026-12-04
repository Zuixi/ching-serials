using System.Net;
using System.Net.Sockets;
using ChingSerials.Core.Forwarding;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class TcpClientForwardEndpointTests
{
    private static readonly TimeSpan _defaultWait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ConnectedEndpoint_ExchangesBytesAndAppliesMandatorySocketOptions()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var receivedInbound = new List<byte[]>();
        ValueTask<InboundWriteOutcome> OnInbound(
            ForwardRule rule,
            ReadOnlyMemory<byte> chunk,
            CancellationToken ct)
        {
            lock (receivedInbound)
            {
                receivedInbound.Add(chunk.ToArray());
            }

            return ValueTask.FromResult(InboundWriteOutcome.Written);
        }

        await using var endpoint = CreateEndpoint(
            CreateClientRule(port, ForwardDirection.Bidirectional),
            OnInbound);

        try
        {
            await endpoint.StartAsync(CancellationToken.None);

            using var accepted = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);

            var outbound = new byte[] { 0x10, 0x20, 0x30, 0x40 };
            endpoint.EnqueueOutbound(outbound);
            Assert.Equal(
                outbound,
                await ReadExactAsync(accepted.GetStream(), outbound.Length, _defaultWait));

            var inbound = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01 };
            await accepted.GetStream().WriteAsync(inbound, CancellationToken.None);
            await WaitUntilAsync(() => endpoint.Snapshot.BytesNetworkToSerial == inbound.Length);

            lock (receivedInbound)
            {
                Assert.Equal(inbound, Assert.Single(receivedInbound));
            }

            Assert.Equal(1, endpoint.Snapshot.ActiveClients);
            var dialSocket = endpoint.ActiveSocketSnapshot;
            Assert.NotNull(dialSocket);
            Assert.True(dialSocket.NoDelay);
            Assert.Equal(
                1,
                (int)dialSocket.GetSocketOption(
                    SocketOptionLevel.Socket,
                    SocketOptionName.KeepAlive)!);
            Assert.Equal(
                15,
                (int)dialSocket.GetSocketOption(
                    SocketOptionLevel.Tcp,
                    SocketOptionName.TcpKeepAliveTime)!);
            Assert.Equal(
                3,
                (int)dialSocket.GetSocketOption(
                    SocketOptionLevel.Tcp,
                    SocketOptionName.TcpKeepAliveInterval)!);
            Assert.Equal(
                3,
                (int)dialSocket.GetSocketOption(
                    SocketOptionLevel.Tcp,
                    SocketOptionName.TcpKeepAliveRetryCount)!);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SerialToNetworkOnly_DiscardsInboundBytesAndCountsThem()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var inboundCalls = 0;
        ValueTask<InboundWriteOutcome> OnInbound(
            ForwardRule rule,
            ReadOnlyMemory<byte> chunk,
            CancellationToken ct)
        {
            Interlocked.Increment(ref inboundCalls);
            return ValueTask.FromResult(InboundWriteOutcome.Written);
        }

        await using var endpoint = CreateEndpoint(CreateClientRule(port), OnInbound);

        try
        {
            await endpoint.StartAsync(CancellationToken.None);
            using var accepted = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);

            var inbound = new byte[] { 1, 2, 3, 4, 5, 6 };
            await accepted.GetStream().WriteAsync(inbound, CancellationToken.None);

            await WaitUntilAsync(() => endpoint.Snapshot.SuppressedInbound == inbound.Length);
            Assert.Equal(0, Volatile.Read(ref inboundCalls));
            Assert.Equal(0, endpoint.Snapshot.BytesNetworkToSerial);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task DialFailures_UseExactCappedExponentialBackoff()
    {
        var port = ReserveUnusedPort();
        var time = new ForwardingManualTimeProvider();
        await using var endpoint = CreateEndpoint(CreateClientRule(port), timeProvider: time);

        await endpoint.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => endpoint.DialAttemptCount == 1);
        await WaitUntilAsync(() => time.ActiveTimerCount == 1);

        var delaysMs = new[] { 250, 500, 1000, 2000, 4000, 8000, 10_000, 10_000 };
        var attempts = 1;

        for (var i = 0; i < delaysMs.Length; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(delaysMs[i] - 1));
            await Task.Delay(50, CancellationToken.None);
            Assert.Equal(attempts, endpoint.DialAttemptCount);

            time.Advance(TimeSpan.FromMilliseconds(1));
            var expected = ++attempts;
            await WaitUntilAsync(() => endpoint.DialAttemptCount == expected);

            if (i < delaysMs.Length - 1)
            {
                await WaitUntilAsync(() => time.ActiveTimerCount == 1);
            }
        }

        Assert.Equal(9, endpoint.DialAttemptCount);
        Assert.Equal(ForwardRuleState.Connecting, endpoint.Snapshot.State);
    }

    [Fact]
    public async Task SuccessfulDial_ResetsBackoffToMinimumAfterConnectionDrops()
    {
        var port = ReserveUnusedPort();
        var time = new ForwardingManualTimeProvider();
        await using var endpoint = CreateEndpoint(CreateClientRule(port), timeProvider: time);

        await endpoint.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => endpoint.DialAttemptCount == 1);
        await WaitUntilAsync(() => time.ActiveTimerCount == 1);

        // First retry: 250 ms after the initial failed dial.
        time.Advance(TimeSpan.FromMilliseconds(250));
        await WaitUntilAsync(() => endpoint.DialAttemptCount == 2);
        await WaitUntilAsync(() => time.ActiveTimerCount == 1);

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            // Second retry (500 ms) succeeds because the listener is now up.
            time.Advance(TimeSpan.FromMilliseconds(500));
            await WaitUntilAsync(() => endpoint.DialAttemptCount == 3);
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);

            using (var accepted = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(5)))
            {
                // Drop the connection from the remote side.
                accepted.Client.Shutdown(SocketShutdown.Both);
                accepted.Close();
            }

            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connecting);
            await WaitUntilAsync(() => time.ActiveTimerCount == 1);

            var attemptsBefore = endpoint.DialAttemptCount;
            time.Advance(TimeSpan.FromMilliseconds(249));
            await Task.Delay(50, CancellationToken.None);
            Assert.Equal(attemptsBefore, endpoint.DialAttemptCount);

            // The ladder restarted at 250 ms, so one more millisecond triggers the next dial.
            time.Advance(TimeSpan.FromMilliseconds(1));
            await WaitUntilAsync(() => endpoint.DialAttemptCount == attemptsBefore + 1);
            using var reconnected = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task StopDuringBackoff_CompletesPromptlyAndStopsDialing()
    {
        var port = ReserveUnusedPort();
        var time = new ForwardingManualTimeProvider();
        var endpoint = CreateEndpoint(CreateClientRule(port), timeProvider: time);

        await endpoint.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => endpoint.DialAttemptCount == 1);
        await WaitUntilAsync(() => time.ActiveTimerCount == 1);

        await endpoint.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ForwardRuleState.Stopped, endpoint.Snapshot.State);
        var attemptsAtStop = endpoint.DialAttemptCount;

        time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(100, CancellationToken.None);
        Assert.Equal(attemptsAtStop, endpoint.DialAttemptCount);

        await endpoint.DisposeAsync();
    }

    [Fact]
    public async Task StopDuringActiveConnection_CompletesWithoutLeakingLoops()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var endpoint = CreateEndpoint(CreateClientRule(port));

        try
        {
            await endpoint.StartAsync(CancellationToken.None);
            using var accepted = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);

            endpoint.EnqueueOutbound(new byte[] { 0x01 });

            await endpoint.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(ForwardRuleState.Stopped, endpoint.Snapshot.State);
            Assert.Equal(0, endpoint.Snapshot.ActiveClients);

            // Disposing again is idempotent and never throws.
            await endpoint.DisposeAsync();
            await endpoint.DisposeAsync();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task LocalhostHostname_FallsBackAcrossResolvedAddressesToIpv4Listener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var rule = CreateClientRule(port) with { RemoteHost = "localhost" };
        await using var endpoint = CreateEndpoint(rule);

        try
        {
            await endpoint.StartAsync(CancellationToken.None);

            using var accepted = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);

            var payload = new byte[] { 0x41, 0x42, 0x43 };
            endpoint.EnqueueOutbound(payload);
            Assert.Equal(payload, await ReadExactAsync(accepted.GetStream(), payload.Length, _defaultWait));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Reconnect_DiscardsStaleQueuedOutboundFramesBeforeConnected()
    {
        var port = ReserveUnusedPort();
        var time = new ForwardingManualTimeProvider();
        await using var endpoint = CreateEndpoint(CreateClientRule(port), timeProvider: time);

        await endpoint.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => endpoint.DialAttemptCount == 1);
        await WaitUntilAsync(() => time.ActiveTimerCount == 1);

        // Frames queued while disconnected must be dropped instead of replayed when connecting.
        endpoint.EnqueueOutbound(new byte[] { 0xEE, 0xEE });
        endpoint.EnqueueOutbound(new byte[] { 0xFF, 0xFF });

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await WaitUntilAsync(() => endpoint.Snapshot.State == ForwardRuleState.Connected);

            using var accepted = await listener.AcceptTcpClientAsync()
                .WaitAsync(TimeSpan.FromSeconds(5));

            var livePayload = new byte[] { 0x11, 0x22, 0x33 };
            endpoint.EnqueueOutbound(livePayload);
            Assert.Equal(
                livePayload,
                await ReadExactAsync(accepted.GetStream(), livePayload.Length, _defaultWait));
            Assert.True(endpoint.Snapshot.DroppedOutbound >= 2);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static TcpClientForwardEndpoint CreateEndpoint(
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

    private static ForwardRule CreateClientRule(
        int remotePort,
        ForwardDirection direction = ForwardDirection.SerialToNetworkOnly) =>
        new(
            Id: Guid.NewGuid().ToString("N"),
            Name: "Tcp client test rule",
            Mode: ForwardMode.TcpClient,
            Direction: direction,
            RemoteHost: "127.0.0.1",
            RemotePort: remotePort);

    private static int ReserveUnusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<byte[]> ReadExactAsync(
        NetworkStream stream,
        int count,
        TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cts.Token);
            if (read == 0)
            {
                throw new InvalidOperationException($"EOF after {offset} of {count} bytes.");
            }

            offset += read;
        }

        return buffer;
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
