using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpPipeHostTests
{
    [Fact]
    public async Task EightConcurrentConnections_AreServedByIsolatedServerSessions()
    {
        var pipeName = CreatePipeName();
        await using var host = CreateHost(pipeName);
        await host.StartAsync();
        await host.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var clients = new List<PipeJsonClient>();
        try
        {
            var connectTasks = Enumerable.Range(0, 8)
                .Select(_ => PipeJsonClient.ConnectAsync(pipeName, timeoutMs: 10_000))
                .ToArray();
            clients.AddRange(await Task.WhenAll(connectTasks));

            var connectionIds = new List<string>();
            foreach (var client in clients)
            {
                var initialize = await client.InitializeAsync();
                Assert.True(initialize.ContainsKey("result"));

                var response = await client.CallToolAsync(2, "whoami");
                var text = response["result"]!["content"]![0]!["text"]!.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(text));
                connectionIds.Add(text);
            }

            // Every connection got its own per-connection McpServer instance.
            Assert.Equal(8, connectionIds.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(8, host.ActiveConnections.Count);
            Assert.All(host.ActiveConnections, connection =>
                Assert.Equal(Environment.ProcessId, connection.ClientProcessId));

            // The 9th concurrent connection is rejected as busy (max 8 instances).
            await Assert.ThrowsAsync<TimeoutException>(
                () => PipeJsonClient.ConnectAsync(pipeName, timeoutMs: 700));
        }
        finally
        {
            foreach (var client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task ClientProcessId_IsCapturedInConnectionContext()
    {
        var pipeName = CreatePipeName();
        await using var host = CreateHost(pipeName);
        await host.StartAsync();
        await host.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var accepted = new TaskCompletionSource<McpConnectionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ConnectionAccepted += (_, context) => accepted.TrySetResult(context);

        await using var client = await PipeJsonClient.ConnectAsync(pipeName);
        var context = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Environment.ProcessId, context.ClientProcessId);
        Assert.False(string.IsNullOrWhiteSpace(context.ConnectionId));
    }

    [Fact]
    public async Task IdleConnection_IsDisconnectedAfterTheIdleTimeout()
    {
        var pipeName = CreatePipeName();
        await using var host = CreateHost(pipeName, idleTimeout: TimeSpan.FromMilliseconds(400));
        await host.StartAsync();
        await host.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await using var client = await PipeJsonClient.ConnectAsync(pipeName);
        await client.InitializeAsync();

        var line = await client.ReadAsync(timeoutMs: 5_000);

        Assert.Null(line);
        await WaitUntilAsync(() => host.ActiveConnections.Count == 0, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ThrowingConnectionAcceptedSubscriber_DoesNotBreakTheAcceptLoop()
    {
        var pipeName = CreatePipeName();
        await using var host = CreateHost(pipeName);
        host.ConnectionAccepted += (_, _) => throw new InvalidOperationException("subscriber boom");

        await host.StartAsync();
        await host.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await using var client = await PipeJsonClient.ConnectAsync(pipeName);
        var initialize = await client.InitializeAsync();

        Assert.True(initialize.ContainsKey("result"));
    }

    [Fact]
    public async Task ThrowingRoleChangedSubscriber_DoesNotBreakTheAcceptLoop()
    {
        var pipeName = CreatePipeName();
        await using var host = CreateHost(pipeName);
        host.RoleChanged += (_, _) => throw new InvalidOperationException("role boom");

        await host.StartAsync();
        await host.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(McpPipeHostRole.Primary, host.Role);

        await using var client = await PipeJsonClient.ConnectAsync(pipeName);
        var initialize = await client.InitializeAsync();

        Assert.True(initialize.ContainsKey("result"));
    }

    [Fact]
    public async Task PipeHost_NeverLoadsAspNetCoreAssemblies()
    {
        var pipeName = CreatePipeName();
        await using (var host = CreateHost(pipeName))
        {
            await host.StartAsync();
            await host.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await using var client = await PipeJsonClient.ConnectAsync(pipeName);
            await client.InitializeAsync();
        }

        var aspNetCoreAssemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Select(static assembly => assembly.GetName().Name ?? string.Empty)
            .Where(static name => name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(aspNetCoreAssemblies);
    }

    private static McpPipeHost CreateHost(string pipeName, TimeSpan? idleTimeout = null) =>
        new(
            pipeName,
            context =>
            {
                var connectionId = context.ConnectionId;
                var tools = new McpServerPrimitiveCollection<McpServerTool>();
                tools.Add(
                    McpServerTool.Create(
                        (Func<string>)(() => connectionId),
                        new McpServerToolCreateOptions
                        {
                            Name = "whoami",
                            Description = "Returns the connection id of the serving session.",
                            ReadOnly = true,
                        }));

                return new McpServerOptions
                {
                    ServerInfo = new Implementation { Name = "test-host", Version = "1.0" },
                    Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
                    ToolCollection = tools,
                };
            },
            idleTimeout: idleTimeout);

    private static string CreatePipeName() =>
        "ChingSerials.Mcp.Tests." + Guid.NewGuid().ToString("N");

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not met before the timeout.");
            }

            await Task.Delay(25);
        }
    }
}
