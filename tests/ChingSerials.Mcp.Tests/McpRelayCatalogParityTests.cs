using System.Text.Json.Nodes;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using ModelContextProtocol.Server;
using Xunit;

namespace ChingSerials.Mcp.Tests;

/// <summary>
/// Drives the relay against a real <see cref="McpServerOptionsFactory"/> server instead of a scripted
/// upstream: the advertised catalog hash must match, so the relay keeps answering lists locally.
/// </summary>
public sealed class McpRelayCatalogParityTests
{
    [Fact]
    public async Task RealFactoryServer_KeepsRelayInLocalMode_AndLocalListsMatchLive()
    {
        await using var harness = RelayHarness.Create(
            McpCatalog.Default,
            static async connection =>
            {
                await using var server = McpServer.Create(
                    new StreamServerTransport(
                        connection.ServerInput,
                        connection.ServerOutput,
                        "relay-upstream",
                        loggerFactory: null),
                    McpServerOptionsFactory.Create(
                        new FakeSerialAgentService(),
                        new McpServerHostConfig { ConnectionId = "relay-upstream" }));

                await server.RunAsync();
            });

        await SendLegacyInitializeAsync(harness);

        await harness.SendRequestAsync(
            2,
            "tools/call",
            new JsonObject
            {
                ["name"] = "serial_discover",
                ["arguments"] = new JsonObject(),
            });

        var call = await harness.Client.ReadRequiredAsync();
        Assert.False(call["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "primary",
            call["result"]!["structuredContent"]!["host_role"]!.GetValue<string>());

        Assert.True(harness.Router.IsUpstreamConnected);
        Assert.False(harness.Router.IsProxyMode);

        await harness.SendRequestAsync(3, "tools/list");
        var localList = await harness.Client.ReadRequiredAsync();
        Assert.Null(localList["error"]);

        await using var live = await McpServerHarness.StartAsync();
        var liveList = await live.RequestAsync(2, "tools/list");

        Assert.Equal(
            McpCatalogHasher.Canonicalize(liveList["result"]!["tools"]!),
            McpCatalogHasher.Canonicalize(localList["result"]!["tools"]!));

        await harness.SendRequestAsync(4, "resources/list");
        var localResources = await harness.Client.ReadRequiredAsync();
        var liveResources = await live.RequestAsync(3, "resources/list");

        Assert.Equal(
            McpCatalogHasher.Canonicalize(liveResources["result"]!["resources"]!),
            McpCatalogHasher.Canonicalize(localResources["result"]!["resources"]!));

        Assert.Equal(1, harness.Connector.ConnectCount);
    }

    [Fact]
    public async Task RealFactoryServer_ForwardsReadsAndPreservesStructuredContent()
    {
        await using var harness = RelayHarness.Create(
            McpCatalog.Default,
            static async connection =>
            {
                await using var server = McpServer.Create(
                    new StreamServerTransport(
                        connection.ServerInput,
                        connection.ServerOutput,
                        "relay-upstream",
                        loggerFactory: null),
                    McpServerOptionsFactory.Create(
                        new FakeSerialAgentService(),
                        new McpServerHostConfig { ConnectionId = "relay-upstream" }));

                await server.RunAsync();
            });

        await SendLegacyInitializeAsync(harness);

        await harness.SendRequestAsync(
            2,
            "tools/call",
            new JsonObject
            {
                ["name"] = "serial_read",
                ["arguments"] = new JsonObject
                {
                    ["tab_id"] = FakeSerialAgentService.DefaultTabId.ToString(),
                },
            });

        var call = await harness.Client.ReadRequiredAsync();
        Assert.False(call["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            18,
            call["result"]!["structuredContent"]!["next_seq"]!.GetValue<long>());
        Assert.False(harness.Router.IsProxyMode);
    }

    private static async Task SendLegacyInitializeAsync(RelayHarness harness)
    {
        await harness.SendRequestAsync(
            1,
            "initialize",
            new JsonObject
            {
                ["protocolVersion"] = TestCatalog.LegacyVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "relay-test", ["version"] = "1.0" },
            });

        var response = await harness.Client.ReadRequiredAsync();
        Assert.True(response.ContainsKey("result"));

        await harness.Client.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            });
    }
}
