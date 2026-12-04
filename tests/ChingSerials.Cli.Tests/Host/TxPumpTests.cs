using System.Text;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Tests.Host.Fakes;
using ChingSerials.Cli.Tests.TestHelpers;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class TxPumpTests
{
    [Fact]
    public async Task Interactive_WhenDisconnected_DiscardsInsteadOfBlocking()
    {
        var (session, _, _, _, console) = await ConnectedSessionAsync();
        await using var _session = session;
        await session.DisconnectAsync();

        var notices = CreateNotices(console);
        await using var pump = new TxPump(session, streamMode: false, notices, _ => Task.CompletedTask, _ => Task.CompletedTask);
        pump.Start();

        Assert.False(pump.TryEnqueue("abc"u8.ToArray()));
        await TestWait.UntilAsync(
            () => console.StderrText.Contains(CliMessages.InputDiscarded(), StringComparison.Ordinal),
            "discarded input must be reported");
        Assert.Equal(0, pump.UnsentByteCount);
    }

    [Fact]
    public async Task Interactive_WhenQueueIsFull_DropsWithNoticeAndKeepsAccounting()
    {
        var (session, transport, _, _, console) = await ConnectedSessionAsync();
        await using var _session = session;
        transport.WriteDelay = TimeSpan.FromMilliseconds(150);

        var notices = CreateNotices(console);
        await using var pump = new TxPump(session, streamMode: false, notices, _ => Task.CompletedTask, _ => Task.CompletedTask);
        pump.Start();

        var rejected = 0;
        for (var index = 0; index < TxPump.Capacity + 40; index++)
        {
            if (!pump.TryEnqueue(Encoding.ASCII.GetBytes($"chunk-{index};")))
            {
                rejected++;
            }
        }

        Assert.True(rejected > 0, "the bounded queue must reject interactive input when full");
        await TestWait.UntilAsync(
            () => console.StderrText.Contains(CliMessages.InputDropped(), StringComparison.Ordinal),
            "queue-full drop must be reported");

        transport.WriteDelay = TimeSpan.Zero;
        await TestWait.UntilAsync(() => pump.UnsentByteCount == 0, "accepted chunks must eventually drain");
    }

    [Fact]
    public async Task Stream_RetainsChunkAcrossDeviceRemovedAndWritesItAfterReconnect()
    {
        var (session, first, factory, descriptor, console) = await ConnectedSessionAsync();
        await using var _session = session;

        var transient = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notices = CreateNotices(console);
        await using var pump = new TxPump(
            session,
            streamMode: true,
            notices,
            _ =>
            {
                transient.TrySetResult();
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);
        pump.Start();

        first.NextWriteError = SerialErrorKind.DeviceRemoved;
        var payload = "retained-chunk"u8.ToArray();
        var write = pump.WriteAsync(payload, CancellationToken.None);

        await TestWait.UntilAsync(() => pump.UnsentByteCount == payload.Length, "chunk must stay pending after a transient failure");
        await transient.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await TestWait.UntilAsync(
            () => session.State != SessionState.Connected,
            "the session must observe the device removal before reconnecting");
        await session.ConnectAsync(descriptor, new SerialConfig(), CancellationToken.None);
        var second = factory.Last
            ?? throw new InvalidOperationException("the reconnect did not create a transport");
        pump.NotifyConnected();

        await write.WaitAsync(TimeSpan.FromSeconds(5));
        await TestWait.UntilAsync(() => pump.UnsentByteCount == 0, "retained chunk must be written after reconnect");
        Assert.Equal(payload, second.WrittenBytes);
    }

    [Fact]
    public async Task Stream_PortNotFoundRetriesWithoutDroppingTheChunk()
    {
        var (session, first, _, _, console) = await ConnectedSessionAsync();
        await using var _session = session;

        first.NextWriteError = SerialErrorKind.PortNotFound;
        var notices = CreateNotices(console);
        await using var pump = new TxPump(session, streamMode: true, notices, _ => Task.CompletedTask, _ => Task.CompletedTask);
        pump.Start();

        var payload = "once-more"u8.ToArray();
        await pump.WriteAsync(payload, CancellationToken.None);
        await TestWait.UntilAsync(() => pump.UnsentByteCount == 0, "the retry must complete");

        Assert.Equal(payload, first.WrittenBytes);
    }

    [Fact]
    public async Task Interactive_TransientFailureDiscardsTheChunk()
    {
        var (session, first, _, _, console) = await ConnectedSessionAsync();
        await using var _session = session;

        var notices = CreateNotices(console);
        await using var pump = new TxPump(session, streamMode: false, notices, _ => Task.CompletedTask, _ => Task.CompletedTask);
        pump.Start();

        first.NextWriteError = SerialErrorKind.DeviceRemoved;
        Assert.True(pump.TryEnqueue("lost"u8.ToArray()));
        await TestWait.UntilAsync(
            () => pump.UnsentByteCount == 0 && console.StderrText.Contains(CliMessages.InputDiscarded(), StringComparison.Ordinal),
            "interactive input must be discarded on a transient failure, never replayed");
    }

    [Fact]
    public async Task FatalWriteFailure_InvokesFatalCallbackOnce()
    {
        var (session, first, _, _, console) = await ConnectedSessionAsync();
        await using var _session = session;

        var fatal = 0;
        var notices = CreateNotices(console);
        await using var pump = new TxPump(
            session,
            streamMode: false,
            notices,
            _ => Task.CompletedTask,
            _ =>
            {
                Interlocked.Increment(ref fatal);
                return Task.CompletedTask;
            });
        pump.Start();

        first.NextWriteError = SerialErrorKind.WriteFailed;
        Assert.True(pump.TryEnqueue("boom"u8.ToArray()));
        await TestWait.UntilAsync(() => Volatile.Read(ref fatal) == 1, "fatal write failure must be reported");
        Assert.Equal(0, pump.UnsentByteCount);
    }

    private static async Task<(PortSession Session, FakeSerialTransport Transport, FakeSerialTransportFactory Factory, PortDescriptor Descriptor, FakeConsoleDriver Console)>
        ConnectedSessionAsync()
    {
        var factory = new FakeSerialTransportFactory();
        var discovery = new FakePortDiscoveryService();
        var descriptor = HostTestHarness.VirtualPort("COM5");
        discovery.SetPorts([descriptor]);
        var session = new PortSession(factory, discovery, new ChecksumRegistry());
        await session.ConnectAsync(descriptor, new SerialConfig(), CancellationToken.None);
        var transport = factory.Last
            ?? throw new InvalidOperationException("the fake factory did not create a transport");
        return (session, transport, factory, descriptor, new FakeConsoleDriver());
    }

    private static NoticeWriter CreateNotices(FakeConsoleDriver console)
    {
        var gate = new ConsoleWriteGate(console);
        return new NoticeWriter(console, gate, new FakeTimeProvider(), quiet: false);
    }
}
