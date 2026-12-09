using System.Reflection;
using System.Text;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Core;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class CliSessionHostTests
{
    [Fact]
    public async Task InitialTransportConfig_KeepsPinsLowAndCoreAutoReconnectDisabled()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        using var host = harness.CreateHost(HostTestHarness.Options());

        var run = host.RunAsync();
        var transport = await HostScenario.WaitForOpenAsync(harness);

        Assert.False(transport.LastOpenConfig?.InitialDtr);
        Assert.False(transport.LastOpenConfig?.InitialRts);
        Assert.Equal(115200, transport.LastOpenConfig?.BaudRate);

        var session = GetSession(host);
        Assert.False(session.AutoReconnectEnabled);

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task ExplicitDtrAndRtsFlags_AreAppliedToTheInitialConfig()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var options = HostTestHarness.Options() with { Dtr = true, Rts = true };

        var run = harness.RunConnectAsync(options);
        var transport = await HostScenario.WaitForOpenAsync(harness);

        Assert.True(transport.LastOpenConfig?.InitialDtr);
        Assert.True(transport.LastOpenConfig?.InitialRts);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task ReceiveBytes_AppearUnframedInArrivalOrder()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.InjectRx("first"u8);
        transport.InjectRx("second"u8);
        await TestWait.UntilAsync(
            () => harness.Console.StdoutText.Contains("firstsecond", StringComparison.Ordinal),
            "RX chunks must be passed through unframed and in order");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task TypedBytes_AreEncodedAndWrittenToTheDevice()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        harness.Console.EnqueueInput("abc\r");
        await TestWait.UntilAsync(
            () => Encoding.ASCII.GetString(transport.WrittenBytes).Contains("abc", StringComparison.Ordinal),
            "typed bytes must reach the transport");

        Assert.Equal("abc\r", Encoding.ASCII.GetString(transport.WrittenBytes));
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task FinalDrain_FlushesQueuedRxBeforeExit()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var logPath = Path.Combine(harness.Storage.RootDirectory, "drain.log");
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = logPath });
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.InjectRx("tail"u8);
        await TestWait.UntilAsync(
            () => harness.Recorder.Frames.Any(frame =>
                frame.Direction == FrameDirection.Rx
                && frame.Payload.Span.SequenceEqual("tail"u8)),
            "the recorder must observe the queued RX frame before exit");

        var exit = await HostScenario.ExitWithEscapeAsync(run, harness.Console);
        Assert.Equal(ExitCode.Success, exit);
        Assert.Contains("tail", harness.Console.StdoutText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsoleExit_RestoresModesAndRequestsBracketedPaste()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        await HostScenario.WaitForOpenAsync(harness);

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
        Assert.True(harness.Console.SawBracketedPasteRequest);
        Assert.True(harness.Console.RestoreCount >= 1);
        Assert.True(harness.Console.CancelPendingReadCount > 0);
        Assert.False(harness.Console.CtrlHandlerRegistered);
    }

    [Fact]
    public async Task InteractiveEscape_ExitsZeroWithoutForwardingTheEscape()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        harness.Console.EnqueueInput("ok");
        await TestWait.UntilAsync(
            () => transport.WrittenBytes.Length > 0,
            "typed input before exit must be forwarded");

        var exit = await HostScenario.ExitWithEscapeAsync(run, harness.Console);
        Assert.Equal(ExitCode.Success, exit);
        Assert.True(Array.IndexOf(transport.WrittenBytes, (byte)0x1D) < 0);
    }

    [Fact]
    public async Task InputWhileAwaitingReconnect_IsDiscardedAndNeverReplayed()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        harness.Discovery.SetPorts([], raiseEvent: false);
        transport.SimulateDeviceRemoved();
        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains("removed, waiting for device", StringComparison.Ordinal),
            "the host must report that it is waiting for the removed device");

        harness.Console.EnqueueInput("abc\r");
        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains(CliMessages.InputDiscarded(), StringComparison.Ordinal),
            "input while disconnected must be discarded");

        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Created.Count == 2 && harness.Transports.Last!.IsOpen,
            "the host must reconnect through its single-flight controller");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
        Assert.DoesNotContain("abc", Encoding.ASCII.GetString(harness.Transports.Last!.WrittenBytes));
    }

    [Fact]
    public async Task ChordsWhileDisconnected_ReportNotConnected()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        harness.Discovery.SetPorts([], raiseEvent: false);
        transport.SimulateDeviceRemoved();
        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains("removed, waiting for device", StringComparison.Ordinal),
            "removal must be observed");

        harness.Console.EnqueueInput("\u001Eb");
        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains(CliMessages.NotConnected(), StringComparison.Ordinal),
            "a break chord while disconnected must print not connected");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task ManualReconnectChord_ReopensThePortWithoutExiting()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        await HostScenario.WaitForOpenAsync(harness);

        harness.Console.EnqueueInput("\u001Ec");
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Created.Count == 2 && harness.Transports.Last!.IsOpen,
            "the manual reconnect chord must close and reopen the port");

        Assert.False(run.IsCompleted);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task ReadFailure_ExitsOne()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.SimulateReadError(SerialErrorKind.ReadFailed);
        Assert.Equal(ExitCode.Error, await TestWait.RunToExitAsync(run));
        Assert.Contains("failed", harness.Console.StderrText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WriteFailure_ExitsOneInsteadOfHanging()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.NextWriteError = SerialErrorKind.WriteFailed;
        harness.Console.EnqueueInput("x");
        Assert.Equal(ExitCode.Error, await TestWait.RunToExitAsync(run));
    }

    [Fact]
    public async Task SessionPortNotFound_OnWrite_DoesNotExitThree()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.NextWriteError = SerialErrorKind.PortNotFound;
        harness.Console.EnqueueInput("x");
        await Task.Delay(100);

        Assert.False(run.IsCompleted, "a session-time PortNotFound must never map to exit 3");
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task SessionPortNotFound_UnderNoReconnect_ExitsFive()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { NoReconnect = true });
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.NextWriteError = SerialErrorKind.PortNotFound;
        harness.Console.EnqueueInput("x");
        Assert.Equal(ExitCode.Disconnected, await TestWait.RunToExitAsync(run));
    }

    [Fact]
    public async Task DeviceRemoved_UnderNoReconnect_ExitsFive()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { NoReconnect = true });
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.SimulateDeviceRemoved();
        Assert.Equal(ExitCode.Disconnected, await TestWait.RunToExitAsync(run));
        Assert.Contains(CliMessages.DeviceRemoved("COM5"), harness.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitialBusy_ExitsFour()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.OpenErrorForIndex = _ => SerialErrorKind.PortBusy;

        var exit = await TestWait.RunToExitAsync(harness.RunConnectAsync(HostTestHarness.Options()));
        Assert.Equal(ExitCode.PortBusy, exit);
        Assert.Single(harness.Transports.Created);
    }

    [Fact]
    public async Task MissingPort_ExitsThreeWithoutOpeningAnything()
    {
        using var harness = new HostTestHarness();
        var exit = await TestWait.RunToExitAsync(harness.RunConnectAsync(HostTestHarness.Options()));
        Assert.Equal(ExitCode.PortNotFound, exit);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task InvalidSerialConfiguration_ExitsSixBeforeOpening()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);

        var exit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options() with { Baud = 10 }));
        Assert.Equal(ExitCode.InvalidConfig, exit);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task ExistingLogFile_ExitsTwoWithoutOpening()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var logPath = Path.Combine(harness.Storage.RootDirectory, "existing.log");
        await File.WriteAllTextAsync(logPath, "keep-me");

        var exit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = logPath }));

        Assert.Equal(ExitCode.Usage, exit);
        Assert.Empty(harness.Transports.Created);
        Assert.Equal("keep-me", await File.ReadAllTextAsync(logPath));
    }

    [Fact]
    public async Task LogPathThatIsADirectory_ExitsTwoWithoutOpening()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var directory = Path.Combine(harness.Storage.RootDirectory, "logs");
        Directory.CreateDirectory(directory);

        var exit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = directory }));

        Assert.Equal(ExitCode.Usage, exit);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task FailedInitialConnect_DeletesOnlyTheLogFileCreatedByThisRun()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.OpenErrorForIndex = _ => SerialErrorKind.PortBusy;

        var createdLog = Path.Combine(harness.Storage.RootDirectory, "created.log");
        var createdExit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = createdLog }));
        Assert.Equal(ExitCode.PortBusy, createdExit);
        Assert.False(File.Exists(createdLog));

        using var second = new HostTestHarness();
        second.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        second.Transports.OpenErrorForIndex = _ => SerialErrorKind.PortBusy;
        var existingLog = Path.Combine(second.Storage.RootDirectory, "existing.log");
        await File.WriteAllTextAsync(existingLog, "keep");
        var overwrittenExit = await TestWait.RunToExitAsync(
            second.RunConnectAsync(HostTestHarness.Options() with
            {
                LogPath = existingLog,
                LogOverwrite = true,
            }));
        Assert.Equal(ExitCode.PortBusy, overwrittenExit);
        Assert.Equal("keep", await File.ReadAllTextAsync(existingLog));
    }

    [Fact]
    public async Task NormalExit_DisconnectsBeforeRecorderStopAndReportsBytes()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var logPath = Path.Combine(harness.Storage.RootDirectory, "session.log");
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = logPath });
        await HostScenario.WaitForOpenAsync(harness);

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));

        Assert.True(harness.Recorder.DisconnectedMarkerBeforeStop);
        Assert.Equal(_expectedRecorderCalls, harness.Recorder.Calls.ToArray());
        Assert.Contains("logged", harness.Console.StderrText, StringComparison.Ordinal);
        Assert.Contains(logPath, harness.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecorderError_WritesNonThrottledLoggingStoppedNotice()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var logPath = Path.Combine(harness.Storage.RootDirectory, "errors.log");
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = logPath, Quiet = true });
        await HostScenario.WaitForOpenAsync(harness);

        harness.Recorder.RaiseError("disk full");
        harness.Recorder.RaiseError("disk full");
        await TestWait.UntilAsync(
            () => CountOccurrences(harness.Console.StderrText, CliMessages.LoggingStopped("disk full")) == 2,
            "logging stopped must not be throttled even with --quiet");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task RecorderStartFailure_IsReportedOnceAndExitsOne()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Recorder.StartFails = true;
        var logPath = Path.Combine(harness.Storage.RootDirectory, "cannot.log");

        var exit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = logPath }));

        Assert.Equal(ExitCode.Error, exit);
        Assert.Equal(1, CountOccurrences(harness.Console.StderrText, "cannot open log file"));
        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public async Task StderrNotAVtCapableConsole_ReceivesPlainNotices()
    {
        using var harness = new HostTestHarness();
        harness.Console.StderrKind = ConsoleHandleKind.Pipe;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        await HostScenario.WaitForOpenAsync(harness);

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
        Assert.DoesNotContain('\u001b', harness.Console.StderrText);
        Assert.Contains("COM5", harness.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StderrVtConsole_ReceivesDimStyledNotices()
    {
        using var harness = new HostTestHarness();
        harness.Console.StderrKind = ConsoleHandleKind.Console;
        harness.Console.IsStderrVtEnabled = true;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        await HostScenario.WaitForOpenAsync(harness);

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
        Assert.Contains("\u001b[2m", harness.Console.StderrText, StringComparison.Ordinal);
        Assert.Contains("\u001b[0m", harness.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quiet_SuppressesNoticesButNotErrors()
    {
        using var harness = new HostTestHarness();
        var exit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options() with { Quiet = true }));

        Assert.Equal(ExitCode.PortNotFound, exit);
        Assert.Contains(CliMessages.PortNotFound("COM5"), harness.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsbWithoutRx_AfterThreeSeconds_PrintsDtrHint()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.UsbPort("COM5", "10C4", "EA60", "S1")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        await HostScenario.WaitForOpenAsync(harness);

        harness.Time.Advance(TimeSpan.FromSeconds(3));
        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains(CliMessages.DtrHint(), StringComparison.Ordinal),
            "the DTR hint must appear after 3 s without RX");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task UsbWithRx_DoesNotPrintDtrHint()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.UsbPort("COM5", "10C4", "EA60", "S1")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        transport.InjectRx("x"u8);
        await TestWait.UntilAsync(() => harness.Console.StdoutText.Contains('x'), "RX must be processed");
        harness.Time.Advance(TimeSpan.FromSeconds(3));
        await Task.Delay(50);

        Assert.DoesNotContain(CliMessages.DtrHint(), harness.Console.StderrText, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task WaitForMissingTarget_TimesOutWithExitThree()
    {
        using var harness = new HostTestHarness();
        var options = HostTestHarness.Options() with { Wait = true, WaitTimeoutMs = 500 };

        var run = harness.RunConnectAsync(options);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "the wait deadline must end the command");

        Assert.Equal(ExitCode.PortNotFound, await run);
        Assert.True(harness.Discovery.StartWatchingCount > 0);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task EscapeDuringWait_CancelsWithExitThree()
    {
        using var harness = new HostTestHarness();
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { Wait = true });

        harness.Console.EnqueueInput("\u001D");
        Assert.Equal(ExitCode.PortNotFound, await TestWait.RunToExitAsync(run));
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task WaitRecoversFromAnArrivalWhoseEventWasSwallowed()
    {
        using var harness = new HostTestHarness();
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { Wait = true });
        await TestWait.UntilAsync(() => harness.Discovery.StartWatchingCount > 0, "watch must start");

        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")], raiseEvent: false);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Last is { IsOpen: true },
            "the 1 s poll must recover the swallowed arrival");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task WaitRetriesBusyPortUntilDeadlineThenExitsFour()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.OpenErrorForIndex = _ => SerialErrorKind.PortBusy;
        var options = HostTestHarness.Options() with
        {
            Wait = true,
            WaitTimeoutMs = 1_500,
        };

        var run = harness.RunConnectAsync(options);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => run.IsCompleted,
            "a busy port must be retried until the wait deadline",
            steps: 40);

        Assert.Equal(ExitCode.PortBusy, await run);
        Assert.True(harness.Transports.Created.Count >= 2);
    }

    [Fact]
    public async Task ConsoleModes_AreRestoredWhenDisconnectThrows()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);
        transport.CloseException = new IOException("close failed");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
        Assert.True(harness.Console.RestoreCount >= 1);
    }

    [Fact]
    public async Task ConsoleModes_AreRestoredWhenSessionDisposeThrows()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);
        transport.ThrowOnDispose = true;

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
        Assert.True(harness.Console.RestoreCount >= 1);
    }

    [Fact]
    public async Task WaitOnUnrecordedLastDevice_ExitsThreeImmediately()
    {
        using var harness = new HostTestHarness();
        var options = HostTestHarness.Options("last") with
        {
            NoProfile = false,
            Wait = true,
        };

        var exit = await TestWait.RunToExitAsync(harness.RunConnectAsync(options), timeoutMs: 2_000);
        Assert.Equal(ExitCode.PortNotFound, exit);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task WaitForMissingTarget_EntersRawModeEarlyAndKeepsInteractiveTypingWorkingAfterConnect()
    {
        using var harness = new HostTestHarness();
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { Wait = true });

        await TestWait.UntilAsync(
            () => harness.Discovery.StartWatchingCount > 0 && harness.Console.TryEnterRawModeCount == 1,
            "interactive --wait must enter raw mode before the target arrives");

        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Last is { IsOpen: true },
            "port must open after the 300 ms driver settle delay");

        // With sticky FakeConsoleDriver cancellation, typing and Ctrl+] prove CancelPendingRead was never tripped early.
        Assert.Equal(0, harness.Console.CancelPendingReadCount);
        harness.Console.EnqueueInput("ping\r");
        await TestWait.UntilAsync(
            () => Encoding.ASCII.GetString(harness.Transports.Last!.WrittenBytes) == "ping\r",
            "keyboard typing must still work after --wait connects");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task EscapeDuringBusyWait_CancelsWithExitThree()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.OpenErrorForIndex = _ => SerialErrorKind.PortBusy;

        var run = harness.RunConnectAsync(HostTestHarness.Options() with { Wait = true });
        await TestWait.UntilAsync(
            () => harness.Transports.Created.Count >= 1,
            "first busy open attempt must occur");

        harness.Console.EnqueueInput("\u001D");
        Assert.Equal(ExitCode.PortNotFound, await TestWait.RunToExitAsync(run));
    }

    [Fact]
    public async Task LogPathInMissingSubdirectory_CreatesParentAndRecords()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var logPath = Path.Combine(harness.Storage.RootDirectory, "nested", "logs", "session.log");

        var run = harness.RunConnectAsync(HostTestHarness.Options() with { LogPath = logPath });
        await HostScenario.WaitForOpenAsync(harness);

        Assert.True(File.Exists(logPath));
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task ExistingLogFile_WithMissingPortAndWait_ExitsTwoImmediately()
    {
        using var harness = new HostTestHarness();
        var logPath = Path.Combine(harness.Storage.RootDirectory, "existing.log");
        await File.WriteAllTextAsync(logPath, "keep-me");

        var exit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options("COM999") with { Wait = true, LogPath = logPath }),
            timeoutMs: 2_000);

        Assert.Equal(ExitCode.Usage, exit);
        Assert.Equal(0, harness.Discovery.StartWatchingCount);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task EmptyExplicitTarget_ExitsThreeWithoutOpeningOnlyPort()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);

        var exit = await TestWait.RunToExitAsync(
            harness.RunConnectAsync(HostTestHarness.Options(string.Empty) with { Wait = true }),
            timeoutMs: 2_000);

        Assert.Equal(ExitCode.PortNotFound, exit);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task ChordTimeout_FiresFromFlushTimerWithoutFurtherInput()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        await HostScenario.WaitForOpenAsync(harness);

        harness.Console.EnqueueInput("\u001E");
        await Task.Delay(50);

        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Console.StderrText.Contains("chord cancelled", StringComparison.Ordinal),
            "flush timer must cancel an armed chord after 2 s without another keypress",
            steps: 40);

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task DefaultConnect_InputTypedDuringSlowOpen_ReachesDeviceAndEscapeExitsZero()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.DelayProvider = harness.Time;
        harness.Transports.OpenDelay = TimeSpan.FromMilliseconds(500);

        var run = harness.RunConnectAsync(HostTestHarness.Options());
        await TestWait.UntilAsync(
            () => harness.Transports.Created.Count == 1,
            "initial slow open must be in progress");

        // On the default (non---wait) path the reader must not start early and swallow keystrokes.
        harness.Console.EnqueueInput("help\r");
        await Task.Delay(30);
        Assert.False(run.IsCompleted);

        await TestWait.AdvanceUntilAsync(
            harness.Time,
            () => harness.Transports.Last is { IsOpen: true } transport
                && Encoding.ASCII.GetString(transport.WrittenBytes) == "help\r",
            "once open completes, input typed during slow open must reach the device");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
        Assert.Equal("help\r", Encoding.ASCII.GetString(harness.Transports.Last!.WrittenBytes));
    }

    [Fact]
    public async Task Echo_DoesNotEchoInputDroppedWhenTxQueueIsFull()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.DelayProvider = harness.Time;
        harness.Transports.WriteDelay = TimeSpan.FromSeconds(10);

        var run = harness.RunConnectAsync(HostTestHarness.Options() with { Echo = true });
        await HostScenario.WaitForOpenAsync(harness);

        // First chunk enters WriteAsync; next 256 fill the bounded TX queue; overflow must not echo.
        for (var index = 0; index < TxPump.Capacity + 5; index++)
        {
            harness.Console.EnqueueInput($"k{index};");
        }

        await TestWait.UntilAsync(
            () => harness.Console.StderrText.Contains(CliMessages.InputDropped(), StringComparison.Ordinal),
            "overflowing TX chunks must trigger the input-dropped notice");

        var overflowMarker = $"k{TxPump.Capacity + 4};";
        Assert.DoesNotContain(overflowMarker, harness.Console.StdoutText, StringComparison.Ordinal);

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task InteractiveSafeMode_DropsStaleMouseAndFocusReportsBeforeTx()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        harness.Console.EnqueueInput("hi\u001b[<65;83;28M\u001b[M !#\u001b[35;10;20M\u001b[I\u001b[O!");
        await TestWait.UntilAsync(
            () => Encoding.ASCII.GetString(transport.WrittenBytes) == "hi!",
            "only real keyboard characters must reach TX in --vt safe mode");

        Assert.Equal("hi!", Encoding.ASCII.GetString(transport.WrittenBytes));
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task InteractiveRawMode_ForwardsMouseReportsToRemoteTui()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { Vt = VtPolicy.Raw });
        var transport = await HostScenario.WaitForOpenAsync(harness);

        const string mouseClick = "\u001b[<0;10;20M";
        harness.Console.EnqueueInput(mouseClick);
        await TestWait.UntilAsync(
            () => Encoding.ASCII.GetString(transport.WrittenBytes) == mouseClick,
            "--vt raw must forward intentional TUI mouse reports unchanged");

        Assert.Equal(mouseClick, Encoding.ASCII.GetString(transport.WrittenBytes));
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task InteractiveDiskRedirect_WithoutExplicitVtRaw_StillDropsMouseAndFocusReports()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdinKind = ConsoleHandleKind.Console;
        harness.Console.StdoutKind = ConsoleHandleKind.Disk;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);

        // Implicit disk-redirect Raw applies only to output; input filtering must remain active.
        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        byte[] rxPayload = [0xFF, 0x00, 0x41];
        transport.InjectRx(rxPayload);
        harness.Console.EnqueueInput("\u001b[<65;83;28M\u001b[M !#\u001b[35;10;20M\u001b[I\u001b[Ook");

        await TestWait.UntilAsync(
            () => Encoding.ASCII.GetString(transport.WrittenBytes) == "ok"
                  && harness.Console.StdoutBytes.Length == rxPayload.Length,
            "mouse/focus reports must be dropped while raw RX bytes still pass through to disk");

        Assert.Equal("ok", Encoding.ASCII.GetString(transport.WrittenBytes));
        Assert.Equal(rxPayload, harness.Console.StdoutBytes);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task InteractiveDiskRedirect_WithConsoleStderr_RoutesControlViaStderrAndKeepsDiskPure()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdinKind = ConsoleHandleKind.Console;
        harness.Console.StdoutKind = ConsoleHandleKind.Disk;
        harness.Console.StderrKind = ConsoleHandleKind.Console;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);

        var run = harness.RunConnectAsync(HostTestHarness.Options());
        var transport = await HostScenario.WaitForOpenAsync(harness);

        byte[] rxPayload = [0x01, 0x02, 0x03];
        transport.InjectRx(rxPayload);
        await TestWait.UntilAsync(
            () => harness.Console.StdoutBytes.Length == rxPayload.Length,
            "raw RX bytes must reach disk stdout");

        Assert.True(harness.Console.SawBracketedPasteRequest);
        Assert.Equal(2, harness.Console.StartupControlTarget);
        Assert.Equal(rxPayload, harness.Console.StdoutBytes);
        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    [Fact]
    public async Task InteractiveRawMode_ForwardsBracketedPasteDelimitersOnlyWhenDeviceEnabled2004h()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = harness.RunConnectAsync(HostTestHarness.Options() with { Vt = VtPolicy.Raw });
        var transport = await HostScenario.WaitForOpenAsync(harness);

        // Before the device requests ?2004h, delimiters are stripped (no 200~/201~ garbage).
        harness.Console.EnqueueInput("\u001b[200~sh\u001d!\u001b[201~");
        await TestWait.UntilAsync(
            () => Encoding.ASCII.GetString(transport.WrittenBytes) == "sh\u001d!",
            "plain --vt raw shell must receive stripped paste without exiting on inner Ctrl+]");

        // Once a remote TUI enables ?2004h, delimiters forward verbatim while still protecting Ctrl+].
        transport.InjectRx("\u001b[?2004h"u8);
        await TestWait.UntilAsync(
            () => harness.Console.StdoutText.Contains("\u001b[?2004h", StringComparison.Ordinal),
            "device ?2004h must be observed by OutputPump");

        const string tuiPaste = "\u001b[200~vim\u001d!\u001b[201~";
        harness.Console.EnqueueInput(tuiPaste);
        await TestWait.UntilAsync(
            () => Encoding.ASCII.GetString(transport.WrittenBytes) == "sh\u001d!" + tuiPaste,
            "remote TUI with ?2004h must receive verbatim paste delimiters without exiting");

        Assert.Equal(ExitCode.Success, await HostScenario.ExitWithEscapeAsync(run, harness.Console));
    }

    private static readonly string[] _expectedRecorderCalls = ["start", "stop", "dispose"];

    private static PortSession GetSession(CliSessionHost host)
    {
        var field = typeof(CliSessionHost).GetField(
            "_session",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CliSessionHost._session was not found");
        return (PortSession)(field.GetValue(host)
            ?? throw new InvalidOperationException("the session has not been created"));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
