using System.Text;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

public sealed partial class BusMonitorSessionTests
{
    [Fact]
    public async Task SingleUnplugWithAutoReconnectDisabled_EndsCleanlyWithoutDegradedOrConnecting()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        monitor.AutoReconnectEnabled = false;
        await monitor.StartAsync(CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:NORA"),
            CreatePort("COM6", "usb:10C4:EA60:sn:NORB")));

        var errors = new List<SessionErrorEventArgs>();
        var states = new List<BusMonitorState>();
        monitor.ErrorOccurred += (_, e) =>
        {
            lock (errors)
            {
                errors.Add(e);
            }
        };
        monitor.StateChanged += (_, e) =>
        {
            lock (states)
            {
                states.Add(e.NewState);
            }
        };

        transportA.SimulateDeviceRemoved();

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Disconnected
            && monitor.StateA == SessionState.Disconnected
            && monitor.StateB == SessionState.Disconnected
            && !transportB.IsOpen);

        lock (states)
        {
            Assert.DoesNotContain(BusMonitorState.Connecting, states);
            Assert.DoesNotContain(BusMonitorState.DegradedReconnecting, states);
        }

        lock (errors)
        {
            Assert.Contains(errors, static e => e.Kind == SerialErrorKind.DeviceRemoved);
        }

        Assert.Contains(
            monitor.Frames.SnapshotAll(),
            static f => f.Direction == FrameDirection.Marker
                && f.ChannelId == BusChannelIds.ChannelA
                && Encoding.UTF8.GetString(f.Payload.Span) == "marker:device_removed:COM5");
    }

    [Fact]
    public async Task PortsChangedDuringInFlightReconnect_IsNotDroppedAndReconnectsSecondSlot()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var replacementA = new LoopbackSerialTransport
        {
            EchoWrites = false,
            SimulatedOpenDelay = TimeSpan.FromMilliseconds(250),
        };
        var replacementB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, replacementA, replacementB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var aClaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claims = new List<(byte ChannelId, string PortName)>();
        monitor.ReconnectPortClaimer = (channelId, candidate) =>
        {
            lock (claims)
            {
                claims.Add((channelId, candidate.PortName));
            }

            if (channelId == BusChannelIds.ChannelA)
            {
                aClaimed.TrySetResult();
            }

            return true;
        };

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:B2BA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:B2BB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        transportB.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.StateA == SessionState.Reconnecting
            && monitor.StateB == SessionState.Reconnecting);

        var newA = CreatePort("COM9", "usb:10C4:EA60:sn:B2BA");
        var newB = CreatePort("COM10", "usb:10C4:EA60:sn:B2BB");

        // Only A is back yet; the runner is now awaiting its (delayed) ConnectAsync.
        discovery.RaisePortsChanged([newA]);
        await aClaimed.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // B returns while A's open is still in flight: this snapshot must not be dropped.
        discovery.RaisePortsChanged([newA, newB]);

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);

        Assert.Equal("COM9", monitor.CurrentPortA?.PortName);
        Assert.Equal("COM10", monitor.CurrentPortB?.PortName);
        Assert.True(replacementA.IsOpen);
        Assert.True(replacementB.IsOpen);

        lock (claims)
        {
            Assert.Equal(2, claims.Count);
            Assert.Contains(claims, static c => c == (BusChannelIds.ChannelA, "COM9"));
            Assert.Contains(claims, static c => c == (BusChannelIds.ChannelB, "COM10"));
        }

        Assert.Contains(
            monitor.Frames.SnapshotAll(),
            static f => f.Direction == FrameDirection.Marker
                && f.ChannelId == BusChannelIds.ChannelA
                && Encoding.UTF8.GetString(f.Payload.Span) == "marker:reconnected:COM9");
    }

    [Fact]
    public async Task DualUnplugWithTopologyPathIdentities_ReconnectsWithoutAmbiguousAbort()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var replacementA = new LoopbackSerialTransport { EchoWrites = false };
        var replacementB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, replacementA, replacementB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var errors = new List<SessionErrorEventArgs>();
        var claims = new List<(byte ChannelId, string PortName)>();
        monitor.ErrorOccurred += (_, e) =>
        {
            lock (errors)
            {
                errors.Add(e);
            }
        };
        monitor.ReconnectPortClaimer = (channelId, candidate) =>
        {
            lock (claims)
            {
                claims.Add((channelId, candidate.PortName));
            }

            return true;
        };

        const string fingerprintA = "pnp:USB\\VID_10C4&PID_EA60\\TOPOA";
        const string fingerprintB = "pnp:USB\\VID_10C4&PID_EA60\\TOPOB";
        var portA = CreatePort("COM5", fingerprintA, DeviceIdentityConfidence.TopologyPath);
        var portB = CreatePort("COM6", fingerprintB, DeviceIdentityConfidence.TopologyPath);
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        transportB.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.StateA == SessionState.Reconnecting
            && monitor.StateB == SessionState.Reconnecting);

        discovery.RaisePortsChanged(
            [
                CreatePort("COM9", fingerprintA, DeviceIdentityConfidence.TopologyPath),
                CreatePort("COM10", fingerprintB, DeviceIdentityConfidence.TopologyPath),
            ]);

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);

        Assert.Equal("COM9", monitor.CurrentPortA?.PortName);
        Assert.Equal("COM10", monitor.CurrentPortB?.PortName);
        Assert.True(replacementA.IsOpen);
        Assert.True(replacementB.IsOpen);

        lock (errors)
        {
            Assert.DoesNotContain(errors, static e => e.Detail == "Error_BusMonitorAmbiguousReconnect");
        }

        lock (claims)
        {
            Assert.Equal(2, claims.Count);
        }
    }

    [Fact]
    public async Task SuccessfulSlotReconnect_EmitsChannelTaggedReconnectedMarker()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var replacementA = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, replacementA);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        monitor.ReconnectPortClaimer = (_, _) => true;

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:MARKA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:MARKB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:MARKA");
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);
        await WaitUntilAsync(() => monitor.Frames.SnapshotAll().Any(static f =>
            f.Direction == FrameDirection.Marker
            && f.ChannelId == BusChannelIds.ChannelA
            && Encoding.UTF8.GetString(f.Payload.Span) == "marker:reconnected:COM9"));
    }

    [Fact]
    public async Task FailedReopenOfReturningSlot_RetriesWithBackoffAndRecovers()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var flakyA = new LoopbackSerialTransport
        {
            EchoWrites = false,
            NextOpenFailure = SerialErrorKind.AccessDenied,
        };
        var healthyA = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, flakyA, healthyA);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry())
        {
            ReconnectRetryDelays = [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)],
        };

        var claims = 0;
        var releases = 0;
        monitor.ReconnectPortClaimer = (_, _) =>
        {
            Interlocked.Increment(ref claims);
            return true;
        };
        monitor.ReconnectPortReleaser = (_, _) => Interlocked.Increment(ref releases);

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:RETRYA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:RETRYB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:RETRYA");
        discovery.Ports = [returningA, portB];

        // Exactly one PortsChanged: the first (transient access-denied) open fails and the
        // monitor must retry on its own without any further discovery event.
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);

        Assert.Equal("COM9", monitor.CurrentPortA?.PortName);
        Assert.True(healthyA.IsOpen);
        Assert.Equal(1, flakyA.OpenCallCount);
        Assert.Equal(2, Volatile.Read(ref claims));
        Assert.Equal(1, Volatile.Read(ref releases));
    }

    [Fact]
    public async Task RetryBudgetExhausted_StaysDegradedUntilNextPortsChanged()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var failing1 = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.AccessDenied };
        var failing2 = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.AccessDenied };
        var healthyA = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, failing1, failing2, healthyA);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry())
        {
            ReconnectRetryDelays = [TimeSpan.FromMilliseconds(10)],
        };

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:BUDA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:BUDB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:BUDA");
        discovery.Ports = [returningA, portB];
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);

        // One initial attempt + one retry, then the budget is spent.
        await WaitUntilAsync(() => factory.CreatedCount == 4);
        await Task.Delay(150);

        Assert.Equal(4, factory.CreatedCount);
        Assert.Equal(BusMonitorState.DegradedReconnecting, monitor.State);
        Assert.Equal(SessionState.Reconnecting, monitor.StateA);

        // The next discovery event restarts the budget and recovers the slot.
        discovery.RaisePortsChanged([returningA, portB]);
        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);
        Assert.True(healthyA.IsOpen);
    }

    [Fact]
    public async Task DeviceAlreadyReenumeratedBeforePending_ReconnectsWithoutAnyPortsChanged()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var replacementA = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, replacementA);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:REENA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:REENB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        // The adapter bounced: by the time the removal is processed, it is already enumerated
        // again under a new COM number and discovery will never raise another event for it.
        discovery.Ports = [CreatePort("COM9", "usb:10C4:EA60:sn:REENA"), portB];
        transportA.SimulateDeviceRemoved();

        // The pre-removal state is Monitoring too, so wait for the reconnected port itself.
        await WaitUntilAsync(() => monitor.CurrentPortA?.PortName == "COM9"
            && monitor.State == BusMonitorState.Monitoring);

        Assert.True(replacementA.IsOpen);
    }

    [Fact]
    public async Task StopWhileRetryBackoffPending_CompletesPromptly()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var failing = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.AccessDenied };
        var factory = new QueueTransportFactory(transportA, transportB, failing);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry())
        {
            ReconnectRetryDelays = [TimeSpan.FromSeconds(30)],
        };

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:STOPA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:STOPB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:STOPA");
        discovery.Ports = [returningA, portB];
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);
        await WaitUntilAsync(() => failing.OpenCallCount == 1);

        // The consumer is now parked in the 30 s backoff delay; Stop must cancel it, not wait.
        await monitor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(BusMonitorState.Disconnected, monitor.State);
        Assert.False(transportB.IsOpen);
    }

    [Fact]
    public async Task RepeatedReopenFailures_RaiseOneErrorPerEpisode_AndResetOnNextEpisode()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var failing1 = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.AccessDenied };
        var failing2 = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.AccessDenied };
        var failing3 = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.AccessDenied };
        var healthyA = new LoopbackSerialTransport { EchoWrites = false };
        var secondFailing = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.AccessDenied };
        var factory = new QueueTransportFactory(
            transportA, transportB, failing1, failing2, failing3, healthyA, secondFailing);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry())
        {
            ReconnectRetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)],
        };

        var accessDenied = 0;
        monitor.ErrorOccurred += (_, e) =>
        {
            if (e.Kind == SerialErrorKind.AccessDenied)
            {
                Interlocked.Increment(ref accessDenied);
            }
        };

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:THRA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:THRB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        // Episode 1: three failed re-opens then success -> exactly one banner-worthy error.
        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);
        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:THRA");
        discovery.Ports = [returningA, portB];
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);
        Assert.Equal(1, Volatile.Read(ref accessDenied));
        Assert.Equal(6, factory.CreatedCount);

        // Episode 2: the throttle must re-arm for a new unplug.
        healthyA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);
        discovery.Ports = [CreatePort("COM11", "usb:10C4:EA60:sn:THRA"), portB];
        discovery.RaisePortsChanged(discovery.Ports);

        await WaitUntilAsync(() => Volatile.Read(ref accessDenied) == 2);
    }

    [Fact]
    public async Task StateChanged_IsDeliveredInTransitionOrder_AndSurvivesThrowingSubscriber()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var replacementA = new LoopbackSerialTransport { EchoWrites = false };
        var replacementB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, replacementA, replacementB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var events = new List<BusMonitorStateChangedEventArgs>();
        monitor.StateChanged += (_, e) =>
        {
            lock (events)
            {
                events.Add(e);
            }
        };

        // Registered last: a throwing subscriber must not stall or reorder later deliveries.
        monitor.StateChanged += (_, _) => throw new InvalidOperationException("misbehaving subscriber");

        const string fingerprintA = "pnp:USB\\VID_10C4&PID_EA60\\ORDA";
        const string fingerprintB = "pnp:USB\\VID_10C4&PID_EA60\\ORDB";
        var portA = CreatePort("COM5", fingerprintA, DeviceIdentityConfidence.TopologyPath);
        var portB = CreatePort("COM6", fingerprintB, DeviceIdentityConfidence.TopologyPath);
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        transportB.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.StateA == SessionState.Reconnecting
            && monitor.StateB == SessionState.Reconnecting);

        var newA = CreatePort("COM9", fingerprintA, DeviceIdentityConfidence.TopologyPath);
        var newB = CreatePort("COM10", fingerprintB, DeviceIdentityConfidence.TopologyPath);
        discovery.Ports = [newA, newB];
        discovery.RaisePortsChanged([newA, newB]);

        await WaitUntilAsync(() => monitor.CurrentPortA?.PortName == "COM9"
            && monitor.CurrentPortB?.PortName == "COM10"
            && monitor.State == BusMonitorState.Monitoring);
        await monitor.StopAsync();

        BusMonitorStateChangedEventArgs[] snapshot;
        lock (events)
        {
            snapshot = [.. events];
        }

        Assert.NotEmpty(snapshot);
        for (var i = 1; i < snapshot.Length; i++)
        {
            Assert.Equal(snapshot[i - 1].NewState, snapshot[i].OldState);
        }

        Assert.Equal(BusMonitorState.Disconnected, snapshot[^1].NewState);
    }
}
