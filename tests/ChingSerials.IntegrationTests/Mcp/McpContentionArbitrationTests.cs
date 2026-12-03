using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 1: TX contention &amp; arbitration. Real <see cref="PortSession"/> concurrency proves
/// frame-atomic wire order; the pure <see cref="McpTabArbiter"/> proves the decision matrix.
/// </summary>
public sealed class McpContentionArbitrationTests
{
    [Fact]
    public async Task ConcurrentUserAndMcpWrites_AreFrameAtomic_AndWireOrderMatchesTxSequenceOrder()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false, SimulatedWriteDelay = TimeSpan.FromMilliseconds(2) };
        await using var session = new PortSession(
            new FixedTransportFactory(transport),
            new NoOpDiscoveryService(),
            new ChecksumRegistry(),
            new RawFrameStore(maxFrames: 1_000),
            rawChannelCapacity: 128);

        await session.ConnectAsync(CreateDescriptor("COM40"), new SerialConfig(BaudRate: 115200));

        var payloads = Enumerable.Range(0, 8)
            .Select(index => new byte[] { (byte)('A' + index), 0x10, 0x20, 0x30 })
            .ToArray();

        var sends = payloads
            .Select((payload, index) => session.SendRawWithResultAsync(
                payload,
                index % 2 == 0 ? FrameOrigin.Mcp : FrameOrigin.User))
            .ToArray();
        var outcomes = await Task.WhenAll(sends);

        var txFrames = session.Frames.SnapshotAll()
            .Where(frame => frame.Direction == FrameDirection.Tx)
            .OrderBy(frame => frame.SequenceId)
            .ToArray();
        var written = transport.GetWrittenChunksSnapshot();

        Assert.Equal(8, txFrames.Length);
        Assert.Equal(8, written.Count);
        Assert.All(outcomes, outcome => Assert.Equal(4, outcome.BytesSent));

        // Every wire chunk is exactly one logical payload: the per-session write lock serializes
        // WriteAsync + CommitFrame, so no two sends can interleave their bytes.
        var expectedPayloads = payloads.Select(payload => Convert.ToHexString(payload)).ToHashSet(StringComparer.Ordinal);
        Assert.All(written, chunk =>
        {
            Assert.Equal(4, chunk.Length);
            Assert.Contains(Convert.ToHexString(chunk), expectedPayloads);
        });

        // Wire order and committed TX SequenceId order agree frame-for-frame.
        for (var index = 0; index < txFrames.Length; index++)
        {
            Assert.Equal(txFrames[index].Payload.ToArray(), written[index]);
        }

        // Mcp-origin writers are visibly tagged; user-origin writers are not.
        Assert.Contains(txFrames, frame => frame.Origin == FrameOrigin.Mcp);
        Assert.Contains(txFrames, frame => frame.Origin == FrameOrigin.User);
    }

    [Fact]
    public void Arbiter_Matrix_MatchesSpecification()
    {
        // Plain send coexists with automation but is blocked by a user run or another MCP operation.
        Assert.True(McpTabArbiter.Evaluate(State(), McpTabOperationKind.PlainSend).Allowed);
        Assert.True(McpTabArbiter.Evaluate(State(periodic: true), McpTabOperationKind.PlainSend).Allowed);
        Assert.True(McpTabArbiter.Evaluate(State(autoReply: true), McpTabOperationKind.PlainSend).Allowed);

        var userRun = McpTabArbiter.Evaluate(State(user: SequenceRunMode.RunningAll), McpTabOperationKind.PlainSend);
        Assert.False(userRun.Allowed);
        Assert.Equal(McpErrorCodes.TabBusy, userRun.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictUserSequence, userRun.ConflictSource);

        var mcpWrite = McpTabArbiter.Evaluate(State(mcpWrite: true), McpTabOperationKind.PlainSend);
        Assert.False(mcpWrite.Allowed);
        Assert.Equal(McpTabArbiter.ConflictMcpOperation, mcpWrite.ConflictSource);

        // Expect/sequence cannot run concurrently with Periodic, Quick, Auto-Reply or another MCP run.
        var expectVsPeriodic = McpTabArbiter.Evaluate(State(periodic: true), McpTabOperationKind.SendAndExpect);
        Assert.Equal(McpTabArbiter.ConflictPeriodic, expectVsPeriodic.ConflictSource);

        var sequenceVsSequence = McpTabArbiter.Evaluate(
            State(mcp: SequenceRunMode.RunningAll),
            McpTabOperationKind.RunSequence);
        Assert.False(sequenceVsSequence.Allowed);
        Assert.Equal(McpTabArbiter.ConflictMcpOperation, sequenceVsSequence.ConflictSource);

        // Close / pulse_reset during an MCP sequence: TAB_BUSY unless the caller cancels the MCP op.
        var closeBlocked = McpTabArbiter.Evaluate(State(mcp: SequenceRunMode.RunningAll), McpTabOperationKind.ConnectionClose);
        Assert.False(closeBlocked.Allowed);
        Assert.Equal(McpErrorCodes.TabBusy, closeBlocked.ErrorCode);

        var closeCancelling = McpTabArbiter.Evaluate(
            State(mcp: SequenceRunMode.RunningAll),
            McpTabOperationKind.ConnectionClose,
            new McpTabArbitrationOptions(CancelActiveMcpOperation: true));
        Assert.True(closeCancelling.Allowed);
        Assert.True(closeCancelling.MustCancelActiveMcpFirst);

        var pulseBlocked = McpTabArbiter.Evaluate(State(mcp: SequenceRunMode.RunningAll), McpTabOperationKind.LineControl);
        Assert.False(pulseBlocked.Allowed);
        Assert.Equal(McpErrorCodes.TabBusy, pulseBlocked.ErrorCode);

        var pulseCancelling = McpTabArbiter.Evaluate(
            State(mcp: SequenceRunMode.RunningAll),
            McpTabOperationKind.LineControl,
            new McpTabArbitrationOptions(CancelActiveMcpOperation: true));
        Assert.True(pulseCancelling.Allowed);
        Assert.True(pulseCancelling.MustCancelActiveMcpFirst);

        // A user interactive run is never force-stopped by release_for_flash.
        var releaseAgainstUser = McpTabArbiter.Evaluate(
            State(user: SequenceRunMode.RunningAll),
            McpTabOperationKind.ConnectionReleaseForFlash,
            new McpTabArbitrationOptions(ForceStopAutomation: true));
        Assert.False(releaseAgainstUser.Allowed);
        Assert.Equal(McpTabArbiter.ConflictUserSequence, releaseAgainstUser.ConflictSource);
    }

    [Fact]
    public void ComputeManualTxBlocked_ReducesToV20BehaviorWhenMcpIsIdle()
    {
        // Z8: with MCP idle this is exactly `userSequenceMode != Idle`.
        Assert.False(McpTabArbiter.ComputeManualTxBlocked(SequenceRunMode.Idle, SequenceRunMode.Idle, isMcpWriteActive: false));
        Assert.True(McpTabArbiter.ComputeManualTxBlocked(SequenceRunMode.RunningAll, SequenceRunMode.Idle, isMcpWriteActive: false));
        Assert.True(McpTabArbiter.ComputeManualTxBlocked(SequenceRunMode.Idle, SequenceRunMode.RunningAll, isMcpWriteActive: false));
        Assert.True(McpTabArbiter.ComputeManualTxBlocked(SequenceRunMode.Idle, SequenceRunMode.Idle, isMcpWriteActive: true));
        Assert.True(McpTabArbiter.ComputeManualTxBlocked(SequenceRunMode.PausedSingleStep, SequenceRunMode.Idle, isMcpWriteActive: false));
    }

    [Fact]
    public async Task UserStartingPeriodic_DuringMcpSequence_CancelsTheMcpOperationWithUserConflictSource()
    {
        using var coordinator = new McpOperationCoordinator();
        var tabId = Guid.NewGuid();

        using var linked = coordinator.CreateLinkedOperationCts(
            "pipe-connection",
            tabId,
            isHttp: false,
            CancellationToken.None);
        var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = linked.Token.Register(() => cancellation.TrySetResult());

        // SessionWorkspace calls CancelTabOperation("user_periodic") before starting Periodic send.
        coordinator.CancelTabOperation(tabId, "user_periodic");

        await cancellation.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(linked.Token.IsCancellationRequested);
        Assert.Equal("user_periodic", coordinator.GetTabConflictSource(tabId));
    }

    private static McpTabArbitrationState State(
        SessionState connection = SessionState.Connected,
        bool released = false,
        SequenceRunMode user = SequenceRunMode.Idle,
        SequenceRunMode mcp = SequenceRunMode.Idle,
        bool periodic = false,
        bool quick = false,
        bool autoReply = false,
        bool mcpWrite = false) =>
        new(connection, released, user, mcp, periodic, quick, autoReply, mcpWrite);

    private static PortDescriptor CreateDescriptor(string portName) =>
        new(
            portName,
            $"Virtual ({portName})",
            "Virtual",
            "Virtual",
            "Test",
            "Test",
            null,
            false,
            new DeviceIdentity($"port:{portName}", DeviceIdentityConfidence.PortNameOnly, null, null, null, null, null));

    private sealed class FixedTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class NoOpDiscoveryService : IPortDiscoveryService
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
