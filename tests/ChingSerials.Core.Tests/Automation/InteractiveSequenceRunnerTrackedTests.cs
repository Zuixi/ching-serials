using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

/// <summary>
/// ADR-0010 / Spec 11: tracked MCP-owned execution returns a generation-bound handle, single-step
/// execution never mutates the cursor, and two runners with distinct tap ids coexist on one session.
/// </summary>
public sealed class InteractiveSequenceRunnerTrackedTests
{
    private static SequenceStep Step(
        string id,
        string payload = "AT",
        string? expect = null,
        int timeoutMs = 500,
        int delayAfterMs = 0) =>
        new(
            Id: id,
            Name: id,
            Payload: payload,
            Format: PayloadFormat.Text,
            LineEnding: LineEndingKind.None,
            Expectation: expect is null ? null : new SequenceStepExpectation(expect, TimeoutMs: timeoutMs),
            DelayAfterMs: delayAfterMs);

    private static SequenceDefinition Sequence(string id, params SequenceStep[] steps) =>
        new(id, id, steps, LoopCount: 1, LoopIntervalMs: 10);

    [Fact]
    public async Task StartTrackedAsync_CompletesWithItsOwnGenerationAndOrigin()
    {
        var session = new FakeSession();
        await using var runner = new InteractiveSequenceRunner("mcp-interactive-sequence");

        var handle = await runner.StartTrackedAsync(
            session,
            Sequence("seq", Step("s1", payload: "AT")),
            FrameOrigin.Mcp);
        var completion = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(handle.Generation > 0);
        Assert.Equal(SequenceRunMode.Idle, completion.FinalStatus.Mode);
        Assert.False(completion.WasStoppedExternally);
        Assert.False(completion.WasDisconnected);

        var sent = Assert.Single(session.Sent);
        Assert.Equal(FrameOrigin.Mcp, sent.Origin);
    }

    [Fact]
    public async Task StartTrackedAsync_StopAsyncReportsStoppedExternally()
    {
        var session = new FakeSession();
        await using var runner = new InteractiveSequenceRunner("mcp-interactive-sequence");

        var handle = await runner.StartTrackedAsync(
            session,
            Sequence("seq", Step("s1", payload: "AT", expect: "NEVER", timeoutMs: 5000)),
            FrameOrigin.Mcp);

        await WaitUntilAsync(() => session.Sent.Length == 1 && runner.Status.IsStepInFlight);
        await runner.StopAsync();

        var completion = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(completion.WasStoppedExternally);
        Assert.Equal(SequenceRunMode.Idle, completion.FinalStatus.Mode);
    }

    [Fact]
    public async Task SupersededTrackedHandle_IsNeverReportedForTheLaterGeneration()
    {
        var session = new FakeSession();
        await using var runner = new InteractiveSequenceRunner("mcp-interactive-sequence");

        var first = await runner.StartTrackedAsync(
            session,
            Sequence("first", Step("s1", payload: "AT", expect: "NEVER", timeoutMs: 5000)),
            FrameOrigin.Mcp);
        await WaitUntilAsync(() => session.Sent.Length == 1 && runner.Status.IsStepInFlight);

        var second = await runner.StartTrackedAsync(
            session,
            Sequence("second", Step("s2", payload: "AT")),
            FrameOrigin.Mcp);
        var secondCompletion = await second.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var firstCompletion = await first.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(second.Generation > first.Generation);
        Assert.True(firstCompletion.WasStoppedExternally);
        Assert.False(secondCompletion.WasStoppedExternally);
        Assert.Equal("first", firstCompletion.FinalStatus.ActiveSequenceId);
        Assert.Equal("second", secondCompletion.FinalStatus.ActiveSequenceId);
    }

    [Fact]
    public async Task ExecuteStepAsync_LeavesCursorUntouchedAndPopulatesTrackedOutcome()
    {
        var session = new FakeSession();
        await using var runner = new InteractiveSequenceRunner("mcp-interactive-sequence");

        var result = await runner.ExecuteStepAsync(
            session,
            Step("s1", payload: "AT"),
            FrameOrigin.Mcp).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SequenceStepState.Passed, result.State);
        Assert.NotNull(result.TxSequenceId);
        Assert.Equal(2, result.BytesSent);

        var sent = Assert.Single(session.Sent);
        Assert.Equal(FrameOrigin.Mcp, sent.Origin);

        var status = runner.Status;
        Assert.Equal(SequenceRunMode.Idle, status.Mode);
        Assert.False(status.IsStepInFlight);
        Assert.Null(status.ActiveSequenceId);
        Assert.Equal(-1, status.CurrentStepIndex);
        Assert.Equal(0, status.TotalSteps);
        Assert.Empty(status.StepResults);
    }

    [Fact]
    public async Task TwoRunnersWithDistinctTapIds_CoexistOnOnePortSession()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = true };
        await using var session = new PortSession(
            new SingleTransportFactory(transport),
            new NoopDiscovery(),
            new ChecksumRegistry());
        await session.ConnectAsync(CreatePort("COM5"), new SerialConfig());
        session.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Text);

        await using var runnerA = new InteractiveSequenceRunner("runner-a");
        await using var runnerB = new InteractiveSequenceRunner("runner-b");
        session.AttachTap(runnerA);
        session.AttachTap(runnerB);

        var step = Step("s1", payload: "PING", expect: "PING", timeoutMs: 3000);
        var resultA = await runnerA.ExecuteStepAsync(session, step, FrameOrigin.Automation).WaitAsync(TimeSpan.FromSeconds(5));
        var resultB = await runnerB.ExecuteStepAsync(session, step, FrameOrigin.Automation).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("runner-a", runnerA.Id);
        Assert.Equal("runner-b", runnerB.Id);
        Assert.Equal(SequenceStepState.Passed, resultA.State);
        Assert.Equal(SequenceStepState.Passed, resultB.State);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("Timed out waiting for condition.");
    }

    private static PortDescriptor CreatePort(string portName) =>
        new(
            portName,
            $"Test Adapter ({portName})",
            "Test Adapter",
            "Test Adapter",
            "Test Vendor",
            "TestDriver",
            null,
            true,
            new DeviceIdentity($"usb:10C4:EA60:sn:{portName}", DeviceIdentityConfidence.SerialNumber, "10C4", "EA60", "SN", null, null));

    private sealed class SingleTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class NoopDiscovery : IPortDiscoveryService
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
