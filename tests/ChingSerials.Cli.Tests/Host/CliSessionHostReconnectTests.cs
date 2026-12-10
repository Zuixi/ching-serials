using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class CliSessionHostReconnectTests
{
    [Fact]
    public async Task WriteThenReadLoopRemoval_RecordsExactlyOneOfEachMarker()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var logPath = Path.Combine(harness.Storage.RootDirectory, "markers.log");
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = logPath });
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.DelayProvider = harness.Time;
        harness.Transports.DelayProvider = harness.Time;
        transport.WriteDelay = TimeSpan.FromMilliseconds(200);
        harness.Transports.WriteDelay = TimeSpan.FromMilliseconds(200);
        transport.NextWriteError = SerialErrorKind.DeviceRemoved;
        harness.Console.EnqueueInput("x\r");
        await TestWait.UntilAsync(() => transport.WriteCallCount >= 1, "the write must be attempted");

        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Created.Count == 2 && harness.Transports.Last!.IsOpen,
            "the write-path removal must arm and complete a reconnect",
            steps: 40);

        Assert.Equal(1, harness.Recorder.CountMarkerPrefix("marker:device_removed:"));
        Assert.Equal(1, harness.Recorder.CountMarkers("marker:disconnected"));
        Assert.Equal(2, harness.Recorder.CountMarkerPrefix("marker:connected:"));
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task FastReplugWithoutPortsChangedEvent_PollRestoresTrackedDtr()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var first = await HostScenario.WaitForOpenAsync(harness);

        harness.Console.EnqueueInput("\u001Ed");
        await TestWait.UntilAsync(() => first.DtrSetCount >= 1, "the d chord must raise DTR");

        harness.Discovery.SetPorts([], raiseEvent: false);
        first.SimulateDeviceRemoved();
        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains("removed, waiting for device", StringComparison.Ordinal),
            "removal must be observed");

        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")], raiseEvent: false);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Created.Count == 2 && harness.Transports.Last!.IsOpen,
            "the 1 s poll must recover the event-swallowed replug",
            steps: 40);

        Assert.True(harness.Transports.Last!.LastOpenConfig?.InitialDtr);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task ReconnectRejectedWithInvalidConfig_ExitsSix()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.OpenErrorForIndex = index => index == 1 ? SerialErrorKind.InvalidConfig : null;
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.SimulateDeviceRemoved();
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "invalid configuration during reconnect must end the host",
            steps: 40);

        Assert.Equal(ExitCode.InvalidConfig, await run);
    }

    [Fact]
    public async Task ReconnectPortBusy_DoesNotExitFourAndRecovers()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.OpenErrorForIndex = index => index == 1 ? SerialErrorKind.PortBusy : null;
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.SimulateDeviceRemoved();
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Created.Count >= 3 && harness.Transports.Last!.IsOpen,
            "a busy reconnect attempt must be retried on a later poll",
            steps: 60);

        Assert.False(run.IsCompleted);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task FingerprintTarget_ReconnectsRenumberedPortWithNotice()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.UsbPort("COM5", "10C4", "EA60", "S1")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options("10C4:EA60"));
        var transport = await HostScenario.WaitForOpenAsync(harness);

        harness.Discovery.SetPorts([], raiseEvent: false);
        transport.SimulateDeviceRemoved();
        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains("removed, waiting for device", StringComparison.Ordinal),
            "removal must be observed");

        harness.Discovery.SetPorts([HostTestHarness.UsbPort("COM9", "10C4", "EA60", "S1")]);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Last?.PortName == "COM9" && harness.Transports.Last.IsOpen,
            "the fingerprint match must reconnect to COM9",
            steps: 40);

        Assert.Contains("COM9 connected (was COM5)", harness.Console.StderrText, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task ReconnectTimeout_ExitsFiveAndStopsAcceptingInput()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { ReconnectTimeoutMs = 1_000 });
        var transport = await HostScenario.WaitForOpenAsync(harness);

        harness.Discovery.SetPorts([], raiseEvent: false);
        transport.SimulateDeviceRemoved();
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "the reconnect deadline must end the interactive session",
            steps: 40);

        Assert.Equal(ExitCode.Disconnected, await run);
    }
}
