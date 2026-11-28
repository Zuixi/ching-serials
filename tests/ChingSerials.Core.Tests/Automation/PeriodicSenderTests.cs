using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class PeriodicSenderTests
{
    private static PortDescriptor CreateTestPort() =>
        new(
            PortName: "COM5",
            FriendlyName: "Loopback",
            DisplayName: "COM5 · Loopback",
            Description: null,
            Manufacturer: null,
            DriverName: null,
            DeviceInstanceId: null,
            IsUsb: true,
            Identity: new DeviceIdentity("port:com5", DeviceIdentityConfidence.PortNameOnly, null, null, null, null, null));

    [Fact]
    public async Task Start_SendsExactMaxCountFramesAndAutoStops()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(transport);
        await session.ConnectAsync(CreateTestPort(), new SerialConfig());

        await using var sender = new PeriodicSender();
        var stoppedTcs = new TaskCompletionSource<PeriodicSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.StatusChanged += (_, status) =>
        {
            if (!status.IsRunning && status.SentCount >= 3)
            {
                stoppedTcs.TrySetResult(status);
            }
        };

        sender.Start(session, new PeriodicSendOptions(
            new SendRequest("PING", PayloadFormat.Text, LineEnding: LineEndingKind.Lf),
            IntervalMs: 15,
            MaxCount: 3));

        var finalStatus = await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(finalStatus.IsRunning);
        Assert.Equal(3, finalStatus.SentCount);
        Assert.Equal(3, transport.GetWrittenChunksSnapshot().Count);
    }

    [Fact]
    public async Task Start_StopsAutomaticallyWhenSessionDisconnects()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(transport);
        await session.ConnectAsync(CreateTestPort(), new SerialConfig());

        await using var sender = new PeriodicSender();
        var firstSendTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedTcs = new TaskCompletionSource<PeriodicSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

        sender.StatusChanged += (_, status) =>
        {
            if (status.SentCount >= 1)
            {
                firstSendTcs.TrySetResult(true);
            }

            if (!status.IsRunning && status.SentCount >= 1)
            {
                stoppedTcs.TrySetResult(status);
            }
        };

        sender.Start(session, new PeriodicSendOptions(
            new SendRequest("AT", PayloadFormat.Text),
            IntervalMs: 15));

        await firstSendTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisconnectAsync();

        var finalStatus = await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(finalStatus.IsRunning);
        Assert.False(sender.Status.IsRunning);
    }

    [Fact]
    public async Task Start_RejectsInvalidIntervalOrInvalidHexOrDisconnectedImmediately()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(transport);
        await using var sender = new PeriodicSender();

        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Start(
            session,
            new PeriodicSendOptions(new SendRequest("AT", PayloadFormat.Text), IntervalMs: 5)));

        var disconnectedEx = Assert.Throws<SerialTransportException>(() => sender.Start(
            session,
            new PeriodicSendOptions(new SendRequest("AT", PayloadFormat.Text), IntervalMs: 50)));
        Assert.Equal(SerialErrorKind.PortNotFound, disconnectedEx.Kind);

        await session.ConnectAsync(CreateTestPort(), new SerialConfig());

        var badHexEx = Assert.Throws<SerialTransportException>(() => sender.Start(
            session,
            new PeriodicSendOptions(new SendRequest("ZZ", PayloadFormat.Hex), IntervalMs: 50)));
        Assert.Equal(SerialErrorKind.InvalidConfig, badHexEx.Kind);
        Assert.False(sender.Status.IsRunning);
    }

    [Fact]
    public async Task StopAsync_MidRunExitsCleanlyWithoutExceptions()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(transport);
        await session.ConnectAsync(CreateTestPort(), new SerialConfig());

        await using var sender = new PeriodicSender();
        sender.Start(session, new PeriodicSendOptions(new SendRequest("01 02", PayloadFormat.Hex), IntervalMs: 20));
        await Task.Delay(50);

        await sender.StopAsync();
        Assert.False(sender.Status.IsRunning);
    }

    [Fact]
    public async Task RestartOnSameSession_OldRunCleanupDoesNotUnsubscribeNewRunFromDisconnect()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(transport);
        await session.ConnectAsync(CreateTestPort(), new SerialConfig());

        await using var sender = new PeriodicSender();

        // Start run 1 with a short interval, then immediately supersede with run 2 on the SAME session
        // using a very long interval (30s) so the ONLY way run 2 can stop quickly on disconnect is via StateChanged!
        sender.Start(session, new PeriodicSendOptions(new SendRequest("RUN1", PayloadFormat.Text), IntervalMs: 15));
        sender.Start(session, new PeriodicSendOptions(new SendRequest("RUN2", PayloadFormat.Text), IntervalMs: 30_000));

        // Give run 1's finally block time to execute while run 2 is still waiting on its 30s timer.
        await Task.Delay(80);
        Assert.True(sender.Status.IsRunning);

        var stoppedTcs = new TaskCompletionSource<PeriodicSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.StatusChanged += (_, status) =>
        {
            if (!status.IsRunning)
            {
                stoppedTcs.TrySetResult(status);
            }
        };

        await session.DisconnectAsync();

        // If run 1 had unsubscribed run 2's StateChanged handler, this would time out waiting for the 30s tick!
        var finalStatus = await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(finalStatus.IsRunning);
        Assert.False(sender.Status.IsRunning);
    }

    [Fact]
    public async Task MaxCountCompletion_FollowedByStopAsync_AwaitsCleanlyWithoutDeadlock()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(transport);
        await session.ConnectAsync(CreateTestPort(), new SerialConfig());

        await using var sender = new PeriodicSender();
        var doneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.StatusChanged += (_, status) =>
        {
            if (!status.IsRunning && status.SentCount == 2)
            {
                doneTcs.TrySetResult(true);
            }
        };

        sender.Start(session, new PeriodicSendOptions(new SendRequest("PING", PayloadFormat.Text), IntervalMs: 10, MaxCount: 2));
        await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await sender.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(sender.Status.IsRunning);
        Assert.Equal(2, sender.Status.SentCount);
    }

    private static PortSession CreateSession(LoopbackSerialTransport transport) =>
        new(
            new SingleTransportFactory(transport),
            new StubDiscoveryService(),
            new ChecksumRegistry());

    private sealed class SingleTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class StubDiscoveryService : IPortDiscoveryService
    {
        public event EventHandler<PortsChangedEventArgs>? PortsChanged
        {
            add { }
            remove { }
        }

        public IReadOnlyList<PortDescriptor> GetPorts() => [];

        public void StartWatching()
        {
        }

        public void StopWatching()
        {
        }

        public void Dispose()
        {
        }
    }
}
