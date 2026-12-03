using System.IO.Pipes;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpPipeElectionTests
{
    [Fact]
    public async Task TwoHosts_OneBecomesPrimaryAndOneSecondary()
    {
        var pipeName = CreatePipeName();
        await using var primary = CreateHost(pipeName);
        await using var secondary = CreateHost(pipeName);

        await primary.StartAsync();
        await primary.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await secondary.StartAsync();

        await WaitUntilAsync(
            () => secondary.Role == McpPipeHostRole.Secondary,
            TimeSpan.FromSeconds(5));

        Assert.Equal(McpPipeHostRole.Primary, primary.Role);
        Assert.Equal(McpPipeHostRole.Secondary, secondary.Role);
    }

    [Fact]
    public async Task WhenPrimaryExits_SecondaryPromotesAndServesClients()
    {
        var pipeName = CreatePipeName();
        var primary = CreateHost(pipeName);
        await using var secondary = CreateHost(pipeName);

        await primary.StartAsync();
        await primary.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await secondary.StartAsync();

        await WaitUntilAsync(
            () => secondary.Role == McpPipeHostRole.Secondary,
            TimeSpan.FromSeconds(5));

        await primary.DisposeAsync();

        await WaitUntilAsync(
            () => secondary.Role == McpPipeHostRole.Primary,
            TimeSpan.FromSeconds(5));
        await secondary.WaitUntilListeningAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await using var client = await PipeJsonClient.ConnectAsync(pipeName);
        var response = await client.InitializeAsync();

        Assert.Equal(McpPipeHostRole.Primary, secondary.Role);
        Assert.True(response.ContainsKey("result"));
    }

    [Fact]
    public async Task ForeignOwnerPipe_YieldsSquattedRoleAndNeverHosts()
    {
        var pipeName = CreatePipeName();

        // Hold the pipe name so the host's FirstPipeInstance creation fails.
        await using var squatter = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var electionOptions = new McpPipeElectionOptions
        {
            RetryInterval = TimeSpan.FromMilliseconds(50),
            DisableJitter = true,
            ProbeAsync = static (_, _) => Task.FromResult(McpPipeProbeResult.ForeignOwner),
        };

        await using var host = CreateHost(pipeName, electionOptions);
        await host.StartAsync();

        await WaitUntilAsync(
            () => host.Role == McpPipeHostRole.PipeConflictSquatted,
            TimeSpan.FromSeconds(5));

        Assert.Equal(McpPipeHostRole.PipeConflictSquatted, host.Role);
        Assert.Empty(host.ActiveConnections);
    }

    private static McpPipeHost CreateHost(string pipeName, McpPipeElectionOptions? electionOptions = null) =>
        new(
            pipeName,
            _ => new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "election-test", Version = "1.0" },
                Capabilities = new ServerCapabilities(),
            },
            electionOptions: electionOptions ?? new McpPipeElectionOptions
            {
                RetryInterval = TimeSpan.FromMilliseconds(100),
                DisableJitter = true,
            });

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
