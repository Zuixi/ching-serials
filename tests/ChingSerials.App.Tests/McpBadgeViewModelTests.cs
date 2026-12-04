using ChingSerials.App.Blocks.BusMonitorBar;
using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.Messaging;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// Issue #8 toolbar MCP toggle affordance and state machine: the per-tab toggle disables cleanly
/// with a helpful tooltip when no port (or bus pair) is selected, toggles cleanly with
/// state-specific tooltips, and allows revoking an existing grant even after the port unplugs.
/// </summary>
public sealed class McpBadgeViewModelTests
{
    [Fact]
    public async Task ConnectionBar_McpBadge_TracksPortSelectionAuthorizationAndScope()
    {
        await using var env = new TestEnvironment();
        env.Discovery.SetPorts();
        await using var workspace = env.CreateSerialWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = CreateHostManager(env, hub);
        await hostManager.StartAsync();

        using var vm = new ConnectionBarViewModel(
            workspace,
            env.Discovery,
            env.Leases,
            env.ProfileStore,
            env.SettingsStore,
            CreateSettingsWindowService(),
            env.Localization,
            new WinUiDispatcher(),
            env.Messenger,
            env.McpSettings,
            hostManager);

        // Master switch off: both PerTab and AllPorts indicators stay hidden.
        Assert.False(vm.IsMcpPerTabBadgeVisible);
        Assert.False(vm.IsMcpAllBadgeVisible);

        // Enable MCP (PerTab) with no port selected: visible, disabled, explains why.
        await env.McpSettings.UpdateAsync(s => s with { IsEnabled = true, Scope = McpAccessScope.PerTab });
        Assert.True(vm.IsMcpPerTabBadgeVisible);
        Assert.False(vm.IsMcpAllBadgeVisible);
        Assert.False(vm.IsMcpAuthorized);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_NoPortTooltip", vm.McpBadgeTooltip);

        // A port arrives and auto-selects: toggle becomes interactive with the off-state tooltip.
        env.Discovery.SetPorts(env.DemoPort);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);
        Assert.False(vm.IsMcpAuthorized);
        Assert.Equal("McpBadge_PerTabTooltip", vm.McpBadgeTooltip);

