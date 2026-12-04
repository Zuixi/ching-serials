using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Cli.Targets;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Cli.Tests.Host.Fakes;
using ChingSerials.Cli.Tests.TestHelpers;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class ReconnectControllerTests
{
    [Fact]
    public async Task ConcurrentRemovalTriggers_EmitOneDeviceRemovedMarkerAndNotice()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Discovery.SetPorts([], raiseEvent: false);

        var first = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        var second = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        await Task.WhenAll(first, second);

        Assert.Equal(1, fixture.Recorder.CountMarkerPrefix("marker:device_removed:"));
        Assert.Equal(1, CountOccurrences(fixture.Console.StderrText, CliMessages.RemovedWaiting("COM5")));
        Assert.False(fixture.Shutdown.Task.IsCompleted);
    }

    [Fact]
    public async Task SlowOpenWithPortsChangedBursts_DoesNotDoubleOpenOrDuplicateConnectedMarker()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Factory.DelayProvider = fixture.Time;
        fixture.Factory.OpenDelay = TimeSpan.FromMilliseconds(600);

        var descriptor = fixture.Discovery.GetPorts()[0];
        await fixture.Session.DisconnectAsync();
        var remove = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Factory.Created.Count == 2,
            "the reconnect attempt must create exactly one new transport",
            steps: 20);

        fixture.Discovery.SetPorts([descriptor]);
        for (var index = 0; index < 40 && !(fixture.Factory.Last?.IsOpen ?? false); index++)
        {
            fixture.Discovery.SetPorts([descriptor]);
            fixture.Time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(2);
        }

        await remove.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fixture.Factory.Last?.IsOpen, "the single in-flight open must complete");
        Assert.Equal(2, fixture.Factory.Created.Count);
        Assert.All(fixture.Factory.Created, transport => Assert.Equal(1, transport.OpenCallCount));
        Assert.Equal(2, fixture.Recorder.CountMarkers("marker:connected:COM5"));
    }

    [Fact]
    public async Task FingerprintTarget_ReconnectsToRenumberedPort()
    {
        await using var fixture = await ControllerFixture.CreateAsync("10C4:EA60");
        var renamed = HostTestHarness.UsbPort("COM9", "10C4", "EA60", "S1");

        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        _ = fixture.Controller.NotifyDeviceRemovedAsync(null);
        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Controller.IsAwaitingReconnect,
            "the controller must arm reconnect",
            steps: 5);

        fixture.Discovery.SetPorts([renamed]);
        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Factory.Last?.PortName == "COM9" && fixture.Factory.Last.IsOpen,
            "the fingerprint match must reconnect to the renumbered port");

        Assert.Equal(2, fixture.Recorder.CountMarkerPrefix("marker:connected:"));
        Assert.Contains("COM9 connected (was COM5)", fixture.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitComTarget_KeepsWaitingWhenThePortReturnsRenumbered()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        var renamed = HostTestHarness.VirtualPort("COM9");

        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        var removal = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        fixture.Discovery.SetPorts([renamed]);

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Controller.IsAwaitingReconnect,
            "the controller must stay armed",
            steps: 40);

        await removal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(fixture.Factory.Created);
        Assert.NotEqual(SessionState.Connected, fixture.Session.State);
        Assert.False(fixture.Shutdown.Task.IsCompleted);
    }

    [Fact]
    public async Task TransientPortBusyDuringReconnect_DoesNotExitFour()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Factory.OpenErrorForIndex = index => index == 1 ? SerialErrorKind.PortBusy : null;

        var descriptor = fixture.Discovery.GetPorts()[0];
        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        _ = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        fixture.Discovery.SetPorts([descriptor]);

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Factory.Last?.IsOpen == true && fixture.Factory.Created.Count >= 3,
            "the retry must succeed on a later poll");

        Assert.False(fixture.Shutdown.Task.IsCompleted);
        Assert.Equal(SessionState.Connected, fixture.Session.State);
    }

    [Fact]
    public async Task ReconnectTimeout_RequestsDisconnectedExitFive()
    {
        await using var fixture = await ControllerFixture.CreateAsync(
            "COM5",
            options: HostTestHarness.Options("COM5") with { ReconnectTimeoutMs = 1_000 });

        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        _ = fixture.Controller.NotifyDeviceRemovedAsync("COM5");

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Shutdown.Task.IsCompleted,
            "the reconnect deadline must request shutdown",
            steps: 40);

        Assert.Equal(ExitCode.Disconnected, await fixture.Shutdown.Task);
        Assert.Contains(CliMessages.DeviceRemoved("COM5"), fixture.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeviceRemoved_DoesNotSpamStillWaitingAtZeroMs_EmitsAfterThirtySeconds()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();

        await fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        Assert.DoesNotContain("still waiting", fixture.Console.StderrText, StringComparison.Ordinal);

        fixture.Time.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(20);
        Assert.DoesNotContain("still waiting", fixture.Console.StderrText, StringComparison.Ordinal);

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Console.StderrText.Contains("still waiting", StringComparison.Ordinal),
            "still-waiting notice must appear once 30 s have elapsed",
            steps: 20);
    }

    [Fact]
    public async Task ManualReconnect_WhenPortMissing_ClearsManualFlagAndAllowsTimeout()
    {
        await using var fixture = await ControllerFixture.CreateAsync(
            "COM5",
            options: HostTestHarness.Options("COM5") with { ReconnectTimeoutMs = 1_000 });

        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        await fixture.Controller.TriggerManualReconnectAsync();

        Assert.False(fixture.Controller.IsManualReconnectInFlight);
        Assert.True(fixture.Controller.IsAwaitingReconnect);

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Shutdown.Task.IsCompleted,
            "reconnect timeout must still fire after a manual reconnect misses the port",
            steps: 30);

        Assert.Equal(ExitCode.Disconnected, await fixture.Shutdown.Task);
    }

    [Fact]
    public async Task ManualReconnect_UnderNoReconnect_WhenPortMissing_ClearsManualFlag()
    {
        await using var fixture = await ControllerFixture.CreateAsync(
            "COM5",
            options: HostTestHarness.Options("COM5") with { NoReconnect = true });

        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        await fixture.Controller.TriggerManualReconnectAsync();

        Assert.False(fixture.Controller.IsManualReconnectInFlight);
        Assert.False(fixture.Controller.IsAwaitingReconnect);
        Assert.Contains(CliMessages.NotConnected(), fixture.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShutdownTokenCancelledDuringSlowOpen_CancelsAttemptAndDisposesSafely()
    {
        using var cts = new CancellationTokenSource();
        await using var fixture = await ControllerFixture.CreateAsync("COM5", shutdownToken: cts.Token);
        fixture.Factory.DelayProvider = fixture.Time;
        fixture.Factory.OpenDelay = TimeSpan.FromSeconds(10);

        var descriptor = fixture.Discovery.GetPorts()[0];
        await fixture.Session.DisconnectAsync();
        var attempt = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Factory.Created.Count == 2,
            "slow reconnect open must start",
            steps: 20);

        cts.Cancel();
        fixture.Controller.Dispose();
        await attempt.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(fixture.Factory.Last?.IsOpen ?? false);
    }

    [Fact]
    public async Task ManualReconnect_WhileGateBusyWithFailingAttempt_QueuesAndRecovers()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Factory.DelayProvider = fixture.Time;
        fixture.Factory.OpenDelay = TimeSpan.FromMilliseconds(500);
        fixture.Factory.OpenErrorForIndex = index => index == 1 ? SerialErrorKind.PortBusy : null;

        await fixture.Session.DisconnectAsync();
        var background = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Factory.Created.Count == 2,
            "background attempt must hold the gate during its slow open",
            steps: 20);

        // Press 'c' while the background attempt holds _reconnectGate and is about to fail with PortBusy.
        var manual = fixture.Controller.TriggerManualReconnectAsync();

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => manual.IsCompleted && fixture.Factory.Last?.IsOpen == true,
            "queued manual reconnect must run once the failing attempt releases the gate",
            steps: 30);

        await background.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, fixture.Factory.Created.Count);
        Assert.Equal(SessionState.Connected, fixture.Session.State);
    }

    [Fact]
    public async Task PortNotFoundTimeout_ReportsDisconnectedErrorAndExitsFive()
    {
        await using var fixture = await ControllerFixture.CreateAsync(
            "COM5",
            options: HostTestHarness.Options("COM5") with { ReconnectTimeoutMs = 1_000 });

        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        _ = fixture.Controller.NotifyPortNotFoundAsync("COM5");

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Shutdown.Task.IsCompleted,
            "port-not-found reconnect timeout must request shutdown",
            steps: 40);

        Assert.Equal(ExitCode.Disconnected, await fixture.Shutdown.Task);
        Assert.Contains("error: COM5 disconnected.", fixture.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualReconnect_WhileConnectedAndMissingFromDiscovery_EmitsSkipNotice()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Discovery.SetPorts([], raiseEvent: false);

        await fixture.Controller.TriggerManualReconnectAsync();

        Assert.False(fixture.Controller.IsManualReconnectInFlight);
        Assert.Equal(SessionState.Connected, fixture.Session.State);
        Assert.Contains("reconnect skipped", fixture.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoReconnect_OnDeviceRemoved_RequestsExitFive()
    {
        await using var fixture = await ControllerFixture.CreateAsync(
            "COM5",
            options: HostTestHarness.Options("COM5") with { NoReconnect = true });

        await fixture.Controller.NotifyDeviceRemovedAsync("COM5");

        Assert.Equal(ExitCode.Disconnected, await fixture.Shutdown.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, fixture.Recorder.CountMarkerPrefix("marker:device_removed:"));
    }

    [Fact]
    public async Task ManualReconnect_ClosesReopensAndPreservesTrackedPins()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.PinState.ActiveDtr = true;
        fixture.PinState.ActiveRts = true;

        var trigger = fixture.Controller.TriggerManualReconnectAsync();
        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => trigger.IsCompleted && fixture.Factory.Last?.IsOpen == true,
            "the manual chord must reopen the port");

        Assert.False(fixture.Shutdown.Task.IsCompleted);
        Assert.Equal(2, fixture.Factory.Created.Count);
        Assert.True(fixture.Factory.Last!.LastOpenConfig?.InitialDtr);
        Assert.True(fixture.Factory.Last.LastOpenConfig?.InitialRts);
        Assert.Equal(1, fixture.Factory.Created[0].CloseCallCount);
    }

    [Fact]
    public async Task ReconnectRejectedWithInvalidConfig_RequestsExitSix()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Factory.OpenErrorForIndex = index => index == 1 ? SerialErrorKind.InvalidConfig : null;

        var descriptor = fixture.Discovery.GetPorts()[0];
        fixture.Discovery.SetPorts([], raiseEvent: false);
        await fixture.Session.DisconnectAsync();
        _ = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
        fixture.Discovery.SetPorts([descriptor]);

        await TestWait.AdvanceUntilAsync(
            fixture.Time,
            () => fixture.Shutdown.Task.IsCompleted,
            "invalid configuration during reconnect must request shutdown",
            steps: 30);

        Assert.Equal(ExitCode.InvalidConfig, await fixture.Shutdown.Task);
    }

    [Fact]
    public async Task WriteAndReadLoopDeviceRemoved_EmitOneDeviceMarkerAndOneDisconnectedMarker()
    {
        await using var fixture = await ControllerFixture.CreateAsync("COM5");
        fixture.Session.ErrorOccurred += (_, e) =>
        {
            if (e.Kind == SerialErrorKind.DeviceRemoved)
            {
                _ = fixture.Controller.NotifyDeviceRemovedAsync("COM5");
            }
        };

        fixture.Factory.Last!.NextWriteError = SerialErrorKind.DeviceRemoved;
        fixture.Factory.Last.SimulateDeviceRemoved();
        try
        {
            await fixture.Session.SendRawAsync("ping"u8.ToArray(), CancellationToken.None);
        }
        catch (Exception)
        {
            // The write is expected to fail.
        }

        await TestWait.UntilAsync(
            () => fixture.Recorder.CountMarkerPrefix("marker:device_removed:") >= 1,
            "the removal marker must be recorded");

        Assert.Equal(1, fixture.Recorder.CountMarkerPrefix("marker:device_removed:"));
        Assert.Equal(1, fixture.Recorder.CountMarkers("marker:disconnected"));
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

    private sealed class ControllerFixture : IAsyncDisposable
    {
        private ControllerFixture(
            PortSession session,
            FakePortDiscoveryService discovery,
            FakeSerialTransportFactory factory,
            FakeFileRecorder recorder,
            FakeConsoleDriver console,
            FakeTimeProvider time,
            ExplicitPinState pinState,
            ReconnectController controller,
            TaskCompletionSource<ExitCode> shutdown)
        {
            Session = session;
            Discovery = discovery;
            Factory = factory;
            Recorder = recorder;
            Console = console;
            Time = time;
            PinState = pinState;
            Controller = controller;
            Shutdown = shutdown;
        }

        public PortSession Session { get; }

        public FakePortDiscoveryService Discovery { get; }

        public FakeSerialTransportFactory Factory { get; }

        public FakeFileRecorder Recorder { get; }

        public FakeConsoleDriver Console { get; }

        public FakeTimeProvider Time { get; }

        public ExplicitPinState PinState { get; }

        public ReconnectController Controller { get; }

        public TaskCompletionSource<ExitCode> Shutdown { get; }

        public static async Task<ControllerFixture> CreateAsync(
            string target,
            ConnectOptions? options = null,
            SerialConfig? config = null,
            CancellationToken shutdownToken = default)
        {
            var resolvedOptions = options ?? HostTestHarness.Options(target);
            var discovery = new FakePortDiscoveryService();
            var descriptor = target.Contains(':', StringComparison.Ordinal)
                ? HostTestHarness.UsbPort("COM5", "10C4", "EA60", "S1")
                : HostTestHarness.VirtualPort("COM5");
            discovery.SetPorts([descriptor]);

            var factory = new FakeSerialTransportFactory();
            var session = new PortSession(factory, discovery, new ChecksumRegistry())
            {
                AutoReconnectEnabled = false,
            };
            var recorder = new FakeFileRecorder();
            session.AttachTap(recorder);

            var effectiveConfig = config ?? new SerialConfig();
            await session.ConnectAsync(descriptor, effectiveConfig, CancellationToken.None);

            var console = new FakeConsoleDriver();
            var time = new FakeTimeProvider();
            var gate = new ConsoleWriteGate(console);
            var notices = new NoticeWriter(console, gate, time, quiet: false);
            var pinState = new ExplicitPinState
            {
                ActiveDtr = effectiveConfig.InitialDtr,
                ActiveRts = effectiveConfig.InitialRts,
            };
            var shutdown = new TaskCompletionSource<ExitCode>(TaskCreationOptions.RunContinuationsAsynchronously);
            var targetSpec = PortTargetResolver.Classify(target, discovery.GetPorts());
            var merged = new MergedConfig(effectiveConfig, TextEncodingKind.Utf8);
            var controller = new ReconnectController(
                session,
                discovery,
                targetSpec,
                descriptor,
                resolvedOptions,
                merged,
                pinState,
                notices,
                time,
                resolvedOptions.ReconnectTimeoutMs ?? 0,
                code =>
                {
                    shutdown.TrySetResult(code);
                    return Task.CompletedTask;
                },
                onConnected: () => { },
                shutdownToken);
            controller.Start();

            return new ControllerFixture(session, discovery, factory, recorder, console, time, pinState, controller, shutdown);
        }

        public async ValueTask DisposeAsync()
        {
            Controller.Dispose();
            await Session.DisposeAsync();
            Discovery.Dispose();
        }
    }
}
