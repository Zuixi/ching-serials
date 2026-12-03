using System.Diagnostics;
using System.IO.Pipes;
using ChingSerials.App.Mcp;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// M11.4 host-manager zero side effects while MCP is disabled (Spec 12 Z2/Z9): starting the manager
/// only watches <c>mcp.json</c>, never constructs the HTTP host, and never creates the Named Pipe.
/// </summary>
public sealed class McpHostManagerTests
{
    [Fact]
    public async Task StartWhileDisabled_DoesNotConstructHttpOrCreateThePipe()
    {
        await using var env = new TestEnvironment();
        var factoryInvoked = false;
        using var hub = new McpResourceSubscriptionHub();
        await using var manager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () =>
            {
                factoryInvoked = true;
                return new NoopHttpHost();
            });

        await manager.StartAsync();

        Assert.False(factoryInvoked);
        Assert.False(manager.Status.IsEnabled);
        Assert.Equal("disabled", manager.Status.HostRole);
        Assert.Equal(McpPipeHostRole.Stopped, manager.Status.PipeRole);
        Assert.False(manager.Status.HttpRunning);
        Assert.Null(manager.Status.HttpPort);
        Assert.Null(manager.Status.LastError);

        var pipeName = McpPipeName.ComputePipeName(
            Process.GetCurrentProcess().SessionId,
            env.Paths.IsPortableMode,
            env.Paths.DataDirectory);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Assert.ThrowsAsync<TimeoutException>(
            () => client.ConnectAsync(150));
    }

    [Fact]
    public async Task StatusChanged_IsRaisedWhenTheManagerStarts()
    {
        await using var env = new TestEnvironment();
        using var hub = new McpResourceSubscriptionHub();
        await using var manager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => new NoopHttpHost());
        var changes = 0;
        manager.StatusChanged += (_, _) => changes++;

        await manager.StartAsync();

        Assert.True(changes > 0);
    }

    private sealed class NoopHttpHost : IMcpHttpHost
    {
        public bool IsRunning => false;

        public int? BoundPort => null;

        public string? LastError => null;

        public Task StartAsync(int port, string bearerToken, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
