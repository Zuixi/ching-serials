using System.Text;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class QuickCommandSequenceRunnerTests
{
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

    private sealed class SingleLoopbackFactory(LoopbackSerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    [Fact]
    public async Task Start_SendsCommandsInOrderIncludingMixedAndCompletes()
    {
        await using var loopback = new LoopbackSerialTransport();
        await using var session = new PortSession(
            new SingleLoopbackFactory(loopback),
            new StubDiscoveryService(),
            new ChecksumRegistry());
        await using var runner = new QuickCommandSequenceRunner();

        var port = new PortDescriptor(
            PortName: "COM99",
            FriendlyName: "Loopback",
            DisplayName: "Loopback",
            Description: null,
            Manufacturer: null,
            DriverName: null,
            DeviceInstanceId: null,
            IsUsb: false,
            Identity: new DeviceIdentity("test", DeviceIdentityConfidence.PortNameOnly, null, null, null, null, null));
        await session.ConnectAsync(port, new SerialConfig());

        var completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenIndexes = new List<int>();
        runner.StatusChanged += (_, status) =>
        {
            if (status.IsRunning && status.CurrentIndex > 0)
            {
                seenIndexes.Add(status.CurrentIndex);
            }
            else if (!status.IsRunning && seenIndexes.Count > 0)
            {
                completedTcs.TrySetResult();
            }
        };

        var commands = new List<QuickCommand>
        {
            new("1", "Ping", "AT", PayloadFormat.Text, LineEnding: LineEndingKind.Lf, DelayAfterMs: 10),
            new("2", "Hex", "AA 55", PayloadFormat.Hex, DelayAfterMs: 10),
            new("3", "Mix", @"OK\x0D\x0A", PayloadFormat.Mixed, DelayAfterMs: 10),
        };

        runner.Start(session, commands, defaultDelayMs: 20);
        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([1, 2, 3], seenIndexes);
        Assert.False(runner.Status.IsRunning);

        var txFrames = session.Frames.SnapshotAll().Where(static f => f.Direction == FrameDirection.Tx).ToList();
        Assert.Equal(3, txFrames.Count);
        Assert.Equal("AT\n", Encoding.UTF8.GetString(txFrames[0].Payload.Span));
        Assert.Equal(new byte[] { 0xAA, 0x55 }, txFrames[1].Payload.ToArray());
        Assert.Equal("OK\r\n", Encoding.UTF8.GetString(txFrames[2].Payload.Span));
    }

    [Fact]
    public async Task Start_DisconnectMidSequence_StopsImmediately()
    {
        await using var loopback = new LoopbackSerialTransport();
        await using var session = new PortSession(
            new SingleLoopbackFactory(loopback),
            new StubDiscoveryService(),
            new ChecksumRegistry());
        await using var runner = new QuickCommandSequenceRunner();

        var port = new PortDescriptor(
            PortName: "COM99",
            FriendlyName: "Loopback",
            DisplayName: "Loopback",
            Description: null,
            Manufacturer: null,
            DriverName: null,
            DeviceInstanceId: null,
            IsUsb: false,
            Identity: new DeviceIdentity("test", DeviceIdentityConfidence.PortNameOnly, null, null, null, null, null));
        await session.ConnectAsync(port, new SerialConfig());

        var firstSentTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.StatusChanged += (_, status) =>
        {
            if (status.IsRunning && status.CurrentIndex == 1)
            {
                firstSentTcs.TrySetResult();
            }
            else if (!status.IsRunning && firstSentTcs.Task.IsCompleted)
            {
                stoppedTcs.TrySetResult();
            }
        };

        var commands = new List<QuickCommand>
        {
            new("1", "Step 1", "AT+1", DelayAfterMs: 5000),
            new("2", "Step 2", "AT+2", DelayAfterMs: 5000),
            new("3", "Step 3", "AT+3", DelayAfterMs: 5000),
        };

        runner.Start(session, commands, defaultDelayMs: 5000);
        await firstSentTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await session.DisconnectAsync();
        await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(runner.Status.IsRunning);
        Assert.True(runner.Status.CurrentIndex <= 1);
    }
}
