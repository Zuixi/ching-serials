using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.Messaging;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// Spec 12 §3.2/§6.2: <c>serial_discover</c> must report tabs as authorized whenever the global
/// scope already grants them, rather than surfacing a stale per-tab badge.
/// </summary>
public sealed class GuiSerialAgentServiceDiscoverTests
{
    [Fact]
    public async Task Discover_ReportsTabsAuthorized_WhenScopeIsAllPorts()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        await using var service = new GuiSerialAgentService(
            new SingleTabCoordinator(workspace),
            env.Discovery,
            env.Leases,
            env.McpSettings,
            env.Paths,
            new McpAuditLog(),
            env.Coordinator,
            new FrameReadQueryEngine(),
            env.Checksums,
            new EmptySequenceStore(),
            new WinUiDispatcher(),
            hub,
            new McpHostRoleProvider());

        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            Scope = McpAccessScope.AllPorts,
        });

        var allPorts = await service.DiscoverAsync(Context("conn-all-ports"));

        Assert.True(allPorts.Success, allPorts.Message);
        Assert.True(Assert.Single(allPorts.Value!.Tabs).McpAuthorized);

        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            Scope = McpAccessScope.PerTab,
        });

        var perTab = await service.DiscoverAsync(Context("conn-per-tab"));

        Assert.True(perTab.Success, perTab.Message);
        Assert.False(Assert.Single(perTab.Value!.Tabs).McpAuthorized);
    }

    [Fact]
    public async Task Discover_PerTab_ReportsUnauthorized_WhenTheLiveDeviceDiffersFromTheGrant()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        await using var service = CreateService(env, workspace, hub);

        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            Scope = McpAccessScope.PerTab,
        });

        workspace.SelectedPort = env.DemoPort with
        {
            Identity = env.DemoPort.Identity with
            {
                Fingerprint = "other:device:v1",
                SerialNumber = "OTHER",
            },
        };

        workspace.SetMcpAuthorized(true, "granted:device:v1");
        var mismatch = await service.DiscoverAsync(Context("conn-mismatch"));
        Assert.True(mismatch.Success, mismatch.Message);
        Assert.False(Assert.Single(mismatch.Value!.Tabs).McpAuthorized);

        workspace.SetMcpAuthorized(true, "other:device:v1");
        var matching = await service.DiscoverAsync(Context("conn-match"));
        Assert.True(matching.Success, matching.Message);
        Assert.True(Assert.Single(matching.Value!.Tabs).McpAuthorized);
    }

    [Fact]
    public async Task Discover_PerTab_Bus_ReportsUnauthorized_WhenTheLivePairDiffersFromTheGrant()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        await using var service = CreateService(env, workspace, hub);

        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            Scope = McpAccessScope.PerTab,
        });

        workspace.SelectedPortA = CreateDescriptor(env, "DEMO-BUS-A", "bus:a:v1");
        workspace.SelectedPortB = CreateDescriptor(env, "DEMO-BUS-B", "bus:b:v1");

        workspace.SetMcpAuthorized(true, "bus:a:v1|bus:other:v1");
        var mismatch = await service.DiscoverAsync(Context("conn-bus-mismatch"));
        Assert.True(mismatch.Success, mismatch.Message);
        Assert.False(Assert.Single(mismatch.Value!.Tabs).McpAuthorized);

        workspace.SetMcpAuthorized(true, "bus:a:v1|bus:b:v1");
        var matching = await service.DiscoverAsync(Context("conn-bus-match"));
        Assert.True(matching.Success, matching.Message);
        Assert.True(Assert.Single(matching.Value!.Tabs).McpAuthorized);
    }

    private static GuiSerialAgentService CreateService(
        TestEnvironment env,
        ITabWorkspaceBase tab,
        McpResourceSubscriptionHub hub) =>
        new(
            new SingleTabCoordinator(tab),
            env.Discovery,
            env.Leases,
            env.McpSettings,
            env.Paths,
            new McpAuditLog(),
            env.Coordinator,
            new FrameReadQueryEngine(),
            env.Checksums,
            new EmptySequenceStore(),
            new WinUiDispatcher(),
            hub,
            new McpHostRoleProvider());

    private static PortDescriptor CreateDescriptor(
        TestEnvironment env,
        string portName,
        string fingerprint) =>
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

    private static McpRequestContext Context(string connectionId) =>
        new(McpTransportKind.NamedPipe, connectionId);

    private sealed class SingleTabCoordinator(ITabWorkspaceBase tab) : ITabShellCoordinator
    {
        public IReadOnlyList<ITabWorkspaceBase> OpenTabs => new[] { tab };

        public ITabWorkspaceBase? ActiveTab => tab;

        public ISessionWorkspace? ActiveSerialWorkspace => tab as ISessionWorkspace;

        public IMessenger? ActiveTabMessenger => null;

        public event EventHandler? ActiveTabChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? TabsChanged
        {
            add { }
            remove { }
        }

        public Guid CreateSerialTab(bool activate = true) => Guid.Empty;

        public Guid CreateBusMonitorTab(bool activate = true) => Guid.Empty;

        public bool ActivateTab(Guid tabId) => false;

        public Task<bool> RequestCloseTabAsync(Guid tabId) => Task.FromResult(false);
    }

    private sealed class EmptySequenceStore : ISequenceDefinitionStore
    {
        public IReadOnlyList<SequenceDefinition> GetAll() => Array.Empty<SequenceDefinition>();

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task UpsertAsync(SequenceDefinition sequence, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task DeleteAsync(string sequenceId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default) =>
            Task.CompletedTask;

        public SequenceDefinition CreateFromQuickCommandGroup(
            QuickCommandGroup group,
            IReadOnlyList<QuickCommand> commands) => throw new NotSupportedException();

        public Task<int> ImportAsync(
            string filePath,
            bool merge = true,
            CancellationToken ct = default) => Task.FromResult(0);

        public Task ExportAsync(
            string filePath,
            string? sequenceId = null,
            CancellationToken ct = default) => Task.CompletedTask;
    }
}
