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
    public async Task StartAsync_RejectsIdenticalPortsBeforeOpeningAnything()
    {
        var factory = new QueueTransportFactory();
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var port = CreatePort("COM5", "usb:10C4:EA60:sn:SAME");

        var ex = await Assert.ThrowsAsync<SerialTransportException>(() =>
            monitor.StartAsync(new BusMonitorConnectOptions(port, port with { PortName = "com5" }, new SerialConfig())));

        Assert.Equal(SerialErrorKind.InvalidConfig, ex.Kind);
        Assert.Equal(0, factory.CreatedCount);
        Assert.Equal(BusMonitorState.Disconnected, monitor.State);
    }

    [Fact]
    public async Task StartAsync_PortBFailureRollsBackPortAAndUsesSingleNullFrameBuffer()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.PortBusy };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var ex = await Assert.ThrowsAsync<SerialTransportException>(() =>
            monitor.StartAsync(CreateOptions(
                CreatePort("COM5", "usb:10C4:EA60:sn:ROLLA"),
                CreatePort("COM6", "usb:10C4:EA60:sn:ROLLB"))));

        Assert.Equal(SerialErrorKind.PortBusy, ex.Kind);
        Assert.Equal(BusMonitorState.Disconnected, monitor.State);
        Assert.Equal(SessionState.Disconnected, monitor.StateA);
        Assert.Equal(SessionState.Disconnected, monitor.StateB);
        Assert.False(transportA.IsOpen);

        // Both inner sessions discard into the stateless NullFrameStore; the monitor owns the only buffer.
        Assert.Same(NullFrameStore.Instance, monitor.InternalSessionA.Frames);
        Assert.Same(NullFrameStore.Instance, monitor.InternalSessionB.Frames);
        Assert.Equal(0, monitor.InternalSessionA.Frames.Count);
        Assert.False(monitor.InternalSessionA.AutoReconnectEnabled);
        Assert.False(monitor.InternalSessionB.AutoReconnectEnabled);
    }

    [Fact]
    public async Task StartAsync_OpensReadOnlySessionsAndForwardsWritesAsInvalidOperation()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        await monitor.StartAsync(CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:ROA"),
            CreatePort("COM6", "usb:10C4:EA60:sn:ROB"),
            configA: new SerialConfig(FlowControl: SerialFlowControl.RtsCts, InitialDtr: true, InitialRts: true)));

        Assert.Equal(BusMonitorState.Monitoring, monitor.State);
        Assert.Equal(SessionState.Connected, monitor.StateA);
        Assert.Equal(SessionState.Connected, monitor.StateB);
        Assert.Equal(SerialFlowControl.None, transportA.ActiveConfig.FlowControl);
        Assert.False(transportA.ActiveConfig.InitialDtr);
        Assert.False(transportB.ActiveConfig.InitialRts);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => monitor.InternalSessionA.SendRawAsync(new byte[] { 0x01 }));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => monitor.InternalSessionB.SendBreakAsync());
    }

    [Fact]
    public async Task UpdateFraming_ForwardsImmediatelyAndIsRetainedAcrossRestart()
    {
        var factory = new QueueTransportFactory(
            new LoopbackSerialTransport { EchoWrites = false },
            new LoopbackSerialTransport { EchoWrites = false },
            new LoopbackSerialTransport { EchoWrites = false },
            new LoopbackSerialTransport { EchoWrites = false });
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var options = new FramingOptions(FramingMode.Delimiter, DelimiterByte: (byte)'\r', TextFallbackTimeoutMs: 5000);
        monitor.UpdateFraming(options, ReceiveViewMode.Text);

        var connectOptions = CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:FRMA"),
            CreatePort("COM6", "usb:10C4:EA60:sn:FRMB"));
        await monitor.StartAsync(connectOptions);

        Assert.Same(options, monitor.FramingOptions);
        Assert.Same(options, monitor.InternalSessionA.FramingOptions);
        Assert.Same(options, monitor.InternalSessionB.FramingOptions);

        await monitor.StopAsync();
        await monitor.StartAsync(connectOptions with { Framing = null });

        Assert.Same(options, monitor.FramingOptions);
        Assert.Same(options, monitor.InternalSessionA.FramingOptions);
        Assert.Same(options, monitor.InternalSessionB.FramingOptions);
    }

    [Fact]
    public async Task MergesRxAndMarkerFramesInArrivalOrderWithChannelTagsAndOriginalTimestamps()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        monitor.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Hex);
        var innerA = new RecordingTap("inner-a");
        var innerB = new RecordingTap("inner-b");
        monitor.InternalSessionA.AttachTap(innerA);
        monitor.InternalSessionB.AttachTap(innerB);

        await monitor.StartAsync(CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:MERA"),
            CreatePort("COM6", "usb:10C4:EA60:sn:MERB")));

        transportA.InjectRx("from-a"u8.ToArray());
        await WaitUntilAsync(() => monitor.Frames.SnapshotAll().Any(static f =>
            f.Direction == FrameDirection.Rx && f.ChannelId == BusChannelIds.ChannelA));

        transportB.InjectRx("from-b"u8.ToArray());
        await WaitUntilAsync(() => monitor.Frames.SnapshotAll().Any(static f =>
            f.Direction == FrameDirection.Rx && f.ChannelId == BusChannelIds.ChannelB));

        var merged = monitor.Frames.SnapshotAll();
        var rx = merged.Where(static f => f.Direction == FrameDirection.Rx).ToArray();
        Assert.Equal(2, rx.Length);
        Assert.Equal(BusChannelIds.ChannelA, rx[0].ChannelId);
        Assert.Equal(BusChannelIds.ChannelB, rx[1].ChannelId);

        for (var i = 1; i < merged.Count; i++)
        {
            Assert.Equal(merged[i - 1].SequenceId + 1, merged[i].SequenceId);
        }

        Assert.DoesNotContain(merged, static f => f.Direction == FrameDirection.Tx);

        var innerAFrame = Assert.Single(innerA.Frames, static f => f.Direction == FrameDirection.Rx);
        var innerBFrame = Assert.Single(innerB.Frames, static f => f.Direction == FrameDirection.Rx);
        Assert.Equal(innerAFrame.Timestamp, rx[0].Timestamp);
        Assert.Equal(innerBFrame.Timestamp, rx[1].Timestamp);

        var markers = merged.Where(static f => f.Direction == FrameDirection.Marker).ToArray();
        Assert.Contains(markers, static f =>
            f.ChannelId == BusChannelIds.ChannelA
            && Encoding.UTF8.GetString(f.Payload.Span) == "marker:connected:COM5");
        Assert.Contains(markers, static f =>
            f.ChannelId == BusChannelIds.ChannelB
            && Encoding.UTF8.GetString(f.Payload.Span) == "marker:connected:COM6");

        var traffic = monitor.Traffic;
        Assert.Equal(6, traffic.ChannelA.RxBytes);
        Assert.Equal(6, traffic.ChannelB.RxBytes);
        Assert.Equal(12, traffic.CombinedRxBytes);
        Assert.Equal(2, traffic.CombinedRxFrames);
    }

    [Fact]
    public async Task SingleUnplug_EntersDegradedWhileSurvivorKeepsStreamingAndEmitsChannelTaggedMarker()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        monitor.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Hex);
        await monitor.StartAsync(CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:UNPA"),
            CreatePort("COM6", "usb:10C4:EA60:sn:UNPB")));

        transportA.SimulateDeviceRemoved();

        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);
        Assert.Equal(SessionState.Reconnecting, monitor.StateA);
        Assert.Equal(SessionState.Connected, monitor.StateB);

        transportB.InjectRx("survivor"u8.ToArray());
        await WaitUntilAsync(() => monitor.Frames.SnapshotAll().Any(static f =>
            f.Direction == FrameDirection.Rx && f.ChannelId == BusChannelIds.ChannelB));

        var markers = monitor.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Marker)
            .ToArray();
        Assert.Contains(markers, static f =>
            f.ChannelId == BusChannelIds.ChannelA
            && Encoding.UTF8.GetString(f.Payload.Span) == "marker:device_removed:COM5");
    }

    [Fact]
    public async Task Reconnect_SingleSlotClaimsOnlyThatSlotAndLeavesSurvivorUntouched()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var replacementA = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, replacementA);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var claims = new List<(byte ChannelId, string PortName)>();
        var releases = new List<(byte ChannelId, string PortName)>();
        monitor.ReconnectPortClaimer = (channelId, candidate) =>
        {
            claims.Add((channelId, candidate.PortName));
            return true;
        };
        monitor.ReconnectPortReleaser = (channelId, portName) => releases.Add((channelId, portName));

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:SLOTA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:SLOTB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:SLOTA");
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);

        Assert.Equal("COM9", monitor.CurrentPortA?.PortName);
        Assert.Equal("COM6", monitor.CurrentPortB?.PortName);
        Assert.True(transportB.IsOpen);
        Assert.True(replacementA.IsOpen);
        Assert.Equal([(BusChannelIds.ChannelA, "COM9")], claims);
        Assert.Empty(releases);
    }

    [Fact]
    public async Task Reconnect_FailedClaimStaysDegradedAndKeepsSurvivingSlot()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var claimCalls = 0;
        monitor.ReconnectPortClaimer = (_, _) =>
        {
            Interlocked.Increment(ref claimCalls);
            return false;
        };

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:CFAILA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:CFAILB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:CFAILA");
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);

        await WaitUntilAsync(() => Volatile.Read(ref claimCalls) == 1);
        await Task.Delay(80);

        Assert.Equal(BusMonitorState.DegradedReconnecting, monitor.State);
        Assert.Equal(SessionState.Reconnecting, monitor.StateA);
        Assert.Equal(SessionState.Connected, monitor.StateB);
        Assert.True(transportB.IsOpen);
        Assert.Equal(2, factory.CreatedCount);

        transportB.InjectRx("still-here"u8.ToArray());
        await WaitUntilAsync(() => monitor.Frames.SnapshotAll().Any(static f =>
            f.Direction == FrameDirection.Rx && f.ChannelId == BusChannelIds.ChannelB));
    }

    [Fact]
    public async Task Reconnect_ClaimFollowedByOpenFailureReleasesOnlyPendingSlotAndKeepsSurvivor()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var failingReplacement = new LoopbackSerialTransport { EchoWrites = false, NextOpenFailure = SerialErrorKind.PortBusy };
        var factory = new QueueTransportFactory(transportA, transportB, failingReplacement);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var releases = new List<(byte ChannelId, string PortName)>();
        monitor.ReconnectPortClaimer = (_, _) => true;
        monitor.ReconnectPortReleaser = (channelId, portName) => releases.Add((channelId, portName));

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:OPENFAILA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:OPENFAILB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        var returningA = CreatePort("COM9", "usb:10C4:EA60:sn:OPENFAILA");
        discovery.RaisePortsChanged([returningA, portB], [returningA], [portA]);

        await WaitUntilAsync(() => releases.Count == 1);

        Assert.Equal([(BusChannelIds.ChannelA, "COM9")], releases);
        Assert.Equal(BusMonitorState.DegradedReconnecting, monitor.State);
        Assert.Equal(SessionState.Reconnecting, monitor.StateA);
        Assert.Equal(SessionState.Connected, monitor.StateB);
        Assert.True(transportB.IsOpen);
    }

    [Fact]
    public async Task DualUnplugWithLowConfidenceIdentities_AbortsInsteadOfSwappingChannels()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var errors = new List<SessionErrorEventArgs>();
        monitor.ErrorOccurred += (_, args) =>
        {
            lock (errors)
            {
                errors.Add(args);
            }
        };

        var claimCalls = 0;
        monitor.ReconnectPortClaimer = (_, _) =>
        {
            Interlocked.Increment(ref claimCalls);
            return true;
        };

        var portA = CreatePort("COM5", "pnp:USB\\VID_10C4&PID_EA60\\A", DeviceIdentityConfidence.InstanceId);
        var portB = CreatePort("COM6", "pnp:USB\\VID_10C4&PID_EA60\\B", DeviceIdentityConfidence.InstanceId);
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);

        transportB.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.Disconnected);

        lock (errors)
        {
            Assert.Contains(errors, static e => e.Detail == "Error_BusMonitorAmbiguousReconnect");
        }

        discovery.RaisePortsChanged(
            [
                CreatePort("COM9", "pnp:USB\\VID_10C4&PID_EA60\\A", DeviceIdentityConfidence.InstanceId),
                CreatePort("COM10", "pnp:USB\\VID_10C4&PID_EA60\\B", DeviceIdentityConfidence.InstanceId),
            ]);

        await Task.Delay(80);
        Assert.Equal(0, Volatile.Read(ref claimCalls));
        Assert.Equal(BusMonitorState.Disconnected, monitor.State);
    }

    [Fact]
    public async Task DualUnplugWithStableIdentities_ReconnectsBothSlotsInOrder()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var replacementA = new LoopbackSerialTransport { EchoWrites = false };
        var replacementB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB, replacementA, replacementB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var claims = new List<(byte ChannelId, string PortName)>();
        monitor.ReconnectPortClaimer = (channelId, candidate) =>
        {
            claims.Add((channelId, candidate.PortName));
            return true;
        };

        var portA = CreatePort("COM5", "usb:10C4:EA60:sn:DUALA");
        var portB = CreatePort("COM6", "usb:10C4:EA60:sn:DUALB");
        await monitor.StartAsync(CreateOptions(portA, portB));

        transportA.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.State == BusMonitorState.DegradedReconnecting);
        transportB.SimulateDeviceRemoved();
        await WaitUntilAsync(() => monitor.StateA == SessionState.Reconnecting && monitor.StateB == SessionState.Reconnecting);

        discovery.RaisePortsChanged(
            [
                CreatePort("COM9", "usb:10C4:EA60:sn:DUALA"),
                CreatePort("COM10", "usb:10C4:EA60:sn:DUALB"),
            ]);

        await WaitUntilAsync(() => monitor.State == BusMonitorState.Monitoring);

        Assert.Equal("COM9", monitor.CurrentPortA?.PortName);
        Assert.Equal("COM10", monitor.CurrentPortB?.PortName);
        Assert.Equal(2, claims.Count);
        Assert.Contains(claims, static c => c == (BusChannelIds.ChannelA, "COM9"));
        Assert.Contains(claims, static c => c == (BusChannelIds.ChannelB, "COM10"));
        Assert.True(replacementA.IsOpen);
        Assert.True(replacementB.IsOpen);
    }

    [Fact]
    public async Task DemoBusSimulator_ProducesInterleavedRequestResponseTraffic()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        monitor.UpdateFraming(new FramingOptions(FramingMode.Delimiter, DelimiterByte: (byte)'\n'), ReceiveViewMode.Text);
        await monitor.StartAsync(CreateOptions(
            CreatePort(DemoBusPorts.ChannelA, "demo:bus:a"),
            CreatePort(DemoBusPorts.ChannelB, "demo:bus:b")));

        await using var simulator = new DemoBusSimulator(
            transportA,
            transportB,
            TimeSpan.FromMilliseconds(10),
            seed: 7);
        await simulator.StartAsync();

        await WaitUntilAsync(() => monitor.Frames.SnapshotAll().Any(static f =>
            f.Direction == FrameDirection.Rx && f.ChannelId == BusChannelIds.ChannelA));
        await WaitUntilAsync(() => monitor.Frames.SnapshotAll().Any(static f =>
            f.Direction == FrameDirection.Rx && f.ChannelId == BusChannelIds.ChannelB));

        await simulator.StopAsync();
        Assert.False(simulator.IsRunning);

        var payloads = monitor.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Rx)
            .Select(static f => (ChannelId: f.ChannelId, Text: Encoding.UTF8.GetString(f.Payload.Span)))
            .ToArray();

        Assert.Contains(payloads, static p => p.ChannelId == BusChannelIds.ChannelA && p.Text.StartsWith("REQ ", StringComparison.Ordinal));
        Assert.Contains(payloads, static p => p.ChannelId == BusChannelIds.ChannelB && p.Text.StartsWith("RSP ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttachTapClearFramesAndStop_BehaveConsistently()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        var tap = new RecordingTap("monitor-tap");
        monitor.AttachTap(tap);
        monitor.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Hex);
        await monitor.StartAsync(CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:TAPA"),
            CreatePort("COM6", "usb:10C4:EA60:sn:TAPB")));

        transportA.InjectRx("one"u8.ToArray());
        await WaitUntilAsync(() => tap.Frames.Any(static f => f.Direction == FrameDirection.Rx));

        var latestBeforeClear = monitor.Frames.LatestSequenceId;
        monitor.ClearFrames();
        Assert.Equal(0, monitor.Frames.Count);
        Assert.Equal(latestBeforeClear, monitor.Frames.LatestSequenceId);

        monitor.DetachTap("monitor-tap");
        await monitor.StopAsync();
        Assert.Equal(BusMonitorState.Disconnected, monitor.State);
        Assert.False(transportA.IsOpen);
        Assert.False(transportB.IsOpen);
    }

    private static BusMonitorConnectOptions CreateOptions(
        PortDescriptor portA,
        PortDescriptor portB,
        SerialConfig? configA = null) =>
        new(portA, portB, configA ?? new SerialConfig(115200));

    private static PortDescriptor CreatePort(
        string portName,
        string fingerprint,
        DeviceIdentityConfidence confidence = DeviceIdentityConfidence.SerialNumber) =>
        new(
            portName,
            $"Test Adapter ({portName})",
            "Test Adapter",
            "Test Adapter",
            "Test Vendor",
            "TestDriver",
            null,
            true,
            new DeviceIdentity(
                fingerprint,
                confidence,
                "10C4",
                "EA60",
                confidence == DeviceIdentityConfidence.SerialNumber ? "SN" : null,
                null,
                confidence == DeviceIdentityConfidence.TopologyPath ? "1-1" : null));

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition not met within {timeoutMs} ms.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class RecordingTap(string id) : ISessionTap
    {
        private readonly Lock _lock = new();
        private readonly List<DataFrame> _frames = [];

        public string Id { get; } = id;

        public bool IsEnabled { get; set; } = true;

        public IReadOnlyList<DataFrame> Frames
        {
            get
            {
                lock (_lock)
                {
                    return [.. _frames];
                }
            }
        }

        public void OnFrame(in DataFrame frame)
        {
            lock (_lock)
            {
                _frames.Add(frame);
            }
        }
    }

    private sealed class FakeDiscoveryService : IPortDiscoveryService
    {
        public event EventHandler<PortsChangedEventArgs>? PortsChanged;

        public int StartWatchingCount { get; private set; }

        public IReadOnlyList<PortDescriptor> Ports { get; set; } = [];

        public IReadOnlyList<PortDescriptor> GetPorts() => Ports;

        public void StartWatching() => StartWatchingCount++;

        public void StopWatching()
        {
        }

        public void Dispose()
        {
        }

        public void RaisePortsChanged(
            IReadOnlyList<PortDescriptor> current,
            IReadOnlyList<PortDescriptor>? added = null,
            IReadOnlyList<PortDescriptor>? removed = null)
        {
            PortsChanged?.Invoke(this, new PortsChangedEventArgs
            {
                CurrentPorts = current,
                Added = added ?? [],
                Removed = removed ?? [],
            });
        }
    }

    private sealed class QueueTransportFactory : ISerialTransportFactory
    {
        private readonly Queue<ISerialTransport> _transports;
        private int _created;

        public QueueTransportFactory(params ISerialTransport[] transports)
        {
            _transports = new Queue<ISerialTransport>(transports);
        }

        public int CreatedCount => Volatile.Read(ref _created);

        public ISerialTransport Create()
        {
            lock (_transports)
            {
                if (!_transports.TryDequeue(out var transport))
                {
                    throw new InvalidOperationException("No more test transports were configured.");
                }

                Interlocked.Increment(ref _created);
                return transport;
            }
        }
    }
}
