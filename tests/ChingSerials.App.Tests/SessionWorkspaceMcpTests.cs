using ChingSerials.App.Tests.Support;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Modbus;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// M11.4 workspace arbitration (Spec 12 §3.2, Z7/Z8): MCP grants are per-tab, never persisted, and
/// MCP operations never mutate the user's interactive runner. Device-bound open and the
/// ReleasedForFlash lease/reconnect state machine are exercised against the demo loopback transport.
/// </summary>
public sealed class SessionWorkspaceMcpTests
{
    [Fact]
    public async Task NewTab_HasNoMcpGrant_AndLeavesUserRunnerIdle()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();

        Assert.False(workspace.IsMcpAuthorized);
        Assert.Null(workspace.AuthorizedDeviceFingerprint);
        Assert.False(workspace.IsManualTxBlockedByMcp);
        Assert.False(workspace.IsManualTxBlocked);
        Assert.False(workspace.IsReleasedForFlash);
        Assert.Null(workspace.ReleasedForFlashPortName);
        Assert.Equal(SequenceRunMode.Idle, workspace.InteractiveSequenceRunner.Status.Mode);
    }

    [Fact]
    public async Task SetMcpAuthorized_RaisesStateChanged_AndRevokeClearsFingerprint()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        var stateChanges = 0;
        var metadataChanges = 0;
        workspace.McpStateChanged += (_, _) => stateChanges++;
        workspace.TabMetadataChanged += (_, _) => metadataChanges++;

        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);

        Assert.True(workspace.IsMcpAuthorized);
        Assert.Equal(env.DemoPort.Identity.Fingerprint, workspace.AuthorizedDeviceFingerprint);
        Assert.Equal(1, stateChanges);
        Assert.Equal(1, metadataChanges);

        workspace.SetMcpAuthorized(false);

        Assert.False(workspace.IsMcpAuthorized);
        Assert.Null(workspace.AuthorizedDeviceFingerprint);
        Assert.Equal(2, stateChanges);
        Assert.Equal(2, metadataChanges);
    }

    [Fact]
    public async Task SendFromMcp_WhileDisconnected_ReturnsNotConnected()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();

        var result = await workspace.SendFromMcpAsync(
            new SendRequest("ping", PayloadFormat.Text));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.NotConnected, result.ErrorCode);
        Assert.Equal(SequenceRunMode.Idle, workspace.InteractiveSequenceRunner.Status.Mode);
    }

    [Fact]
    public async Task SendFromMcp_WhileUserSequenceActive_ReturnsTabBusy_AndNeverTouchesUserRunner()
    {
        await using var env = new TestEnvironment();
        var userRunner = new FakeInteractiveSequenceRunner();
        await using var workspace = env.CreateSerialWorkspace(userRunner);
        await ConnectDemoAsync(workspace, env);

        userRunner.Mode = SequenceRunMode.RunningAll;
        Assert.True(workspace.IsManualTxBlocked);

        var result = await workspace.SendFromMcpAsync(
            new SendRequest("ping", PayloadFormat.Text));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.TabBusy, result.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictUserSequence, result.ConflictSource);
        Assert.Equal(SequenceRunMode.RunningAll, userRunner.Status.Mode);
        Assert.False(workspace.IsManualTxBlockedByMcp);
        Assert.True(workspace.IsManualTxBlocked);
    }

    [Fact]
    public async Task ConnectionOpen_WithMismatchedGrant_ReturnsTabMcpNotAuthorized()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, "usb:some-other-device");

        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName,
            ExpectedDeviceFingerprint: "usb:some-other-device"));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, result.ErrorCode);
        Assert.Equal(SessionState.Disconnected, workspace.Session.State);
    }

    [Fact]
    public async Task ConnectionOpen_WithMatchingGrant_ConnectsTheAuthorizedDevice()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);

        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));

        Assert.True(result.Success, result.Message);
        Assert.True(result.Value.IsConnected);
        Assert.False(result.Value.IsReleasedForFlash);
        Assert.Equal(SessionState.Connected, workspace.Session.State);
        Assert.Equal("DEMO-LOOPBACK", workspace.Session.CurrentPort?.PortName);
    }

    [Fact]
    public async Task ReleaseForFlash_KeepsThePortLease_AndSuspendsAutoReconnect()
    {
        await using var env = new TestEnvironment();
        var leases = new RecordingLeaseRegistry();
        await using var workspace = env.CreateSerialWorkspace(leases: leases);
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await ConnectDemoAsync(workspace, env);

        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.ReleaseForFlash,
            workspace.TabId));

        Assert.True(result.Success, result.Message);
        Assert.True(workspace.IsReleasedForFlash);
        Assert.Equal("DEMO-LOOPBACK", workspace.ReleasedForFlashPortName);
        Assert.Equal(SessionState.Disconnected, workspace.Session.State);
        Assert.False(workspace.Session.AutoReconnectEnabled);

        Assert.Contains("DEMO-LOOPBACK", leases.Acquired);
        Assert.Equal(0, leases.ReleaseCalls);
        Assert.Equal(0, leases.ReleaseAllCalls);
    }

    [Fact]
    public async Task Reconnect_ResolvesARenumberedPortByDeviceFingerprint()
    {
        await using var env = new TestEnvironment();
        var leases = new RecordingLeaseRegistry();
        await using var workspace = env.CreateSerialWorkspace(leases: leases);
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await ConnectDemoAsync(workspace, env);
        await ReleaseForFlashAsync(workspace);

        env.Discovery.SetPorts(env.DemoPort with { PortName = "DEMO-LOOPBACK-17" });

        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Reconnect,
            workspace.TabId,
            WaitForPortMs: 200));

        Assert.True(result.Success, result.Message);
        Assert.False(workspace.IsReleasedForFlash);
        Assert.True(result.Value.PortChanged);
        Assert.True(result.Value.IsConnected);
        Assert.Equal("DEMO-LOOPBACK-17", workspace.Session.CurrentPort?.PortName);
        Assert.Contains("DEMO-LOOPBACK-17", leases.Acquired);
    }

    [Fact]
    public async Task Reconnect_WithoutAReleasedSnapshot_ReturnsPortNotFound()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();

        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Reconnect,
            workspace.TabId,
            WaitForPortMs: 0));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.PortNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task Reconnect_WithMismatchedDeviceFingerprint_ReturnsTabMcpNotAuthorized()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await ConnectDemoAsync(workspace, env);
        await ReleaseForFlashAsync(workspace);

        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Reconnect,
            workspace.TabId,
            ExpectedDeviceFingerprint: "usb:another-device",
            WaitForPortMs: 0));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, result.ErrorCode);
    }

    [Fact]
    public async Task UserAutomationStart_CancelsAnActiveMcpTabOperation()
    {
        await using var env = new TestEnvironment();
        env.McpSettings.Set(McpSettings.Default with { IsEnabled = true });
        await using var workspace = env.CreateSerialWorkspace();
        using var operationCts = env.Coordinator.CreateLinkedOperationCts(
            "test-connection",
            workspace.TabId,
            isHttp: false,
            CancellationToken.None);

        Assert.False(operationCts.IsCancellationRequested);

        await workspace.SetAutoReplyEnabledAsync(true);
        try
        {
            Assert.True(operationCts.IsCancellationRequested);
            Assert.True(workspace.AutoReply.Status.IsEnabled);
        }
        finally
        {
            await workspace.SetAutoReplyEnabledAsync(false);
        }
    }

    [Fact]
    public async Task PlainSend_WhileReleasedForFlash_ReturnsReleasedForFlash()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await ConnectDemoAsync(workspace, env);
        await ReleaseForFlashAsync(workspace);

        var result = await workspace.SendFromMcpAsync(
            new SendRequest("ping", PayloadFormat.Text));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.ReleasedForFlash, result.ErrorCode);
    }

    [Fact]
    public async Task Reconnect_ResolvesARenumberedPortByUniqueVidPid_AndReleasesTheOldLease()
    {
        await using var env = new TestEnvironment();
        var leases = new RecordingLeaseRegistry();
        await using var workspace = env.CreateSerialWorkspace(leases: leases);
        var original = env.DemoPort with
        {
            PortName = "DEMO-RENUM-A",
            Identity = BridgeIdentity("usb:bridge-a"),
        };
        env.Discovery.SetPorts(original);
        workspace.SetMcpAuthorized(true, original.Identity.Fingerprint);

        var opened = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: original.PortName,
            ExpectedDeviceFingerprint: original.Identity.Fingerprint));
        Assert.True(opened.Success, opened.Message);
        await ReleaseForFlashAsync(workspace);

        env.Discovery.SetPorts(original with
        {
            PortName = "DEMO-RENUM-B",
            Identity = BridgeIdentity("usb:bridge-b"),
        });

        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Reconnect,
            workspace.TabId,
            WaitForPortMs: 200));

        Assert.True(result.Success, result.Message);
        Assert.True(result.Value.PortChanged);
        Assert.Equal("DEMO-RENUM-B", workspace.Session.CurrentPort?.PortName);
        Assert.Contains("DEMO-RENUM-A", leases.Released);
        Assert.Contains("DEMO-RENUM-B", leases.Acquired);
    }

    [Fact]
    public async Task SendAndExpect_WhenUserPreempts_ReturnsCancelledWithTheUserConflictSource()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await ConnectDemoAsync(workspace, env);

        var sendTask = workspace.SendAndExpectFromMcpAsync(CreateWaitingStep());
        await WaitForMcpOperationAsync(workspace);

        env.Coordinator.CancelTabOperation(workspace.TabId, McpTabArbiter.ConflictUserSequence);

        var result = await sendTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.Cancelled, result.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictUserSequence, result.ConflictSource);
    }

    [Fact]
    public async Task SendAndExpect_WhenEmergencyPaused_ReturnsPaused()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await ConnectDemoAsync(workspace, env);

        var sendTask = workspace.SendAndExpectFromMcpAsync(CreateWaitingStep());
        await WaitForMcpOperationAsync(workspace);

        await env.Coordinator.TriggerEmergencyPauseAsync(env.McpSettings);

        var result = await sendTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.Paused, result.ErrorCode);
    }

    [Fact]
    public async Task ModbusOccupancy_BlocksMcpWritesAndForwardingForFullInFlightAndPollingDuration()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await ConnectDemoAsync(workspace, env);

        Assert.False(workspace.Forwarder.IsInboundWriteBlocked);

        // 1. One-shot in-flight Modbus transaction must block MCP PlainSend and Forwarding until completion.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ModbusTransactionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var txTask = workspace.ExecuteModbusTransactionAsync(async (_, _) =>
        {
            entered.TrySetResult();
            return await release.Task.ConfigureAwait(false);
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(workspace.Forwarder.IsInboundWriteBlocked);
        Assert.True(workspace.HasActiveWorkForCloseConfirmation);

        var mcpDuringTx = await workspace.SendFromMcpAsync(new SendRequest("ping", PayloadFormat.Text));
        Assert.False(mcpDuringTx.Success);
        Assert.Equal(McpErrorCodes.TabBusy, mcpDuringTx.ErrorCode);
        Assert.Equal(McpTabArbiter.ConflictModbus, mcpDuringTx.ConflictSource);

        release.TrySetResult(new ModbusTransactionResult(
            1, true, ModbusErrorKind.None, ModbusExceptionCode.None, null,
            ModbusFunctionCode.ReadHoldingRegisters, 1, 0, 1, [0], [], null, 5));
        await txTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(workspace.Forwarder.IsInboundWriteBlocked);

        // 2. Active Modbus polling must also block MCP PlainSend and Forwarding until stopped.
        await workspace.StartModbusPollingAsync(
            slaveId: 1,
            ModbusFunctionCode.ReadHoldingRegisters,
            startAddress: 0,
            quantity: 1,
            intervalMs: 200,
            timeoutMs: 100);
        try
        {
            Assert.True(workspace.Forwarder.IsInboundWriteBlocked);
            var mcpDuringPoll = await workspace.SendFromMcpAsync(new SendRequest("ping", PayloadFormat.Text));
            Assert.False(mcpDuringPoll.Success);
            Assert.Equal(McpErrorCodes.TabBusy, mcpDuringPoll.ErrorCode);
            Assert.Equal(McpTabArbiter.ConflictModbus, mcpDuringPoll.ConflictSource);
        }
        finally
        {
            await workspace.Modbus.StopPollingAsync();
        }

        Assert.False(workspace.Forwarder.IsInboundWriteBlocked);

        // 3. Reverse exclusion (R1): starting PeriodicSend while a one-shot Modbus transaction is
        // in-flight must cancel and drain the Modbus transaction before PeriodicSender begins.
        var inFlightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightCancelled = false;
        var inFlightTask = workspace.ExecuteModbusTransactionAsync(async (_, ct) =>
        {
            inFlightEntered.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                inFlightCancelled = true;
            }

            return new ModbusTransactionResult(
                2, false, ModbusErrorKind.Cancelled, ModbusExceptionCode.None, null,
                ModbusFunctionCode.ReadHoldingRegisters, 1, 0, 1, [], [], null, 1);
        });

        await inFlightEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await workspace.StartPeriodicSendAsync(new PeriodicSendOptions(new SendRequest("ping", PayloadFormat.Text), IntervalMs: 500));
        try
        {
            Assert.True(inFlightCancelled);
            Assert.True(inFlightTask.IsCompleted);
            Assert.False(workspace.IsModbusActive);
            Assert.True(workspace.PeriodicSender.Status.IsRunning);
        }
        finally
        {
            await workspace.PeriodicSender.StopAsync();
        }
    }

    private static SequenceStep CreateWaitingStep() =>
        new(
            Id: "mcp-send",
            Name: "MCP send",
            Payload: "ping",
            Expectation: new SequenceStepExpectation(
                MatchPattern: "never-received",
                AutoReplyMatchMode.Contains,
                TimeoutMs: 5_000));

    private static DeviceIdentity BridgeIdentity(string fingerprint) =>
        new(
            Fingerprint: fingerprint,
            Confidence: DeviceIdentityConfidence.InstanceId,
            VendorId: "VIDX",
            ProductId: "PIDY",
            SerialNumber: null,
            UsbInterface: null,
            LocationPath: null);

    private static async Task WaitForMcpOperationAsync(
        ChingSerials.App.Shell.SessionWorkspace workspace)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!workspace.IsMcpOperationActive)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("The MCP operation did not start.");
            }

            await Task.Delay(10);
        }
    }

    private static async Task ConnectDemoAsync(
        ChingSerials.App.Shell.SessionWorkspace workspace,
        TestEnvironment env)
    {
        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));
        Assert.True(result.Success, result.Message);
    }

    private static async Task ReleaseForFlashAsync(ChingSerials.App.Shell.SessionWorkspace workspace)
    {
        var result = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.ReleaseForFlash,
            workspace.TabId));
        Assert.True(result.Success, result.Message);
        Assert.True(workspace.IsReleasedForFlash);
    }
}
