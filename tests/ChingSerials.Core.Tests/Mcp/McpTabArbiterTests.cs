using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class McpTabArbiterTests
{
    [Theory]
    [InlineData(SequenceRunMode.Idle, SequenceRunMode.Idle, false, false)]
    [InlineData(SequenceRunMode.RunningAll, SequenceRunMode.Idle, false, true)]
    [InlineData(SequenceRunMode.PausedSingleStep, SequenceRunMode.Idle, false, true)]
    [InlineData(SequenceRunMode.Idle, SequenceRunMode.RunningAll, false, true)]
    [InlineData(SequenceRunMode.Idle, SequenceRunMode.Idle, true, true)]
    public void ComputeManualTxBlocked_ReducesToUserRunnerWhenMcpInactive(
        SequenceRunMode userMode,
        SequenceRunMode mcpMode,
        bool mcpWriteActive,
        bool expected) =>
        Assert.Equal(expected, McpTabArbiter.ComputeManualTxBlocked(userMode, mcpMode, mcpWriteActive));

    [Fact]
    public void PlainSend_CoexistsWithPeriodicQuickAndAutoReply()
    {
        var state = State(periodic: true, quick: true, autoReply: true);

        var decision = McpTabArbiter.Evaluate(state, McpTabOperationKind.PlainSend);

        Assert.True(decision.Allowed);
        Assert.False(decision.SetsMcpWriteActive);
        Assert.Equal(250, decision.McpLockWaitMs);
        Assert.True(decision.RequiresMcpLock);
    }

    [Fact]
    public void PlainSend_IsBlockedByUserSequence()
    {
        var decision = McpTabArbiter.Evaluate(
            State(userMode: SequenceRunMode.RunningAll),
            McpTabOperationKind.PlainSend);

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.TabBusy, decision.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictUserSequence, decision.ConflictSource);
    }

    [Fact]
    public void PlainSend_IsBlockedByActiveMcpRunner()
    {
        var decision = McpTabArbiter.Evaluate(
            State(mcpMode: SequenceRunMode.RunningAll),
            McpTabOperationKind.PlainSend);

        Assert.False(decision.Allowed);
        Assert.Equal(McpTabArbiter.ConflictMcpOperation, decision.ConflictSource);
    }

    [Fact]
    public void PlainSend_IsBlockedWhenReleasedForFlashOrDisconnected()
    {
        var released = McpTabArbiter.Evaluate(
            State(released: true),
            McpTabOperationKind.PlainSend);
        var disconnected = McpTabArbiter.Evaluate(
            State(connectionState: SessionState.Disconnected),
            McpTabOperationKind.PlainSend);

        Assert.Equal(McpErrorCodes.ReleasedForFlash, released.ErrorCode);
        Assert.Equal(McpErrorCodes.NotConnected, disconnected.ErrorCode);
    }

    [Fact]
    public void PlainSend_IsBlockedWhileMcpWriteIsActive()
    {
        var decision = McpTabArbiter.Evaluate(
            State(mcpWriteActive: true),
            McpTabOperationKind.PlainSend);

        Assert.False(decision.Allowed);
        Assert.Equal(McpTabArbiter.ConflictMcpOperation, decision.ConflictSource);
    }

    [Theory]
    [InlineData(McpTabOperationKind.SendAndExpect)]
    [InlineData(McpTabOperationKind.RunSequence)]
    public void ExpectAndSequence_AreBlockedByEveryAutomationSource(McpTabOperationKind operation)
    {
        var periodic = McpTabArbiter.Evaluate(State(periodic: true), operation);
        var quick = McpTabArbiter.Evaluate(State(quick: true), operation);
        var autoReply = McpTabArbiter.Evaluate(State(autoReply: true), operation);
        var user = McpTabArbiter.Evaluate(State(userMode: SequenceRunMode.RunningAll), operation);

        Assert.Equal(McpTabArbiter.ConflictPeriodic, periodic.ConflictSource);
        Assert.Equal(McpTabArbiter.ConflictQuickSequence, quick.ConflictSource);
        Assert.Equal(McpTabArbiter.ConflictAutoReply, autoReply.ConflictSource);
        Assert.Equal(McpTabArbiter.ConflictUserSequence, user.ConflictSource);
        Assert.All(new[] { periodic, quick, autoReply, user }, d => Assert.Equal(McpErrorCodes.TabBusy, d.ErrorCode));
    }

    [Theory]
    [InlineData(McpTabOperationKind.SendAndExpect)]
    [InlineData(McpTabOperationKind.RunSequence)]
    public void ExpectAndSequence_UserSequenceHasPriorityOverAutomation(McpTabOperationKind operation)
    {
        var decision = McpTabArbiter.Evaluate(
            State(userMode: SequenceRunMode.RunningAll, periodic: true, quick: true, autoReply: true),
            operation);

        Assert.Equal(McpTabArbiter.ConflictUserSequence, decision.ConflictSource);
    }

    [Theory]
    [InlineData(McpTabOperationKind.SendAndExpect)]
    [InlineData(McpTabOperationKind.RunSequence)]
    public void ExpectAndSequence_AllowedWhenIdle_AndSetTheMcpWriteActiveFlag(McpTabOperationKind operation)
    {
        var decision = McpTabArbiter.Evaluate(State(), operation);

        Assert.True(decision.Allowed);
        Assert.True(decision.SetsMcpWriteActive);
        Assert.Equal(0, decision.McpLockWaitMs);
        Assert.True(decision.RequiresMcpLock);
    }

    [Fact]
    public void LineControl_RequiresConnectionAndIsNotReleased()
    {
        var disconnected = McpTabArbiter.Evaluate(
            State(connectionState: SessionState.Disconnected),
            McpTabOperationKind.LineControl);
        var released = McpTabArbiter.Evaluate(
            State(released: true),
            McpTabOperationKind.LineControl);

        Assert.Equal(McpErrorCodes.NotConnected, disconnected.ErrorCode);
        Assert.Equal(McpErrorCodes.ReleasedForFlash, released.ErrorCode);
    }

    [Fact]
    public void LineControl_IsBlockedByPeriodicUnlessMcpIsCancelled()
    {
        var blocked = McpTabArbiter.Evaluate(State(periodic: true), McpTabOperationKind.LineControl);
        var withCancel = McpTabArbiter.Evaluate(
            State(periodic: true),
            McpTabOperationKind.LineControl,
            new McpTabArbitrationOptions(CancelActiveMcpOperation: true));

        Assert.Equal(McpTabArbiter.ConflictPeriodic, blocked.ConflictSource);
        Assert.Equal(McpTabArbiter.ConflictPeriodic, withCancel.ConflictSource);
    }

    [Fact]
    public void LineControl_CancelActiveMcpOperation_AllowsAndWaitsTwoSeconds()
    {
        var decision = McpTabArbiter.Evaluate(
            State(mcpMode: SequenceRunMode.RunningAll),
            McpTabOperationKind.LineControl,
            new McpTabArbitrationOptions(CancelActiveMcpOperation: true));

        Assert.True(decision.Allowed);
        Assert.True(decision.MustCancelActiveMcpFirst);
        Assert.Equal(2_000, decision.McpLockWaitMs);
    }

    [Fact]
    public void LineControl_BlockedByMcpOperationWithoutCancel()
    {
        var decision = McpTabArbiter.Evaluate(
            State(mcpWriteActive: true),
            McpTabOperationKind.LineControl);

        Assert.False(decision.Allowed);
        Assert.Equal(McpTabArbiter.ConflictMcpOperation, decision.ConflictSource);
    }

    [Fact]
    public void ConnectionOpen_DeniedWhenReleasedForFlash_AllowedWhenDisconnected()
    {
        var released = McpTabArbiter.Evaluate(
            State(released: true),
            McpTabOperationKind.ConnectionOpen);
        var disconnected = McpTabArbiter.Evaluate(
            State(connectionState: SessionState.Disconnected),
            McpTabOperationKind.ConnectionOpen);

        Assert.Equal(McpErrorCodes.ReleasedForFlash, released.ErrorCode);
        Assert.True(disconnected.Allowed);
        Assert.True(disconnected.SetsMcpWriteActive);
    }

    [Fact]
    public void ConnectionClose_IsIdempotentEvenWhenReleasedForFlash()
    {
        var decision = McpTabArbiter.Evaluate(
            State(connectionState: SessionState.Disconnected, released: true),
            McpTabOperationKind.ConnectionClose);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void ConnectionOpen_WithCancelActiveMcpOperation_CancelsFirst()
    {
        var decision = McpTabArbiter.Evaluate(
            State(mcpWriteActive: true),
            McpTabOperationKind.ConnectionOpen,
            new McpTabArbitrationOptions(CancelActiveMcpOperation: true));

        Assert.True(decision.Allowed);
        Assert.True(decision.MustCancelActiveMcpFirst);
        Assert.Equal(2_000, decision.McpLockWaitMs);
    }

    [Fact]
    public void ConnectionReconnect_DeniedWhenAlreadyConnected_AllowedWhenReleased()
    {
        var alreadyConnected = McpTabArbiter.Evaluate(State(), McpTabOperationKind.ConnectionReconnect);
        var released = McpTabArbiter.Evaluate(
            State(connectionState: SessionState.Disconnected, released: true),
            McpTabOperationKind.ConnectionReconnect);

        Assert.Equal(McpErrorCodes.AlreadyConnected, alreadyConnected.ErrorCode);
        Assert.True(released.Allowed);
    }

    [Fact]
    public void ConnectionReconnect_WhenDisconnected_IsAllowed()
    {
        var decision = McpTabArbiter.Evaluate(
            State(connectionState: SessionState.Disconnected),
            McpTabOperationKind.ConnectionReconnect);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void ReleaseForFlash_NeverForceStopsAUserInteractiveRun()
    {
        var decision = McpTabArbiter.Evaluate(
            State(userMode: SequenceRunMode.RunningAll),
            McpTabOperationKind.ConnectionReleaseForFlash,
            new McpTabArbitrationOptions(ForceStopAutomation: true));

        Assert.False(decision.Allowed);
        Assert.Equal(McpTabArbiter.ConflictUserSequence, decision.ConflictSource);
        Assert.False(decision.MustStopNonInteractiveAutomation);
    }

    [Fact]
    public void ReleaseForFlash_AutomationWithoutForce_IsBlocked()
    {
        var decision = McpTabArbiter.Evaluate(
            State(periodic: true),
            McpTabOperationKind.ConnectionReleaseForFlash);

        Assert.False(decision.Allowed);
        Assert.Equal(McpTabArbiter.ConflictPeriodic, decision.ConflictSource);
    }

    [Fact]
    public void ReleaseForFlash_ForceStopsOnlyNonInteractiveAutomation()
    {
        var decision = McpTabArbiter.Evaluate(
            State(periodic: true, quick: true, autoReply: true),
            McpTabOperationKind.ConnectionReleaseForFlash,
            new McpTabArbitrationOptions(ForceStopAutomation: true));

        Assert.True(decision.Allowed);
        Assert.True(decision.MustStopNonInteractiveAutomation);
        Assert.Null(decision.ConflictSource);
    }

    [Fact]
    public void ReleaseForFlash_AlwaysCancelsTheActiveMcpOperation()
    {
        var decision = McpTabArbiter.Evaluate(
            State(mcpMode: SequenceRunMode.RunningAll),
            McpTabOperationKind.ConnectionReleaseForFlash);

        Assert.True(decision.Allowed);
        Assert.True(decision.MustCancelActiveMcpFirst);
        Assert.Equal(2_000, decision.McpLockWaitMs);
    }

    [Fact]
    public void ReleaseForFlash_RequiresConnection()
    {
        var decision = McpTabArbiter.Evaluate(
            State(connectionState: SessionState.Disconnected),
            McpTabOperationKind.ConnectionReleaseForFlash);

        Assert.Equal(McpErrorCodes.NotConnected, decision.ErrorCode);
    }

    [Fact]
    public void AppendNote_IsAlwaysAllowedEvenWhileAutomationRuns()
    {
        var decision = McpTabArbiter.Evaluate(
            State(
                connectionState: SessionState.Disconnected,
                userMode: SequenceRunMode.RunningAll,
                periodic: true,
                quick: true,
                autoReply: true),
            McpTabOperationKind.AppendNote);

        Assert.True(decision.Allowed);
        Assert.False(decision.SetsMcpWriteActive);
        Assert.False(decision.RequiresMcpLock);
        Assert.Equal(0, decision.McpLockWaitMs);
        Assert.False(decision.MustCancelActiveMcpFirst);
        Assert.False(decision.MustStopNonInteractiveAutomation);
    }

    [Theory]
    [InlineData(McpTabOperationKind.LineControl)]
    [InlineData(McpTabOperationKind.ConnectionOpen)]
    [InlineData(McpTabOperationKind.ConnectionClose)]
    public void ForceStopAutomation_DoesNotBypassAutomationForNonReleaseOperations(
        McpTabOperationKind operation)
    {
        var options = new McpTabArbitrationOptions(ForceStopAutomation: true);
        var periodic = McpTabArbiter.Evaluate(State(periodic: true), operation, options);
        var quick = McpTabArbiter.Evaluate(State(quick: true), operation, options);
        var autoReply = McpTabArbiter.Evaluate(State(autoReply: true), operation, options);
        var user = McpTabArbiter.Evaluate(
            State(userMode: SequenceRunMode.RunningAll),
            operation,
            options);

        AssertAutomationDenied(periodic, quick, autoReply, user);
    }

    [Fact]
    public void ForceStopAutomation_DoesNotBypassAutomationForReconnect()
    {
        var options = new McpTabArbitrationOptions(ForceStopAutomation: true);
        var periodic = McpTabArbiter.Evaluate(DisconnectedState(periodic: true), McpTabOperationKind.ConnectionReconnect, options);
        var quick = McpTabArbiter.Evaluate(DisconnectedState(quick: true), McpTabOperationKind.ConnectionReconnect, options);
        var autoReply = McpTabArbiter.Evaluate(DisconnectedState(autoReply: true), McpTabOperationKind.ConnectionReconnect, options);
        var user = McpTabArbiter.Evaluate(
            DisconnectedState(userMode: SequenceRunMode.RunningAll),
            McpTabOperationKind.ConnectionReconnect,
            options);

        AssertAutomationDenied(periodic, quick, autoReply, user);
    }

    [Fact]
    public void Evaluate_NullState_Throws() =>
        Assert.Throws<ArgumentNullException>(() =>
            McpTabArbiter.Evaluate(null!, McpTabOperationKind.PlainSend));

    [Fact]
    public void DecisionMatrix_IsInternallyConsistentAcrossEveryOperationAndState()
    {
        foreach (var operation in Enum.GetValues<McpTabOperationKind>())
        {
            foreach (var connectionState in Enum.GetValues<SessionState>())
            {
                foreach (var released in new[] { false, true })
                {
                    foreach (var userMode in Enum.GetValues<SequenceRunMode>())
                    {
                        foreach (var mcpMode in Enum.GetValues<SequenceRunMode>())
                        {
                            foreach (var automation in new[] { 0, 1, 2, 3 })
                            {
                                var state = State(
                                    connectionState: connectionState,
                                    released: released,
                                    userMode: userMode,
                                    mcpMode: mcpMode,
                                    periodic: (automation & 1) != 0,
                                    quick: (automation & 2) != 0,
                                    autoReply: (automation & 3) != 0,
                                    mcpWriteActive: mcpMode != SequenceRunMode.Idle);
                                var decision = McpTabArbiter.Evaluate(state, operation);

                                if (decision.Allowed)
                                {
                                    Assert.Equal(McpErrorCodes.None, decision.ErrorCode);
                                    if (operation == McpTabOperationKind.AppendNote)
                                    {
                                        // Notes are metadata-only: never locked, never mark MCP write active.
                                        Assert.False(decision.RequiresMcpLock);
                                        Assert.False(decision.SetsMcpWriteActive);
                                        Assert.Equal(0, decision.McpLockWaitMs);
                                    }
                                    else
                                    {
                                        Assert.True(decision.RequiresMcpLock);
                                        if (operation != McpTabOperationKind.PlainSend)
                                        {
                                            Assert.True(decision.SetsMcpWriteActive);
                                        }
                                        else
                                        {
                                            Assert.False(decision.SetsMcpWriteActive);
                                        }
                                    }
                                }
                                else
                                {
                                    Assert.NotEmpty(decision.ErrorCode);
                                    Assert.False(decision.RequiresMcpLock);
                                    Assert.Equal(0, decision.McpLockWaitMs);
                                    Assert.False(decision.MustCancelActiveMcpFirst);
                                    Assert.False(decision.MustStopNonInteractiveAutomation);
                                    if (decision.ErrorCode != McpErrorCodes.TabBusy)
                                    {
                                        Assert.Null(decision.ConflictSource);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private static McpTabArbitrationState DisconnectedState(
        SequenceRunMode userMode = SequenceRunMode.Idle,
        bool periodic = false,
        bool quick = false,
        bool autoReply = false) =>
        State(
            connectionState: SessionState.Disconnected,
            userMode: userMode,
            periodic: periodic,
            quick: quick,
            autoReply: autoReply);

    private static void AssertAutomationDenied(params McpTabArbitrationDecision[] decisions)
    {
        var conflictSources = decisions.Select(static d => d.ConflictSource).ToArray();
        Assert.Equal(
            new[]
            {
                McpTabArbiter.ConflictPeriodic,
                McpTabArbiter.ConflictQuickSequence,
                McpTabArbiter.ConflictAutoReply,
                McpTabArbiter.ConflictUserSequence,
            },
            conflictSources);
        Assert.All(
            decisions,
            d =>
            {
                Assert.False(d.Allowed);
                Assert.Equal(McpErrorCodes.TabBusy, d.ErrorCode);
                Assert.False(d.MustStopNonInteractiveAutomation);
                Assert.False(d.MustCancelActiveMcpFirst);
                Assert.False(d.RequiresMcpLock);
            });
    }

    [Fact]
    public void ModbusActive_BlocksPlainSendSendAndExpectAndLineControlWithConflictModbus()
    {
        var state = State(modbus: true);

        var plainSend = McpTabArbiter.Evaluate(state, McpTabOperationKind.PlainSend);
        var expect = McpTabArbiter.Evaluate(state, McpTabOperationKind.SendAndExpect);
        var line = McpTabArbiter.Evaluate(state, McpTabOperationKind.LineControl);
        var flashNoForce = McpTabArbiter.Evaluate(state, McpTabOperationKind.ConnectionReleaseForFlash);
        var flashForce = McpTabArbiter.Evaluate(
            state,
            McpTabOperationKind.ConnectionReleaseForFlash,
            new McpTabArbitrationOptions(ForceStopAutomation: true));

        Assert.False(plainSend.Allowed);
        Assert.Equal(McpErrorCodes.TabBusy, plainSend.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictModbus, plainSend.ConflictSource);

        Assert.False(expect.Allowed);
        Assert.Equal(McpErrorCodes.TabBusy, expect.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictModbus, expect.ConflictSource);

        Assert.False(line.Allowed);
        Assert.Equal(McpErrorCodes.TabBusy, line.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictModbus, line.ConflictSource);

        Assert.False(flashNoForce.Allowed);
        Assert.Equal(McpTabArbiter.ConflictModbus, flashNoForce.ConflictSource);

        Assert.True(flashForce.Allowed);
        Assert.True(flashForce.MustStopNonInteractiveAutomation);
    }

    private static McpTabArbitrationState State(
        SessionState connectionState = SessionState.Connected,
        bool released = false,
        SequenceRunMode userMode = SequenceRunMode.Idle,
        SequenceRunMode mcpMode = SequenceRunMode.Idle,
        bool periodic = false,
        bool quick = false,
        bool autoReply = false,
        bool mcpWriteActive = false,
        bool modbus = false) =>
        new(
            connectionState,
            released,
            userMode,
            mcpMode,
            periodic,
            quick,
            autoReply,
            mcpWriteActive,
            IsModbusActive: modbus);
}
