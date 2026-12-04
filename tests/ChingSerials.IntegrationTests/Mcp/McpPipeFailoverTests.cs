using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 4: pipe election and relay failover. Two GUI hosts race for the same session pipe;
/// when the primary dies the secondary promotes, and the stdio relay converts the in-flight call into
/// <c>GUI_UNAVAILABLE</c> before reconnecting (and re-playing <c>initialize</c>) on the next call.
/// </summary>
public sealed class McpPipeFailoverTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task TwoPipeHosts_ElectPrimary_ThenTheSecondaryPromotesAfterThePrimaryStops()
    {
        var pipeName = NewPipeName();
        var election = FastElectionOptions();

        await using var host1 = CreateHost(pipeName, election, new FakePipeAgentService());
        await using var host2 = CreateHost(pipeName, election, new FakePipeAgentService());

        await host1.StartAsync();
        await host1.WaitUntilListeningAsync().WaitAsync(_timeout);
        Assert.Equal(McpPipeHostRole.Primary, host1.Role);

        await host2.StartAsync();
        await WaitHelpers.UntilAsync(() => host2.Role == McpPipeHostRole.Secondary, 10_000);

        await host1.StopAsync();
        await WaitHelpers.UntilAsync(() => host2.Role == McpPipeHostRole.Primary, 10_000);
    }

    [Fact]
    public async Task Relay_PendingCallGetsGuiUnavailable_WhenThePrimaryExits_AndReconnectsToThePromotedHost()
    {
        var pipeName = NewPipeName();
        var election = FastElectionOptions();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hanging = new FakePipeAgentService
        {
            DiscoverHandler = async ct =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return AgentResult<McpDiscoverResult>.Ok(FakePipeAgentService.DefaultDiscover);
            },
        };
        var healthy = new FakePipeAgentService();

        await using var host1 = CreateHost(pipeName, election, hanging);
        await using var host2 = CreateHost(pipeName, election, healthy);

        await host1.StartAsync();
        await host1.WaitUntilListeningAsync().WaitAsync(_timeout);

        var connector = new NamedPipeUpstreamConnector(pipeName, timeoutMs: 2_000);
        await using var relay = InMemoryRelayClient.Create(McpCatalog.Default, connector);

        // Legacy handshake is answered locally by the relay.
        await relay.Client.SendAsync(InitializeRequest(1, "2025-11-25"));
        var initialize = await relay.Client.ReadResponseAsync(1);
        Assert.Equal("2025-11-25", initialize["result"]!["protocolVersion"]!.GetValue<string>());
        await relay.Client.SendAsync(
            new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });

        await host2.StartAsync();
        await WaitHelpers.UntilAsync(() => host2.Role == McpPipeHostRole.Secondary, 10_000);

        // This call is forwarded to host1 and its handler blocks forever.
        await relay.Client.SendAsync(ToolCallRequest(id: 2, "serial_discover"));
        await started.Task.WaitAsync(_timeout);

        // Primary exit: the relay must answer the pending call with GUI_UNAVAILABLE instead of hanging.
        await host1.StopAsync();

        var pending = await relay.Client.ReadResponseAsync(2, timeoutMs: 15_000);
        Assert.True(pending["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            McpErrorCodes.GuiUnavailable,
            pending["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());

        // The secondary is now primary; the next call reconnects, replays initialize and succeeds.
        await WaitHelpers.UntilAsync(() => host2.Role == McpPipeHostRole.Primary, 10_000);

        await relay.Client.SendAsync(ToolCallRequest(id: 3, "serial_discover"));
        var response = await relay.Client.ReadResponseAsync(3, timeoutMs: 15_000);

        Assert.Equal(
            "primary",
            response["result"]!["structuredContent"]!["host_role"]!.GetValue<string>());
        Assert.True(connector.ConnectCount >= 2);
    }

    private static McpPipeHost CreateHost(
        string pipeName,
        McpPipeElectionOptions election,
        FakePipeAgentService service) =>
        new(
            pipeName,
            _ => McpServerOptionsFactory.Create(service),
            electionOptions: election);

    private static McpPipeElectionOptions FastElectionOptions() =>
        new()
        {
            RetryInterval = TimeSpan.FromMilliseconds(50),
            ProbeTimeout = TimeSpan.FromMilliseconds(250),
            DisableJitter = true,
        };

    private static string NewPipeName() =>
        McpPipeName.PipePrefix + "itest-" + Guid.NewGuid().ToString("N");

    private static JsonObject InitializeRequest(long id, string protocolVersion) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = protocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "integration-tests", ["version"] = "1.0" },
            },
        };

    private static JsonObject ToolCallRequest(long id, string name) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = new JsonObject(),
            },
        };
}
