using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ChingSerials.Core.Forwarding;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class ForwardingLeakTests
{
    private static ForwardRule PassiveRule(string id = "leak", int listenPort = 0) =>
        new(
            Id: id,
            Name: "Leak",
            Mode: ForwardMode.Udp,
            Direction: ForwardDirection.SerialToNetworkOnly,
            BindHost: "127.0.0.1",
            ListenPort: listenPort);

    private static ForwardRule UnicastRule(string id = "timer", int remotePort = 7100) =>
        new(
            Id: id,
            Name: "Timer",
            Mode: ForwardMode.Udp,
            Direction: ForwardDirection.SerialToNetworkOnly,
            BindHost: "127.0.0.1",
            ListenPort: 0,
            RemoteHost: "127.0.0.1",
            RemotePort: remotePort);

    [Fact]
    public async Task RapidStartStopCycles_RebindPortAndLeaveNoEndpoints()
    {
        // Flush unrelated tasks finalized by parallel test classes before arming the process-wide hook.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var unobserved = new ConcurrentQueue<string>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            var detail = args.Exception.Flatten().ToString();
            args.SetObserved();
            if (detail.Contains("Forwarding", StringComparison.Ordinal))
            {
                unobserved.Enqueue(detail);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var factory = new UdpOnlyEndpointFactory();
            var engine = new PortForwarderEngine(factory);
            engine.Attach(new ForwardingFakeSession());

            await engine.StartAllAsync([PassiveRule()]);
            var port = engine.Snapshots.Single().BoundPort!.Value;
            await engine.StopAllAsync();
            Assert.Empty(engine.Snapshots);

            using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
            }

            for (var cycle = 0; cycle < 100; cycle++)
            {
                await engine.StartAllAsync([PassiveRule(listenPort: port)]);
                var snapshot = Assert.Single(engine.Snapshots);
                Assert.Equal(ForwardRuleState.Listening, snapshot.State);
                Assert.Equal(port, snapshot.BoundPort);

                await engine.StopAllAsync();
                Assert.Empty(engine.Snapshots);
            }

            var stopwatch = Stopwatch.StartNew();
            await engine.StopAllAsync();
            await engine.DisposeAsync();
            stopwatch.Stop();

            Assert.True(
                stopwatch.ElapsedMilliseconds < ForwardingLimits.TeardownGraceMs * 3,
                $"Teardown took {stopwatch.ElapsedMilliseconds} ms.");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(50);

        Assert.True(unobserved.IsEmpty, $"Unexpected unobserved task exceptions:{Environment.NewLine}{string.Join(Environment.NewLine, unobserved)}");
    }

    [Fact]
    public async Task DisposeWithRunningEndpoints_CompletesWithinGrace()
    {
        var factory = new UdpOnlyEndpointFactory();
        var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartAllAsync(
        [
            PassiveRule("a"),
            PassiveRule("b"),
            PassiveRule("c"),
            PassiveRule("d"),
        ]);
        Assert.True(engine.IsRunning);
        var boundPort = engine.Snapshots.Single(s => s.RuleId == "a").BoundPort!.Value;

        var stopwatch = Stopwatch.StartNew();
        await engine.DisposeAsync();
        stopwatch.Stop();

        Assert.False(engine.IsRunning);
        Assert.Empty(engine.Snapshots);
        Assert.True(
            stopwatch.ElapsedMilliseconds < ForwardingLimits.TeardownGraceMs * 3,
            $"Dispose took {stopwatch.ElapsedMilliseconds} ms.");

        using var rebind = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rebind.Bind(new IPEndPoint(IPAddress.Loopback, boundPort));
        Assert.Equal(boundPort, ((IPEndPoint)rebind.LocalEndPoint!).Port);
    }

    [Fact]
    public async Task UdpStopAsync_WhenInboundIgnoresCancellation_StillCompletesBounded()
    {
        var inboundEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInbound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var endpoint = new UdpForwardEndpoint(
            new ForwardRule(
                Id: "udp-stuck-inbound",
                Name: "UDP Stuck",
                Mode: ForwardMode.Udp,
                Direction: ForwardDirection.Bidirectional,
                BindHost: "127.0.0.1",
                ListenPort: 0),
            async (_, _, _) =>
            {
                inboundEntered.TrySetResult();
                await releaseInbound.Task.ConfigureAwait(false);
                return InboundWriteOutcome.Written;
            },
            static _ => { });

        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await sender.SendToAsync(new byte[] { 1, 2, 3 }, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port));
        await inboundEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopwatch = Stopwatch.StartNew();
        await endpoint.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        stopwatch.Stop();

        Assert.Equal(ForwardRuleState.Stopped, endpoint.Snapshot.State);
        Assert.True(
            stopwatch.ElapsedMilliseconds < ForwardingLimits.TeardownGraceMs * 3,
            $"Bounded teardown took {stopwatch.ElapsedMilliseconds} ms.");

        releaseInbound.TrySetResult();
    }

    [Fact]
    public async Task StatusThrottling_CoalescesCounterBurstsAndStopsTickingWhenIdle()
    {
        var time = new ForwardingManualTimeProvider();
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory, time);
        engine.Attach(new ForwardingFakeSession());
        await engine.StartRuleAsync(UnicastRule());

        var events = 0;
        engine.StatusChanged += (_, _) => Interlocked.Increment(ref events);
        var endpoint = factory.Find("timer");

        for (var i = 0; i < 10; i++)
        {
            endpoint.RaiseCounter(1);
        }

        Assert.Equal(0, events);

        time.Advance(TimeSpan.FromMilliseconds(ForwardingLimits.StatusThrottleMs - 1));
        Assert.Equal(0, events);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, events);

        var firesWhileIdle = time.TotalTimerFires;
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(firesWhileIdle, time.TotalTimerFires);
        Assert.Equal(1, events);

        for (var i = 0; i < 5; i++)
        {
            endpoint.RaiseCounter(1);
        }

        time.Advance(TimeSpan.FromMilliseconds(ForwardingLimits.StatusThrottleMs));
        Assert.Equal(2, events);

        await engine.DisposeAsync();

        var firesAfterDispose = time.TotalTimerFires;
        var eventsAfterDispose = events;
        time.Advance(TimeSpan.FromHours(1));

        Assert.Equal(firesAfterDispose, time.TotalTimerFires);
        Assert.Equal(eventsAfterDispose, events);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public async Task RapidConnectDisconnectChurn_LeavesNoActiveClientsOrTeardownTasks()
    {
        const int cycles = 500;

        var rule = new ForwardRule(
            Id: "tcp-churn",
            Name: "TCP Churn",
            Mode: ForwardMode.TcpServer,
            Direction: ForwardDirection.SerialToNetworkOnly,
            BindHost: "127.0.0.1",
            ListenPort: 0,
            MaxClients: ForwardingLimits.HardMaxClients);

        await using var endpoint = new TcpServerForwardEndpoint(
            rule,
            static (_, _, _) => ValueTask.FromResult(InboundWriteOutcome.Written),
            static _ => { });
        await endpoint.StartAsync(CancellationToken.None);
        var port = endpoint.Snapshot.BoundPort!.Value;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var unobserved = new ConcurrentQueue<string>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            var detail = args.Exception.Flatten().ToString();
            args.SetObserved();
            if (detail.Contains("Forwarding", StringComparison.Ordinal))
            {
                unobserved.Enqueue(detail);
            }
        };
        TaskScheduler.UnobservedTaskException += handler;

        try
        {
            for (var i = 0; i < cycles; i++)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, CancellationToken.None);
                await Task.Delay(1, CancellationToken.None);
                client.Close();
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (endpoint.ActiveClientCountSnapshot != 0 || endpoint.InFlightTeardownTaskCount != 0)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    Assert.Fail("Timed out waiting for client teardowns to drain.");
                }

                await Task.Delay(10, CancellationToken.None);
            }

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(50, CancellationToken.None);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }

        Assert.True(unobserved.IsEmpty, $"Unexpected unobserved task exceptions:{Environment.NewLine}{string.Join(Environment.NewLine, unobserved)}");
        Assert.Equal(ForwardRuleState.Listening, endpoint.Snapshot.State);

        using var finalClient = new TcpClient();
        await finalClient.ConnectAsync(IPAddress.Loopback, port, CancellationToken.None);
        var reconnectDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (endpoint.Snapshot.ActiveClients != 1)
        {
            if (DateTime.UtcNow >= reconnectDeadline)
            {
                Assert.Fail("Timed out waiting for post-churn connection.");
            }

            await Task.Delay(10, CancellationToken.None);
        }
    }
}

/// <summary>Factory that creates real loopback <see cref="UdpForwardEndpoint"/> instances.</summary>
internal sealed class UdpOnlyEndpointFactory : IForwardEndpointFactory
{
    private int _createCount;

    public int CreateCount => Volatile.Read(ref _createCount);

    public IForwardEndpoint Create(
        ForwardRule rule,
        ForwardInboundAsync onInbound,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider timeProvider)
    {
        Interlocked.Increment(ref _createCount);
        return new UdpForwardEndpoint(rule, onInbound, onSnapshotChanged, timeProvider);
    }
}
