using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 3: cancellation &amp; Emergency Pause. Triggering the pause must stop an in-flight
/// blocking wait immediately, persist the paused flag, and gate every later call with <c>PAUSED</c>.
/// </summary>
public sealed class McpCancellationPauseTests
{
    [Fact]
    public async Task EmergencyPause_CancelsInFlightWait_AndPersistsAcrossStoreInstances()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());
        await store.LoadAsync();

        using var coordinator = new McpOperationCoordinator();
        using var linked = coordinator.CreateLinkedOperationCts(
            "pipe-emergency",
            tabId: null,
            isHttp: false,
            CancellationToken.None);

        var session = new TestReadableSession();
        var engine = new FrameReadQueryEngine();
        var readTask = engine.ReadAsync(
            session,
            new McpReadRequest { WaitTimeoutMs = 10_000, Direction = McpReadDirection.Rx },
            linked.Token);

        await WaitHelpers.UntilAsync(() => session.AttachedTapCount == 1);

        await coordinator.TriggerEmergencyPauseAsync(store).WaitAsync(TimeSpan.FromSeconds(5));

        var result = await readTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.Cancelled, result.ErrorCode);
        Assert.True(linked.Token.IsCancellationRequested);
        Assert.True(coordinator.IsEmergencyPaused);

        // The pause is durably stored in mcp.json and visible to a brand-new store instance (as the
        // companion relay would see after a GUI restart).
        using var fresh = new McpSettingsStore(paths, new AtomicJsonStore());
        await fresh.LoadAsync();
        Assert.True(fresh.Current.IsEmergencyPaused);
        Assert.Equal(1, fresh.Current.Revision);
    }

    [Fact]
    public async Task AfterEmergencyPause_NewOperationTokensStayLive_ButThePolicyGateDeniesWithPaused()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());
        await store.LoadAsync();

        using var coordinator = new McpOperationCoordinator();
        await coordinator.TriggerEmergencyPauseAsync(store).WaitAsync(TimeSpan.FromSeconds(5));

        using var next = coordinator.CreateLinkedOperationCts(
            "pipe-after-pause",
            tabId: null,
            isHttp: false,
            CancellationToken.None);

        // The cancellation tree is immediately reusable: the fresh CTS is not pre-cancelled.
        Assert.False(next.Token.IsCancellationRequested);

        // The gate is wired directly to the live coordinator + settings store (not a hardcoded flag).
        var runtime = new LiveRuntimeState(store, coordinator);
        var gate = new McpPolicyGate(new StaticAuthorizationContext(), runtime, new McpAuditLog());
        using var decision = gate.Evaluate(
            new McpPolicyRequest(
                "serial_read",
                McpCapability.Read,
                McpTransportKind.NamedPipe,
                "pipe-after-pause"));

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.Paused, decision.ErrorCode);
    }

    [Fact]
    public async Task Resume_ClearsTheInMemoryFlag_AndTheGateAllowsAgain()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());
        await store.LoadAsync();
        await store.UpdateAsync(static s => s with { IsEnabled = true });

        using var coordinator = new McpOperationCoordinator();
        await coordinator.TriggerEmergencyPauseAsync(store).WaitAsync(TimeSpan.FromSeconds(5));
        await store.UpdateAsync(static s => s with { IsEmergencyPaused = false });
        coordinator.ClearEmergencyPause();
        Assert.False(coordinator.IsEmergencyPaused);
        Assert.False(store.Current.IsEmergencyPaused);

        var runtime = new LiveRuntimeState(store, coordinator);
        var gate = new McpPolicyGate(new StaticAuthorizationContext(), runtime, new McpAuditLog());
        using var decision = gate.Evaluate(
            new McpPolicyRequest(
                "serial_discover",
                McpCapability.Read,
                McpTransportKind.NamedPipe,
                "pipe-resumed"));

        Assert.True(decision.Allowed);
    }

    private sealed class LiveRuntimeState(McpSettingsStore store, McpOperationCoordinator coordinator)
        : IMcpRuntimeState
    {
        public McpSettings CurrentSettings => store.Current with { IsEnabled = true };

        public McpPolicyProfile GetEffectiveProfile()
        {
            var settings = CurrentSettings;
            return new McpPolicyProfile(
                BypassMasterSettingsSwitch: false,
                EffectiveScope: settings.Scope,
                AllowRead: settings.AllowRead,
                AllowWrite: settings.AllowWrite,
                AllowHardwareControl: settings.AllowHardwareControl,
                AllowCapture: settings.AllowCapture);
        }

        public bool IsEmergencyPaused => coordinator.IsEmergencyPaused || store.Current.IsEmergencyPaused;

        public event EventHandler? PolicyOrPauseChanged
        {
            add { }
            remove { }
        }
    }
}
