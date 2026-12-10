using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class CliSessionHostStreamTests
{
    [Fact]
    public async Task StreamModeConsole_UsesVtOutputOnlyAndRestores()
    {
        using var harness = StreamHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Console;
        using var stdin = new MemoryStream();
        var options = HostTestHarness.Options() with { IdleExitMs = 200 };

        var run = harness.RunConnectAsync(options, stdin);
        await HostScenario.WaitForOpenAsync(harness);
        await TestWait.AdvanceUntilAsync(harness.Time, () => run.IsCompleted, "idle exit must end stream mode");

        Assert.Equal(ExitCode.Success, await run);
        Assert.Equal(0, harness.Console.TryEnterRawModeCount);
        Assert.Equal(1, harness.Console.EnableConsoleVtOutputCount);
        Assert.False(harness.Console.SawBracketedPasteRequest);
        Assert.True(harness.Console.RestoreCount >= 1);
        Assert.EndsWith(OutputPump.TerminalResetSequence, harness.Console.StdoutText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamMode_WaitsForTxDrainBeforeArmingIdleExit()
    {
        using var harness = StreamHarness();
        var stdin = new ChannelStdinStream();
        var payload = "command-line\n"u8.ToArray();
        stdin.Enqueue(payload);
        stdin.Complete();

        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Transports.WriteGate = releaseWrite.Task;
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { IdleExitMs = 200 }, stdin);
        var transport = await HostScenario.WaitForOpenAsync(harness);

        await TestWait.UntilAsync(() => transport.WriteCallCount >= 1, "stream input must be written");
        harness.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(run.IsCompleted, "idle exit must not fire before the TX queue drains");

        releaseWrite.TrySetResult();
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "idle exit must fire after the drained stdin reaches the device",
            steps: 100);
        Assert.Equal(ExitCode.Success, await run);
        Assert.Equal(payload, transport.WrittenBytes);
    }

    [Fact]
    public async Task StreamMode_RetainsInterruptedChunkAndWritesItAfterReconnect()
    {
        using var harness = StreamHarness();
        var stdin = new ChannelStdinStream();
        var payload = "must-not-be-lost"u8.ToArray();
        stdin.Enqueue(payload);

        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Transports.WriteGate = releaseFirstWrite.Task;
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { IdleExitMs = 300 }, stdin);
        var first = await HostScenario.WaitForOpenAsync(harness);
        await TestWait.UntilAsync(() => first.WriteCallCount >= 1, "the write must be attempted");
        first.NextWriteError = SerialErrorKind.DeviceRemoved;
        harness.Transports.WriteGate = null;
        releaseFirstWrite.TrySetResult();

        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Created.Count == 2 && harness.Transports.Last!.IsOpen,
            "the host must reconnect after the transient write failure",
            steps: 40);
        var second = harness.Transports.Last!;

        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => second.WrittenBytes.Length >= payload.Length,
            "the retained chunk must be retried after reconnect");
        Assert.Equal(payload, second.WrittenBytes);

        stdin.Complete();
        await TestWait.AdvanceUntilAsync(harness.Time, () => run.IsCompleted, "stream mode must exit after idle");
        Assert.Equal(ExitCode.Success, await run);
    }

    [Fact]
    public async Task StreamMode_ReconnectTimeoutWithUnsentBytes_ExitsFive()
    {
        using var harness = StreamHarness();
        var stdin = new ChannelStdinStream();
        var payload = "cannot-send"u8.ToArray();
        stdin.Enqueue(payload);

        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Transports.WriteGate = releaseFirstWrite.Task;
        var run = harness.RunConnectAsync(
            HostTestHarness.Options() with { ReconnectTimeoutMs = 1_000 },
            stdin);
        var transport = await HostScenario.WaitForOpenAsync(harness);
        await TestWait.UntilAsync(() => transport.WriteCallCount >= 1, "the write must be attempted");
        harness.Discovery.SetPorts([], raiseEvent: false);
        transport.NextWriteError = SerialErrorKind.DeviceRemoved;
        harness.Transports.WriteGate = null;
        releaseFirstWrite.TrySetResult();

        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "the reconnect deadline must end the stream",
            steps: 40);

        Assert.Equal(ExitCode.Disconnected, await run);
        Assert.Contains(CliMessages.UnsentBytes(payload.Length), harness.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamMode_IdleExitIsPausedWhileReconnecting()
    {
        using var harness = StreamHarness();
        using var stdin = new MemoryStream();
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { IdleExitMs = 300 }, stdin);
        var transport = await HostScenario.WaitForOpenAsync(harness);
        await Task.Delay(100);

        harness.Discovery.SetPorts([], raiseEvent: false);
        transport.SimulateDeviceRemoved();
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(run.IsCompleted, "idle exit must not fire while reconnect is pending");

        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "after reconnect the idle deadline may end the stream",
            steps: 40);
        Assert.Equal(ExitCode.Success, await run);
    }

    [Fact]
    public async Task StreamMode_DurationStartsOnlyAfterConnect()
    {
        using var harness = StreamHarness();
        harness.Transports.DelayProvider = harness.Time;
        harness.Transports.OpenDelay = TimeSpan.FromSeconds(1);
        using var stdin = new MemoryStream();

        var run = harness.RunConnectAsync(HostTestHarness.Options() with { DurationMs = 500 }, stdin);
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.False(run.IsCompleted, "the duration timer must not start before the initial connect");

        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Last is { IsOpen: true },
            "the delayed open must complete");
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "the duration timer must end the stream after the connect",
            steps: 20);
        Assert.Equal(ExitCode.Success, await run);
    }

    [Fact]
    public async Task StreamMode_CtrlC_ExitsInterrupted()
    {
        using var harness = StreamHarness();
        using var stdin = new MemoryStream();
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { IdleExitMs = 60_000 }, stdin);
        await HostScenario.WaitForOpenAsync(harness);

        Assert.True(harness.Console.RaiseCtrl(ConsoleCtrlSignal.CtrlC));
        Assert.Equal(ExitCode.Interrupted, await TestWait.RunToExitAsync(run));
    }

    [Fact]
    public async Task StreamMode_MinttyHint_IsPlainText()
    {
        using var harness = StreamHarness();
        harness.Console.HasMinttyHint = true;
        using var stdin = new MemoryStream();

        var run = harness.RunConnectAsync(HostTestHarness.Options() with { IdleExitMs = 200 }, stdin);
        await HostScenario.WaitForOpenAsync(harness);
        await TestWait.AdvanceUntilAsync(harness.Time, () => run.IsCompleted, "idle exit must end the stream");

        Assert.Equal(ExitCode.Success, await run);
        Assert.Contains(CliMessages.MinttyHint(), harness.Console.StderrText, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', harness.Console.StderrText);
    }

    [Fact]
    public async Task StreamMode_PipeStdout_IsRawSafeTextWithoutReset()
    {
        using var harness = StreamHarness();
        using var stdin = new MemoryStream();
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { IdleExitMs = 200 }, stdin);
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.InjectRx("hi"u8);
        await TestWait.UntilAsync(
            () => harness.Console.StdoutAsUtf8.Contains("hi", StringComparison.Ordinal),
            "pipe stdout must receive device text");
        await TestWait.AdvanceUntilAsync(harness.Time, () => run.IsCompleted, "idle exit must end the stream");

        Assert.Equal(ExitCode.Success, await run);
        Assert.Equal("hi", harness.Console.StdoutAsUtf8);
        Assert.DoesNotContain('\u001b', harness.Console.StdoutAsUtf8);
    }

    [Fact]
    public async Task StreamMode_DiskStdout_DefaultsToRawBytePassthrough()
    {
        using var harness = StreamHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Disk;
        using var stdin = new MemoryStream();
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { IdleExitMs = 200 }, stdin);
        var transport = await HostScenario.WaitForOpenAsync(harness);

        byte[] payload = [0xFF, 0x00, 0x80, 0x41];
        transport.InjectRx(payload);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Console.StdoutBytes.Length == payload.Length,
            "disk output must pass raw bytes through");

        Assert.Equal(payload, harness.Console.StdoutBytes);
        await TestWait.AdvanceUntilAsync(harness.Time, () => run.IsCompleted, "idle exit must end the stream");
        Assert.Equal(ExitCode.Success, await run);
    }

    private static HostTestHarness StreamHarness()
    {
        var harness = new HostTestHarness();
        harness.Console.StdinKind = ConsoleHandleKind.Pipe;
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        return harness;
    }
}
