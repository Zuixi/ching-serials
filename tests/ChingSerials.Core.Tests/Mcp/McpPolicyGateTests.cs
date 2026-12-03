using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class McpPolicyGateTests
{
    [Fact]
    public void MasterSwitchDisabled_DeniesWithMcpDisabledAndAudits()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { IsEnabled = false };

        using var decision = h.Gate.Evaluate(Request());

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.McpDisabled, decision.ErrorCode);
        var entry = Assert.Single(h.Audit.GetRecent());
        Assert.False(entry.Succeeded);
        Assert.Equal(McpErrorCodes.McpDisabled, entry.ErrorCode);
        Assert.Equal("serial_test", entry.OperationName);
        Assert.Equal("conn-1", entry.ConnectionId);
        Assert.Equal(4242, entry.ClientProcessId);
    }

    [Fact]
    public void BypassMasterSwitch_AllowsWhenSettingsDisabled()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { IsEnabled = false };
        h.Runtime.Profile = h.Runtime.Profile with { BypassMasterSettingsSwitch = true };

        using var decision = h.Gate.Evaluate(Request());

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void EmergencyPause_DeniesWithPaused()
    {
        var h = new Harness();
        h.Runtime.IsEmergencyPaused = true;

        using var decision = h.Gate.Evaluate(Request());

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.Paused, decision.ErrorCode);
    }

    [Fact]
    public void RateLimit_GlobalCapDensAcrossConnections()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxCallsPerSecond = 2 };

        using var first = h.Gate.Evaluate(Request(connectionId: "conn-a"));
        using var second = h.Gate.Evaluate(Request(connectionId: "conn-b"));
        using var third = h.Gate.Evaluate(Request(connectionId: "conn-c"));

        Assert.True(first.Allowed);
        Assert.True(second.Allowed);
        Assert.False(third.Allowed);
        Assert.Equal(McpErrorCodes.RateLimited, third.ErrorCode);
    }

    [Fact]
    public void RateLimit_PerConnectionCapIsCeilingOfHalfGlobal()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxCallsPerSecond = 4 };

        using var first = h.Gate.Evaluate(Request(connectionId: "conn-a"));
        using var second = h.Gate.Evaluate(Request(connectionId: "conn-a"));
        using var third = h.Gate.Evaluate(Request(connectionId: "conn-a"));

        Assert.True(first.Allowed);
        Assert.True(second.Allowed);
        Assert.False(third.Allowed);
        Assert.Equal(McpErrorCodes.RateLimited, third.ErrorCode);
    }

    [Fact]
    public void RateLimit_DeniedCallsDoNotConsumeGlobalQuota()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxCallsPerSecond = 4 };

        // conn-a exhausts its per-connection cap (2) with its third call denied.
        using var a1 = h.Gate.Evaluate(Request(connectionId: "conn-a"));
        using var a2 = h.Gate.Evaluate(Request(connectionId: "conn-a"));
        using var a3 = h.Gate.Evaluate(Request(connectionId: "conn-a"));

        // conn-b must still get the untouched global allowance: only two global calls were admitted.
        using var b1 = h.Gate.Evaluate(Request(connectionId: "conn-b"));
        using var b2 = h.Gate.Evaluate(Request(connectionId: "conn-b"));

        // The global cap (4) is now genuinely reached.
        using var c1 = h.Gate.Evaluate(Request(connectionId: "conn-c"));

        Assert.True(a1.Allowed);
        Assert.True(a2.Allowed);
        Assert.False(a3.Allowed);
        Assert.Equal(McpErrorCodes.RateLimited, a3.ErrorCode);
        Assert.True(b1.Allowed);
        Assert.True(b2.Allowed);
        Assert.False(c1.Allowed);
        Assert.Equal(McpErrorCodes.RateLimited, c1.ErrorCode);
    }

    [Fact]
    public void RateLimit_SlidingWindowResetsAfterOneSecond()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxCallsPerSecond = 1 };

        using var first = h.Gate.Evaluate(Request());
        using var limited = h.Gate.Evaluate(Request());
        h.Time.Advance(TimeSpan.FromMilliseconds(1_100));
        using var afterReset = h.Gate.Evaluate(Request());

        Assert.True(first.Allowed);
        Assert.False(limited.Allowed);
        Assert.True(afterReset.Allowed);
    }

    [Fact]
    public void CreateTab_UnderPerTabScope_IsDenied()
    {
        var h = new Harness();

        using var decision = h.Gate.Evaluate(Request(capability: McpCapability.HardwareControl, isCreateTab: true));

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, decision.ErrorCode);
    }

    [Fact]
    public void CreateTab_UnderAllPorts_IsAllowed()
    {
        var h = new Harness();
        h.Runtime.Profile = h.Runtime.Profile with { EffectiveScope = McpAccessScope.AllPorts };

        using var decision = h.Gate.Evaluate(Request(capability: McpCapability.HardwareControl, isCreateTab: true));

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void UnknownTab_ReturnsTabNotFound()
    {
        var h = new Harness();

        using var decision = h.Gate.Evaluate(Request(tabId: Guid.NewGuid()));

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.TabNotFound, decision.ErrorCode);
    }

    [Fact]
    public void BusMonitorTab_DeniesWriteAndHardwareControl_ButAllowsReadAndCapture()
    {
        var h = new Harness();
        var tab = AddBusMonitor(h);

        using var write = h.Gate.Evaluate(Request(McpCapability.Write, tab.TabId));
        using var hardware = h.Gate.Evaluate(Request(McpCapability.HardwareControl, tab.TabId));
        using var read = h.Gate.Evaluate(Request(McpCapability.Read, tab.TabId));
        using var capture = h.Gate.Evaluate(Request(McpCapability.Capture, tab.TabId));

        Assert.Equal(McpErrorCodes.BusMonitorReadOnly, write.ErrorCode);
        Assert.Equal(McpErrorCodes.BusMonitorReadOnly, hardware.ErrorCode);
        Assert.True(read.Allowed);
        Assert.True(capture.Allowed);
    }

    [Fact]
    public void PerTabScope_UnauthorizedTab_IsDenied()
    {
        var h = new Harness();
        var tab = AddSerialTab(h, isMcpEnabled: false);

        using var decision = h.Gate.Evaluate(Request(tabId: tab.TabId));

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, decision.ErrorCode);
    }

    [Fact]
    public void AllPortsScope_AllowsUnauthorizedTab()
    {
        var h = new Harness();
        h.Runtime.Profile = h.Runtime.Profile with { EffectiveScope = McpAccessScope.AllPorts };
        var tab = AddSerialTab(h, isMcpEnabled: false);

        using var decision = h.Gate.Evaluate(Request(tabId: tab.TabId));

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void DeviceBoundGrant_Mismatch_IsDenied()
    {
        var h = new Harness();
        var tab = AddSerialTab(h, fingerprint: "vid:05e3|pid:0610|sn:AAA");

        using var decision = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            tabId: tab.TabId,
            isConnectionOperation: true,
            requestedPort: "COM7",
            expectedFingerprint: "vid:05e3|pid:0610|sn:BBB"));

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, decision.ErrorCode);
    }

    [Fact]
    public void DeviceBoundGrant_Match_IsAllowed()
    {
        var h = new Harness();
        const string fingerprint = "vid:05e3|pid:0610|sn:AAA";
        var tab = AddSerialTab(h, fingerprint: fingerprint);

        using var decision = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            tabId: tab.TabId,
            isConnectionOperation: true,
            requestedPort: "COM5",
            expectedFingerprint: fingerprint));

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void PinnedPort_Mismatch_IsDenied()
    {
        var h = new Harness();
        h.Runtime.Profile = h.Runtime.Profile with { PinnedPortSpec = "COM5" };
        var tab = AddSerialTab(h, fingerprint: "fp");

        using var decision = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            tabId: tab.TabId,
            isConnectionOperation: true,
            requestedPort: "COM7"));

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, decision.ErrorCode);
    }

    [Fact]
    public void PinnedPort_ByFingerprint_IsAllowed()
    {
        var h = new Harness();
        h.Runtime.Profile = h.Runtime.Profile with { PinnedPortSpec = "fp-123" };
        var tab = AddSerialTab(h, fingerprint: "fp-123");

        using var decision = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            tabId: tab.TabId,
            isConnectionOperation: true,
            requestedPort: "fp-123",
            expectedFingerprint: "fp-123"));

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void PinnedPort_ExistingTabConnectionOperationWithoutRequestedPort_IsAllowed()
    {
        var h = new Harness();
        h.Runtime.Profile = h.Runtime.Profile with
        {
            EffectiveScope = McpAccessScope.AllPorts,
            PinnedPortSpec = "COM5",
        };
        var tab = AddSerialTab(h, fingerprint: "COM5");

        // close / release_for_flash / reconnect legitimately omit port_name.
        using var close = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            tabId: tab.TabId,
            isConnectionOperation: true));
        using var release = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            tabId: tab.TabId,
            isConnectionOperation: true));
        using var reconnect = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            tabId: tab.TabId,
            isConnectionOperation: true));

        Assert.True(close.Allowed);
        Assert.True(release.Allowed);
        Assert.True(reconnect.Allowed);
    }

    [Fact]
    public void PinnedPort_CreateTab_IsDenied()
    {
        var h = new Harness();
        h.Runtime.Profile = h.Runtime.Profile with
        {
            EffectiveScope = McpAccessScope.AllPorts,
            PinnedPortSpec = "COM5",
        };

        using var decision = h.Gate.Evaluate(Request(
            capability: McpCapability.HardwareControl,
            isCreateTab: true));

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, decision.ErrorCode);
    }

    [Theory]
    [InlineData(null, "COM1", null, true)]
    [InlineData("COM5", "COM5", null, true)]
    [InlineData("com5", "COM5", null, true)]
    [InlineData("fp-x", "COM5", "fp-x", true)]
    [InlineData("COM5", "COM6", null, false)]
    [InlineData("COM5", null, "fp-x", false)]
    [InlineData("COM5", null, null, false)]
    public void IsPortAllowedByPin_MatchesPortNameOrFingerprint(
        string? pinned,
        string? portName,
        string? fingerprint,
        bool expected) =>
        Assert.Equal(expected, McpPolicyGate.IsPortAllowedByPin(pinned, portName, fingerprint));

    [Fact]
    public void DisabledCapabilityTiers_ReturnTheMatchingErrorCode()
    {
        var h = new Harness();
        h.Runtime.Profile = new McpPolicyProfile(
            BypassMasterSettingsSwitch: false,
            EffectiveScope: McpAccessScope.PerTab,
            AllowRead: false,
            AllowWrite: false,
            AllowHardwareControl: false,
            AllowCapture: false);

        using var read = h.Gate.Evaluate(Request(McpCapability.Read));
        using var write = h.Gate.Evaluate(Request(McpCapability.Write));
        using var hardware = h.Gate.Evaluate(Request(McpCapability.HardwareControl));
        using var capture = h.Gate.Evaluate(Request(McpCapability.Capture));

        Assert.Equal(McpErrorCodes.ReadDisabled, read.ErrorCode);
        Assert.Equal(McpErrorCodes.WriteDisabled, write.ErrorCode);
        Assert.Equal(McpErrorCodes.HwControlDisabled, hardware.ErrorCode);
        Assert.Equal(McpErrorCodes.CaptureDisabled, capture.ErrorCode);
    }

    [Fact]
    public void SerialLogNote_UsesTheWriteTier()
    {
        var h = new Harness();
        h.Runtime.Profile = h.Runtime.Profile with { AllowRead = true, AllowWrite = false };

        using var decision = h.Gate.Evaluate(
            Request(McpCapability.Write) with { OperationName = "serial_log(note)" });

        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.WriteDisabled, decision.ErrorCode);
    }

    [Fact]
    public void WaitSlots_GlobalLimit_ExhaustsAndLeaseReleaseRestoresCapacity()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxConcurrentWaits = 2 };

        var first = h.Gate.Evaluate(Request(connectionId: "conn-a", isBlockingWait: true));
        var second = h.Gate.Evaluate(Request(connectionId: "conn-b", isBlockingWait: true));
        using var third = h.Gate.Evaluate(Request(connectionId: "conn-c", isBlockingWait: true));

        Assert.True(first.Allowed);
        Assert.True(second.Allowed);
        Assert.False(third.Allowed);
        Assert.Equal(McpErrorCodes.WaitLimitExceeded, third.ErrorCode);

        first.Dispose();
        second.Dispose();

        var afterRelease = h.Gate.Evaluate(Request(connectionId: "conn-c", isBlockingWait: true));
        Assert.True(afterRelease.Allowed);
        afterRelease.Dispose();
        Assert.Equal(0, h.Gate.ActiveWaitCount);
    }

    [Fact]
    public void WaitSlots_PerConnectionLimit_IsCeilingOfHalfGlobal()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxConcurrentWaits = 4 };

        var first = h.Gate.Evaluate(Request(connectionId: "conn-a", isBlockingWait: true));
        var second = h.Gate.Evaluate(Request(connectionId: "conn-a", isBlockingWait: true));
        using var third = h.Gate.Evaluate(Request(connectionId: "conn-a", isBlockingWait: true));

        Assert.True(first.Allowed);
        Assert.True(second.Allowed);
        Assert.False(third.Allowed);
        Assert.Equal(McpErrorCodes.WaitLimitExceeded, third.ErrorCode);
        Assert.Equal(2, h.Gate.GetConnectionWaitCount("conn-a"));

        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public void WaitSlots_PerTabLimit_IsEnforced()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with
        {
            MaxConcurrentWaits = 4,
            MaxConcurrentWaitsPerTab = 1,
        };
        var tab = AddSerialTab(h);

        var first = h.Gate.Evaluate(Request(tabId: tab.TabId, connectionId: "conn-a", isBlockingWait: true));
        using var second = h.Gate.Evaluate(Request(tabId: tab.TabId, connectionId: "conn-b", isBlockingWait: true));

        Assert.True(first.Allowed);
        Assert.False(second.Allowed);
        Assert.Equal(McpErrorCodes.WaitLimitExceeded, second.ErrorCode);

        first.Dispose();
        Assert.Equal(0, h.Gate.GetTabWaitCount(tab.TabId));
    }

    [Fact]
    public void WaitLease_DisposeIsIdempotent()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxConcurrentWaits = 4 };
        var decision = h.Gate.Evaluate(Request(isBlockingWait: true));
        Assert.True(decision.Allowed);

        decision.Dispose();
        decision.Dispose();

        Assert.Equal(0, h.Gate.ActiveWaitCount);
    }

    [Fact]
    public void NonBlockingCall_DoesNotConsumeWaitSlots()
    {
        var h = new Harness();
        h.Runtime.CurrentSettings = h.Runtime.CurrentSettings with { MaxConcurrentWaits = 1 };

        using var first = h.Gate.Evaluate(Request(isBlockingWait: false));
        using var second = h.Gate.Evaluate(Request(isBlockingWait: false));

        Assert.True(first.Allowed);
        Assert.True(second.Allowed);
        Assert.Equal(0, h.Gate.ActiveWaitCount);
    }

    private static McpTabAuthorizationSnapshot AddSerialTab(
        Harness harness,
        bool isMcpEnabled = true,
        string? fingerprint = "fp-1")
    {
        var tab = new McpTabAuthorizationSnapshot(
            Guid.NewGuid(),
            McpTabKind.SerialSession,
            "COM5",
            isMcpEnabled,
            fingerprint);
        harness.Auth.Add(tab);
        return tab;
    }

    private static McpTabAuthorizationSnapshot AddBusMonitor(Harness harness)
    {
        var tab = new McpTabAuthorizationSnapshot(
            Guid.NewGuid(),
            McpTabKind.BusMonitor,
            "Bus Monitor",
            IsMcpEnabled: true,
            DeviceFingerprint: null);
        harness.Auth.Add(tab);
        return tab;
    }

    private static McpPolicyRequest Request(
        McpCapability capability = McpCapability.Read,
        Guid? tabId = null,
        string connectionId = "conn-1",
        bool isCreateTab = false,
        bool isBlockingWait = false,
        bool isConnectionOperation = false,
        string? requestedPort = null,
        string? expectedFingerprint = null) =>
        new(
            OperationName: "serial_test",
            Capability: capability,
            Transport: McpTransportKind.NamedPipe,
            ConnectionId: connectionId,
            ClientProcessId: 4242,
            TabId: tabId,
            IsCreateTab: isCreateTab,
            IsBlockingWait: isBlockingWait,
            IsConnectionOperation: isConnectionOperation,
            RequestedPortOrFingerprint: requestedPort,
            ExpectedDeviceFingerprint: expectedFingerprint);

    private sealed class Harness
    {
        public Harness()
        {
            Runtime.CurrentSettings = McpSettings.Default with
            {
                IsEnabled = true,
                AllowWrite = true,
                AllowHardwareControl = true,
                AllowCapture = true,
            };
            Runtime.Profile = new McpPolicyProfile(
                BypassMasterSettingsSwitch: false,
                EffectiveScope: McpAccessScope.PerTab,
                AllowRead: true,
                AllowWrite: true,
                AllowHardwareControl: true,
                AllowCapture: true);
            Gate = new McpPolicyGate(Auth, Runtime, Audit, Time);
        }

        public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero));

        public FakeAuthorizationContext Auth { get; } = new();

        public FakeRuntimeState Runtime { get; } = new();

        public McpAuditLog Audit { get; } = new();

        public McpPolicyGate Gate { get; }
    }
}
