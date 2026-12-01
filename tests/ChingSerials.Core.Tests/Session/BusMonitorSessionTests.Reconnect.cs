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
}