        // Toggle on: authorizes tab bound to the port fingerprint and switches tooltip + green LED.
        vm.ToggleMcpBadgeCommand.Execute(null);
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);
        Assert.True(vm.IsMcpPerTabLedActive);
        Assert.False(vm.IsMcpPerTabLedPaused);
        Assert.False(vm.IsMcpPerTabLedInactive);
        Assert.Equal(env.DemoPort.Identity.Fingerprint, workspace.AuthorizedDeviceFingerprint);
        Assert.Equal("McpBadge_PerTabAuthorizedTooltip", vm.McpBadgeTooltip);

        // Emergency pause shifts the active LED to paused (caution) and explains pause in tooltip.
        await hostManager.TriggerEmergencyPauseAsync();
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpPaused);
        Assert.False(vm.IsMcpPerTabLedActive);
        Assert.True(vm.IsMcpPerTabLedPaused);
        Assert.Equal("McpBadge_PerTabPausedTooltip", vm.McpBadgeTooltip);

        // Switching to AllPorts while paused shows the paused AllPorts LED & tooltip.
        await env.McpSettings.UpdateAsync(s => s with { Scope = McpAccessScope.AllPorts });
        Assert.False(vm.IsMcpPerTabBadgeVisible);
        Assert.True(vm.IsMcpAllBadgeVisible);
        Assert.False(vm.IsMcpAllLedActive);
        Assert.True(vm.IsMcpAllLedPaused);
        Assert.Equal("McpBadge_AllPortsPausedTooltip", vm.McpBadgeTooltip);

        // Resuming restores the active AllPorts LED & tooltip, then back to PerTab.
        await hostManager.ResumeAsync();
        Assert.False(vm.IsMcpPaused);
        Assert.True(vm.IsMcpAllLedActive);
        Assert.False(vm.IsMcpAllLedPaused);
        Assert.Equal("McpBadge_AllPortsTooltip", vm.McpBadgeTooltip);

        await env.McpSettings.UpdateAsync(s => s with { Scope = McpAccessScope.PerTab });
        Assert.True(vm.IsMcpPerTabLedActive);

        // Port unplugs while authorized: user can still click to revoke.
        env.Discovery.SetPorts();
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);

        vm.ToggleMcpBadgeCommand.Execute(null);
        Assert.False(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpPerTabLedInactive);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_NoPortTooltip", vm.McpBadgeTooltip);
    }

    [Fact]
    public async Task BusMonitorBar_McpBadge_RequiresTwoDistinctPorts_AndUpdatesTooltip()
    {
        await using var env = new TestEnvironment();
        var portA = CreateBusPort(env, "COM21", "usb:bus-a");
        var portB = CreateBusPort(env, "COM22", "usb:bus-b");
        env.Discovery.SetPorts(portA);
        await using var workspace = env.CreateBusMonitorWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = CreateHostManager(env, hub);
        await hostManager.StartAsync();

        using var vm = new BusMonitorBarViewModel(
            workspace,
            env.Discovery,
            env.Leases,
            CreateSettingsWindowService(),
            env.Localization,
            new WinUiDispatcher(),
            env.Messenger,
            env.McpSettings,
            hostManager);

        // Single port only: Channel B has no distinct port, so per-tab grant is disabled with guidance.
        await env.McpSettings.UpdateAsync(s => s with { IsEnabled = true, Scope = McpAccessScope.PerTab });
        Assert.True(vm.IsMcpPerTabBadgeVisible);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_BusNoPortsTooltip", vm.McpBadgeTooltip);

        // Second port arrives: both channels select distinct ports and badge enables.
        env.Discovery.SetPorts(portA, portB);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);
        Assert.False(vm.IsMcpAuthorized);
        Assert.Equal("McpBadge_BusPerTabTooltip", vm.McpBadgeTooltip);

        // Picking the same port on both channels triggers conflict and disables badge.
        vm.SelectedPortBItem = vm.PortBOptions.First(o => o.Descriptor.PortName == portA.PortName);
        Assert.True(vm.HasPortConflict);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_BusNoPortsTooltip", vm.McpBadgeTooltip);

        // Restore distinct port B and toggle on.
        vm.SelectedPortBItem = vm.PortBOptions.First(o => o.Descriptor.PortName == portB.PortName);
        Assert.False(vm.HasPortConflict);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);

        vm.ToggleMcpBadgeCommand.Execute(null);
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpPerTabLedActive);
        Assert.Equal("usb:bus-a|usb:bus-b", workspace.AuthorizedDeviceFingerprint);
        Assert.Equal("McpBadge_BusPerTabAuthorizedTooltip", vm.McpBadgeTooltip);

        await hostManager.TriggerEmergencyPauseAsync();
        Assert.True(vm.IsMcpPerTabLedPaused);
        Assert.False(vm.IsMcpPerTabLedActive);
        Assert.Equal("McpBadge_BusPerTabPausedTooltip", vm.McpBadgeTooltip);
    }

    [Fact]
    public async Task AiMcpSettingsViewModel_ToggleTokenRevealCommand_TogglesMasking()
    {
        await using var env = new TestEnvironment();
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = CreateHostManager(env, hub);
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new StubTabShellCoordinator());

        Assert.False(vm.IsTokenRevealed);
        vm.ToggleTokenRevealCommand.Execute(null);
        Assert.True(vm.IsTokenRevealed);
        vm.ToggleTokenRevealCommand.Execute(null);
        Assert.False(vm.IsTokenRevealed);
    }

    private static McpHostManager CreateHostManager(TestEnvironment env, McpResourceSubscriptionHub hub) =>
        new(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => throw new InvalidOperationException("HTTP host should not be created"));

    private static PortDescriptor CreateBusPort(TestEnvironment env, string portName, string fingerprint) =>
        env.DemoPort with
        {
            PortName = portName,
            DisplayName = portName,
            DeviceInstanceId = $@"DEMO\BUS\{portName}",
            Identity = env.DemoPort.Identity with
            {
                Fingerprint = fingerprint,
                SerialNumber = portName,
            },
        };

    private static SettingsWindowService CreateSettingsWindowService() =>
        new(new EmptyServiceProvider());

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class StubTabShellCoordinator : ITabShellCoordinator
    {
        public IReadOnlyList<ITabWorkspaceBase> OpenTabs => [];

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
