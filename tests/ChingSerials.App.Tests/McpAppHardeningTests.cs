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

        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            auditLog,
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new DummyTabShellCoordinator());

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

        // 4. OnViewClosed resets token reveal and detaches audit subscription (Audit 4 H1).
        vm.IsTokenRevealed = true;
        vm.OnViewClosed();
        Assert.False(vm.IsTokenRevealed);

        auditLog.Record(new McpAuditEntry(
            DateTimeOffset.UtcNow, McpTransportKind.NamedPipe, "c1", null, "serial_read", null, true, McpErrorCodes.None, 2, null));
        Assert.Single(vm.AuditEntries);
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
