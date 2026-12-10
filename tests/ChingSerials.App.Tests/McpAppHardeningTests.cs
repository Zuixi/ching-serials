using System.Net;
using System.Net.Sockets;
using System.Text;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Core.Waveform;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.Messaging;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// Regression tests covering the adversarial audit hardening across App-layer MCP host, workspace
/// arbitration, capture manager, template builder, and Settings ViewModel.
/// </summary>
public sealed class McpAppHardeningTests
{
    [Fact]
    public async Task SessionWorkspace_CancelHttpAndCancelConnection_CancelInFlightMcpOperation()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);

        var open = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));
        Assert.True(open.Success, open.Message);

        // 1. HTTP cancellation must cancel in-flight SendAndExpect (Audit 3 C1).
        var httpContext = new McpRequestContext(McpTransportKind.StreamableHttp, "http-session-1", null, IsHttp: true);
        var httpTask = workspace.SendAndExpectFromMcpAsync(CreateWaitingStep(), httpContext);
        await WaitUntilAsync(() => workspace.IsMcpOperationActive);

        env.Coordinator.CancelHttp();
        var httpResult = await httpTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(httpResult.Success);
        Assert.Equal(McpErrorCodes.Cancelled, httpResult.ErrorCode);

        // 2. Per-connection cancellation must cancel in-flight SendAndExpect (Audit 3 C1).
        var pipeContext = new McpRequestContext(McpTransportKind.NamedPipe, "pipe-conn-42", null);
        var pipeTask = workspace.SendAndExpectFromMcpAsync(CreateWaitingStep(), pipeContext);
        await WaitUntilAsync(() => workspace.IsMcpOperationActive);

        env.Coordinator.CancelConnection("pipe-conn-42");
        var pipeResult = await pipeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pipeResult.Success);
        Assert.Equal(McpErrorCodes.Cancelled, pipeResult.ErrorCode);
    }

    [Fact]
    public async Task SessionWorkspace_UserToMcpLockTransition_RaisesManualTxBlockedChanged()
    {
        await using var env = new TestEnvironment();
        var userRunner = new FakeInteractiveSequenceRunner();
        await using var workspace = env.CreateSerialWorkspace(userRunner);
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        var open = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));
        Assert.True(open.Success, open.Message);

        var observedStates = new List<(bool Blocked, bool ByMcp)>();
        workspace.ManualTxBlockedChanged += (_, blocked) =>
            observedStates.Add((blocked, workspace.IsManualTxBlockedByMcp));

        var mcpTask = workspace.SendAndExpectFromMcpAsync(CreateWaitingStep());
        await WaitUntilAsync(() => workspace.IsManualTxBlockedByMcp);

        // Transition straight to user sequence while MCP is still unwinding: blocked stays true,
        // yet the lock source changes from McpOperation -> UserSequence (Audit 4 H3).
        userRunner.Mode = SequenceRunMode.RunningAll;
        env.Coordinator.CancelTabOperation(workspace.TabId, McpTabArbiter.ConflictUserSequence);
        await mcpTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(workspace.IsManualTxBlocked);
        Assert.False(workspace.IsManualTxBlockedByMcp);
        Assert.Contains(observedStates, static s => s.Blocked && s.ByMcp);
        Assert.Contains(observedStates, static s => s.Blocked && !s.ByMcp);
    }

    [Fact]
    public async Task SessionWorkspace_ReleasedForFlash_PreservesLeaseAcrossPortBusyRetries()
    {
        await using var env = new TestEnvironment();
        var busyTransportFactory = new FailOnceBusyTransportFactory();
        var leases = new RecordingLeaseRegistry();
        var port = new PortDescriptor(
            "COM42",
            "Test MCU (COM42)",
            "Test MCU",
            "Test MCU",
            "Vendor",
            "Port",
            null,
            false,
            new DeviceIdentity("usb:mcu-42", DeviceIdentityConfidence.SerialNumber, "10C4", "EA60", "SN42", null, null));
        env.Discovery.SetPorts(port);

        await using var workspace = new SessionWorkspace(
            new PortSession(busyTransportFactory, env.Discovery, env.Checksums),
            new FileRecorderTap(),
            new PeriodicSender(env.Checksums),
            new QuickCommandSequenceRunner(),
            new AutoReplyTap(),
            new FakeInteractiveSequenceRunner(),
            new FakeForwarderEngine(),
            new WaveformTap(),
            env.TransportFactory,
            leases,
            env.ProfileStore,
            env.SettingsStore,
            env.Localization,
            env.Messenger,
            env.Coordinator,
            env.Discovery,
            env.McpSettings);

        workspace.SetMcpAuthorized(true, port.Identity.Fingerprint);
        var opened = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: port.PortName));
        Assert.True(opened.Success, opened.Message);

        var released = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.ReleaseForFlash,
            workspace.TabId));
        Assert.True(released.Success, released.Message);
        Assert.Equal(0, leases.ReleaseCalls);

        // First reconnect attempt throws PortBusy; second attempt succeeds. Lease must never be dropped (Audit 3 C3).
        busyTransportFactory.BusyFailuresRemaining = 1;
        var reconnected = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Reconnect,
            workspace.TabId,
            WaitForPortMs: 2_000));

        Assert.True(reconnected.Success, reconnected.Message);
        Assert.Equal(0, leases.ReleaseCalls);
        Assert.Equal(workspace.TabId, leases.TryGetOwner("COM42")?.OwnerTabId);
    }

    [Fact]
    public async Task SessionWorkspace_ReconnectFromFlashBanner_SucceedsDuringEmergencyPause()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);

        var open = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));
        Assert.True(open.Success, open.Message);

        var released = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.ReleaseForFlash,
            workspace.TabId));
        Assert.True(released.Success, released.Message);

        await env.Coordinator.TriggerEmergencyPauseAsync(env.McpSettings);

        // User-initiated reconnect button on the flash banner must work even while MCP is paused (Audit 3 M5).
        var reconnected = await workspace.ReconnectFromFlashBannerAsync();
        Assert.True(reconnected.Success, reconnected.Message);
        Assert.Equal(SessionState.Connected, workspace.Session.State);
        Assert.False(workspace.IsReleasedForFlash);
    }

    [Fact]
    public async Task SessionWorkspace_SendAndExpectTimeout_PreservesPartialStepResult()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);

        var open = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));
        Assert.True(open.Success, open.Message);

        var step = new SequenceStep(
            Id: "s1",
            Name: "Timeout step",
            Payload: "ping",
            Expectation: new SequenceStepExpectation("unmatched-token", AutoReplyMatchMode.Contains, TimeoutMs: 120));

        var result = await workspace.SendAndExpectFromMcpAsync(step);

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.ExpectTimeout, result.ErrorCode);
        Assert.True(result.Value.BytesSent > 0);
        Assert.NotNull(result.Value.TxSequenceId);
    }

    [Fact]
    public async Task SessionWorkspace_DisposeWhileMcpOpActive_DoesNotThrowObjectDisposedException()
    {
        await using var env = new TestEnvironment();
        var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);

        var open = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));
        Assert.True(open.Success, open.Message);

        var sendTask = workspace.SendAndExpectFromMcpAsync(CreateWaitingStep());
        await WaitUntilAsync(() => workspace.IsMcpOperationActive);

        await workspace.DisposeAsync();
        var result = await sendTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Success);
    }

    [Fact]
    public async Task SessionWorkspace_OpenByDeviceFingerprintOnly_ResolvesPort()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);

        var open = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: null,
            DeviceFingerprint: env.DemoPort.Identity.Fingerprint));

        Assert.True(open.Success, open.Message);
        Assert.Equal(env.DemoPort.PortName, workspace.Session.CurrentPort?.PortName);
    }

    [Fact]
    public async Task BusMonitorWorkspace_RevokingMcpAuthorization_CancelsActiveOperation()
    {
        await using var env = new TestEnvironment();
        await using var bus = env.CreateBusMonitorWorkspace();
        bus.SetMcpAuthorized(true, "usb:bus-a|usb:bus-b");

        using var opCts = env.Coordinator.CreateLinkedOperationCts(
            "pipe-bus-1",
            bus.TabId,
            isHttp: false,
            CancellationToken.None);
        Assert.False(opCts.IsCancellationRequested);

        bus.SetMcpAuthorized(false);

        Assert.True(opCts.IsCancellationRequested);
        Assert.Equal("revoked", env.Coordinator.GetTabConflictSource(bus.TabId));
    }

    [Fact]
    public async Task McpCaptureManager_EnforcesUncRejection_BusMonitorRaw_QuotaBeforeDir_AndReservedNames()
    {
        await using var env = new TestEnvironment();
        await using var bus = env.CreateBusMonitorWorkspace();
        await using var serial = env.CreateSerialWorkspace();

        await using var secondSerial = env.CreateSerialWorkspace();
        var dummyCoordinator = new DummyTabShellCoordinator(serial, bus, secondSerial);

        // 1. UNC path rejection before creating directory (Audit 3 C4).
        await using var uncManager = new McpCaptureManager(new UncCapturesPaths(env.Paths), env.McpSettings, dummyCoordinator);
        var uncResult = await uncManager.StartAsync(
            new McpLogRequest(serial.TabId, McpLogAction.CaptureStart),
            CancellationToken.None);
        Assert.False(uncResult.Success);
        Assert.Equal(McpErrorCodes.StorageError, uncResult.ErrorCode);

        // 2. BusMonitor rejects raw binary format with INVALID_ARGUMENT (Audit 3 M4).
        await using var manager = new McpCaptureManager(env.Paths, env.McpSettings, dummyCoordinator);
        var rawBus = await manager.StartAsync(
            new McpLogRequest(bus.TabId, McpLogAction.CaptureStart, Format: "raw"),
            CancellationToken.None);
        Assert.False(rawBus.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, rawBus.ErrorCode);

        // 3. Quota exceeded BEFORE creating captures/ directory (Audit 3 H3).
        env.McpSettings.Set(McpSettings.Default with { MaxCaptureMegabytes = 16 });
        var overQuota = await manager.StartAsync(
            new McpLogRequest(serial.TabId, McpLogAction.CaptureStart, Format: "text", MaxMb: 20),
            CancellationToken.None);
        Assert.False(overQuota.Success);
        Assert.Equal(McpErrorCodes.CaptureLimitExceeded, overQuota.ErrorCode);
        Assert.False(Directory.Exists(env.Paths.CapturesDirectory));

        // 4. Windows reserved device names are neutralized safely (Audit 3 H3).
        var reserved = await manager.StartAsync(
            new McpLogRequest(serial.TabId, McpLogAction.CaptureStart, Format: "text", FileName: "CON.log", MaxMb: 10),
            CancellationToken.None);
        Assert.True(reserved.Success, reserved.Message);
        Assert.NotNull(reserved.Value);
        Assert.NotNull(reserved.Value!.FilePath);
        var stem = Path.GetFileNameWithoutExtension(reserved.Value.FilePath!);
        Assert.NotEqual("CON", stem, StringComparer.OrdinalIgnoreCase);

        // 5. Concurrent quota accounts for active reserved MaxMb (10 + 7 > 16) (Audit 3 H3).
        var secondOverQuota = await manager.StartAsync(
            new McpLogRequest(secondSerial.TabId, McpLogAction.CaptureStart, Format: "text", MaxMb: 7),
            CancellationToken.None);
        Assert.False(secondOverQuota.Success);
        Assert.Equal(McpErrorCodes.CaptureLimitExceeded, secondOverQuota.ErrorCode);

        await manager.StopAsync(serial.TabId, CancellationToken.None);
    }

    [Fact]
    public async Task McpCaptureManager_ConcurrentCrossTabStarts_ReserveQuotaAtomically()
    {
        await using var env = new TestEnvironment();
        env.McpSettings.Set(McpSettings.Default with { MaxCaptureMegabytes = 16 });
        await using var first = env.CreateSerialWorkspace();
        await using var second = env.CreateSerialWorkspace();
        var coordinator = new DummyTabShellCoordinator(first, second);
        await using var manager = new McpCaptureManager(env.Paths, env.McpSettings, coordinator);

        var results = await Task.WhenAll(
            manager.StartAsync(
                new McpLogRequest(first.TabId, McpLogAction.CaptureStart, Format: "text", MaxMb: 12),
                CancellationToken.None),
            manager.StartAsync(
                new McpLogRequest(second.TabId, McpLogAction.CaptureStart, Format: "text", MaxMb: 12),
                CancellationToken.None));

        Assert.Equal(1, results.Count(static result => result.Success));
        var rejected = results.Single(static result => !result.Success);
        Assert.Equal(McpErrorCodes.CaptureLimitExceeded, rejected.ErrorCode);

        var activeTab = results[0].Success ? first.TabId : second.TabId;
        var waitingTab = results[0].Success ? second.TabId : first.TabId;
        await manager.StopAsync(activeTab, CancellationToken.None);

        var retry = await manager.StartAsync(
            new McpLogRequest(waitingTab, McpLogAction.CaptureStart, Format: "text", MaxMb: 12),
            CancellationToken.None);
        Assert.True(retry.Success, retry.Message);

        await manager.StopAsync(waitingTab, CancellationToken.None);
    }

    [Fact]
    public void McpConfigTemplateBuilder_NullOrBlankToken_UsesPlaceholder()
    {
        var json = McpConfigTemplateBuilder.BuildHttpConfig(11228, null);
        Assert.Contains($"Bearer {McpConfigTemplateBuilder.MaskedTokenPlaceholder}", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Bearer \"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AiMcpSettingsViewModel_SerializesToggles_RollsBackOnStorageError_AndResetsOnClose()
    {
        await using var env = new TestEnvironment();
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => throw new InvalidOperationException("HTTP host should not be created"));
        var auditLog = new McpAuditLog();

        using var lanProvider = new StaticLanAddressProvider("192.168.10.20");
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            auditLog,
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new DummyTabShellCoordinator(),
            lanProvider);

        // 1. Before OnViewOpened, audit log changes do NOT touch AuditEntries (Audit 4 H1).
        auditLog.Record(new McpAuditEntry(
            DateTimeOffset.UtcNow, McpTransportKind.NamedPipe, "c1", null, "serial_discover", null, true, McpErrorCodes.None, 1, null));
        Assert.Empty(vm.AuditEntries);

        vm.OnViewOpened();
        Assert.Single(vm.AuditEntries);

        // 2. Rapid toggles are serialized cleanly in order (Audit 4 H5).
        vm.IsEnabled = true;
        vm.IsEnabled = false;
        await WaitUntilAsync(() => env.McpSettings.Current.Revision >= 2);
        Assert.False(env.McpSettings.Current.IsEnabled);

        // 3. StorageException rolls back the UI toggle and exposes inline StatusErrorText (Audit 4 H5).
        env.McpSettings.NextUpdateFailure = new StorageException(
            StorageErrorKind.DiskFull,
            "Disk full",
            env.Paths.McpSettingsFilePath);
        vm.IsEnabled = true;
        await WaitUntilAsync(() => vm.HasStatusError);
        Assert.False(vm.IsEnabled);
        Assert.Equal("Error_StorageWithFileFormat", vm.StatusErrorText);

        // 3b. StorageException on LAN bind-mode switch rolls back HttpBindMode and HttpTemplate.
        vm.ConfirmLanExposureAsync = static () => Task.FromResult(true);
        vm.EnableHttpTransport = true;
        await WaitUntilAsync(() => env.McpSettings.Current.EnableHttpTransport);
        env.McpSettings.NextUpdateFailure = new StorageException(
            StorageErrorKind.DiskFull,
            "Disk full",
            env.Paths.McpSettingsFilePath);
        await vm.SelectLanBindModeCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.HttpBindMode == McpHttpBindMode.Loopback && vm.HasStatusError);
        Assert.Equal(McpHttpBindMode.Loopback, vm.HttpBindMode);
        Assert.Contains("http://127.0.0.1:11228/mcp", vm.HttpTemplate, StringComparison.Ordinal);

        // 4. OnViewClosed resets token reveal and detaches audit subscription (Audit 4 H1).
        vm.IsTokenRevealed = true;
        vm.OnViewClosed();
        Assert.False(vm.IsTokenRevealed);

        auditLog.Record(new McpAuditEntry(
            DateTimeOffset.UtcNow, McpTransportKind.NamedPipe, "c1", null, "serial_read", null, true, McpErrorCodes.None, 2, null));
        Assert.Single(vm.AuditEntries);
    }

    [Fact]
    public async Task AiMcpSettingsViewModel_SurfacesDpapiTokenDecryptWarning()
    {
        await using var env = new TestEnvironment();
        env.McpSettings.LastTokenDecryptFailed = true;
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => throw new InvalidOperationException("HTTP host should not be created"));

        using var lanProvider = new StaticLanAddressProvider("192.168.10.20");
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new DummyTabShellCoordinator(),
            lanProvider);

        Assert.True(vm.HasTokenDecryptWarning);

        env.McpSettings.LastTokenDecryptFailed = false;
        vm.OnViewOpened();

        Assert.False(vm.HasTokenDecryptWarning);
    }

    [Fact]
    public async Task TestLocalEndpoint_VerifiesTheRealMcpHttpEndpoint()
    {
        await using var env = new TestEnvironment();
        var port = FindFreePort();
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = port,
        });

        using var hub = new McpResourceSubscriptionHub();
        var agent = new FakeSerialAgentService();
        await using var hostManager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            agent,
            env.Paths,
            () => ChingSerials.App.Mcp.Http.McpHttpHostFactory.Create(
                agent,
                env.Coordinator,
                () => env.McpSettings.Current.OutputMode,
                hub,
                () => env.McpSettings.Current.DefaultMaxReadBytes));

        await hostManager.StartAsync();
        await WaitUntilAsync(
            () => hostManager.Status.HttpRunning
                && hostManager.Status.HttpPort == port
                && hostManager.Status.PipeRole == McpPipeHostRole.Primary,
            timeoutMs: 15_000);

        using var lanProvider = new StaticLanAddressProvider("192.168.10.20");
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new DummyTabShellCoordinator(),
            lanProvider);

        await vm.TestLocalEndpointAsync();

        Assert.False(vm.IsTestEndpointResultError, vm.TestEndpointResultText);
    }

    [Fact]
    public async Task TestLocalEndpoint_FailsWhenHttpIsEnabledButTheHostIsNotRunning()
    {
        await using var env = new TestEnvironment();
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = FindFreePort(),
        });

        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => new DisabledHttpHost());

        await hostManager.StartAsync();
        await WaitUntilAsync(() => hostManager.Status.PipeRole == McpPipeHostRole.Primary);

        Assert.False(hostManager.Status.HttpRunning);

        using var lanProvider = new StaticLanAddressProvider("192.168.10.20");
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new DummyTabShellCoordinator(),
            lanProvider);

        await vm.TestLocalEndpointAsync();

        Assert.True(vm.IsTestEndpointResultError);
    }

    [Fact]
    public async Task TestLocalEndpoint_RejectsAForeignLoopbackHttpResponder()
    {
        await using var env = new TestEnvironment();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var foreignPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var responder = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();

            // Drain request headers so the probe can finish sending before the reply arrives.
            var buffer = new byte[1024];
            var received = 0;
            while (FindHeaderTerminator(buffer, received) < 0 && received < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(received));
                if (read == 0)
                {
                    break;
                }

                received += read;
            }

            const string body = """{"serverInfo":{"name":"foreign-service"}}""";
            var response =
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
            await stream.FlushAsync();
        });

        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = foreignPort,
        });

        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => new ForeignHttpHost(foreignPort));

        await hostManager.StartAsync();
        await WaitUntilAsync(
            () => hostManager.Status.HttpRunning && hostManager.Status.HttpPort == foreignPort);

        using var lanProvider = new StaticLanAddressProvider("192.168.10.20");
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new DummyTabShellCoordinator(),
            lanProvider);

        await vm.TestLocalEndpointAsync();
        await responder.WaitAsync(TimeSpan.FromSeconds(5));

        // A foreign 200 OK that does not identify this MCP server must fail the endpoint test.
        Assert.True(vm.IsTestEndpointResultError);
    }

    [Fact]
    public async Task ConnectSelected_RevokesAStaleGrantBeforeAProfilePersistenceFailure()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace(profileStore: new ThrowingProfileStore());
        var device = env.DemoPort with
        {
            Identity = env.DemoPort.Identity with
            {
                Fingerprint = "new:device:v2",
                SerialNumber = "NEW",
            },
        };

        // The tab was authorized for a different device (A). Connecting B must revoke the stale
        // grant before persistence runs, so the tab can never stay connected-but-authorized for A.
        workspace.SelectedPort = device;
        workspace.SetMcpAuthorized(true, "old:device:v1");

        await Assert.ThrowsAsync<StorageException>(() => workspace.ConnectSelectedAsync());

        Assert.Equal(SessionState.Connected, workspace.Session.State);
        Assert.False(workspace.IsMcpAuthorized);
        Assert.Null(workspace.AuthorizedDeviceFingerprint);
    }

    private static int FindFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(
            System.Net.IPAddress.Loopback,
            0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int FindHeaderTerminator(byte[] buffer, int length)
    {
        for (var i = 3; i < length; i++)
        {
            if (buffer[i - 3] == '\r'
                && buffer[i - 2] == '\n'
                && buffer[i - 1] == '\r'
                && buffer[i] == '\n')
            {
                return i + 1;
            }
        }

        return -1;
    }

    private sealed class StaticLanAddressProvider(string host) : ILanAddressProvider
    {
        public string CachedLanHost => host;

        public event EventHandler<string>? LanHostChanged
        {
            add { }
            remove { }
        }

        public void StartMonitoring()
        {
        }

        public void StopMonitoring()
        {
        }

        public void RequestRefresh()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class DisabledHttpHost : IMcpHttpHost
    {
        public bool IsRunning => false;

        public int? BoundPort => null;

        public McpHttpBindMode? BoundBindMode => null;

        public string? LastError => null;

        public Task StartAsync(
            int port,
            string bearerToken,
            McpHttpBindMode bindMode = McpHttpBindMode.Loopback,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ForeignHttpHost(int boundPort) : IMcpHttpHost
    {
        public bool IsRunning => true;

        public int? BoundPort => boundPort;

        public McpHttpBindMode? BoundBindMode => McpHttpBindMode.Loopback;

        public string? LastError => null;

        public Task StartAsync(
            int port,
            string bearerToken,
            McpHttpBindMode bindMode = McpHttpBindMode.Loopback,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingProfileStore : IDeviceProfileStore
    {
        public DeviceProfile? FindByFingerprint(string fingerprint) => null;

        public IReadOnlyList<DeviceProfile> GetAll() => Array.Empty<DeviceProfile>();

        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveProfileAsync(DeviceProfile profile, CancellationToken ct = default) =>
            throw new StorageException(
                StorageErrorKind.IoFailure,
                "profile store is unavailable (simulated).");
    }

    private static SequenceStep CreateWaitingStep() =>
        new(
            Id: "mcp-wait",
            Name: "Wait",
            Payload: "ping",
            Expectation: new SequenceStepExpectation("never-arrives", AutoReplyMatchMode.Contains, TimeoutMs: 5_000));

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied in time.");
            }

            await Task.Delay(15);
        }
    }

    private sealed class FailOnceBusyTransportFactory : ISerialTransportFactory
    {
        public int BusyFailuresRemaining { get; set; }

        public ISerialTransport Create() => new FailOnceBusyTransport(new LoopbackSerialTransport(), this);
    }

    private sealed class FailOnceBusyTransport(ISerialTransport inner, FailOnceBusyTransportFactory owner)
        : ISerialTransport
    {
        public bool IsOpen => inner.IsOpen;

        public string? PortName => inner.PortName;

        public PinSignals CurrentPins => inner.CurrentPins;

        public event EventHandler<PinSignals>? PinChanged
        {
            add => inner.PinChanged += value;
            remove => inner.PinChanged -= value;
        }

        public Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
        {
            if (owner.BusyFailuresRemaining > 0)
            {
                owner.BusyFailuresRemaining--;
                throw new SerialTransportException(SerialErrorKind.PortBusy, "Busy by external flasher");
            }

            return inner.OpenAsync(portName, config, ct);
        }

        public Task CloseAsync(CancellationToken ct = default) => inner.CloseAsync(ct);

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            inner.ReadAsync(buffer, ct);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
            inner.WriteAsync(data, ct);

        public void SetDtr(bool enabled) => inner.SetDtr(enabled);

        public void SetRts(bool enabled) => inner.SetRts(enabled);

        public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) =>
            inner.SendBreakAsync(durationMs, ct);

        public void FlushBuffers() => inner.FlushBuffers();

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class UncCapturesPaths(IStoragePaths inner) : IStoragePaths
    {
        public bool IsPortableMode => true;

        public string DataDirectory => @"\\server\share\ching-serials";

        public string SettingsFilePath => inner.SettingsFilePath;

        public string DeviceProfilesFilePath => inner.DeviceProfilesFilePath;

        public string QuickCommandsFilePath => inner.QuickCommandsFilePath;

        public string AutoReplyRulesFilePath => inner.AutoReplyRulesFilePath;

        public string SendHistoryFilePath => inner.SendHistoryFilePath;

        public string SequencesFilePath => inner.SequencesFilePath;

        public string ForwardRulesFilePath => inner.ForwardRulesFilePath;

        public string McpSettingsFilePath => inner.McpSettingsFilePath;

        public string CapturesDirectory => @"\\server\share\ching-serials\captures";
    }

    private sealed class DummyTabShellCoordinator(params ITabWorkspaceBase[] tabs) : ITabShellCoordinator
    {
        public IReadOnlyList<ITabWorkspaceBase> OpenTabs => tabs;

        public ITabWorkspaceBase? ActiveTab => null;

        public ISessionWorkspace? ActiveSerialWorkspace => null;

        public IMessenger? ActiveTabMessenger => null;

        public event EventHandler? TabsChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? ActiveTabChanged
        {
            add { }
            remove { }
        }

        public Guid CreateSerialTab(bool activate = true) => Guid.Empty;

        public Guid CreateBusMonitorTab(bool activate = true) => Guid.Empty;

        public bool ActivateTab(Guid tabId) => false;

        public Task<bool> RequestCloseTabAsync(Guid tabId) => Task.FromResult(false);
    }
}
