using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpResourceTests
{
    private static readonly string _tabId = FakeSerialAgentService.DefaultTabId.ToString();

    [Fact]
    public async Task ResourcesList_AdvertisesOnlyTheTwoStaticResources()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.RequestAsync(2, "resources/list");
        var resources = response["result"]!["resources"]!.AsArray();

        Assert.Equal(2, resources.Count);
        Assert.Equal(McpCatalog.PortsUri, resources[0]!["uri"]!.GetValue<string>());
        Assert.Equal(McpCatalog.SessionsUri, resources[1]!["uri"]!.GetValue<string>());
        Assert.All(resources, static resource => Assert.Equal("application/json", resource!["mimeType"]!.GetValue<string>()));
        Assert.Null(response["result"]!["nextCursor"]);
    }

    [Fact]
    public async Task ReadPorts_ReturnsThePortArrayAsJson()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var contents = await ReadResourceAsync(harness, McpCatalog.PortsUri);
        Assert.Equal(McpCatalog.PortsUri, contents["uri"]!.GetValue<string>());
        Assert.Equal("application/json", contents["mimeType"]!.GetValue<string>());

        var ports = JsonNode.Parse(contents["text"]!.GetValue<string>())!.AsArray();
        var port = ports[0]!.AsObject();
        Assert.Equal("COM5", port["port_name"]!.GetValue<string>());
        Assert.Equal("303A", port["vid"]!.GetValue<string>());
        Assert.Equal(_tabId, port["leased_by_tab_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReadSessions_ReturnsTheTabMirror()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var contents = await ReadResourceAsync(harness, McpCatalog.SessionsUri);
        var payload = JsonNode.Parse(contents["text"]!.GetValue<string>())!.AsObject();

        var tab = payload["tabs"]!.AsArray()[0]!.AsObject();
        Assert.Equal(_tabId, tab["tab_id"]!.GetValue<string>());
        Assert.Equal("connected", tab["state"]!.GetValue<string>());
        Assert.Equal(17, tab["latest_seq"]!.GetValue<long>());
    }

    [Fact]
    public async Task ReadRecent_ReturnsFramesForTheTemplateUri()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var contents = await ReadResourceAsync(
            harness,
            $"serial://sessions/{_tabId}/recent");
        var payload = JsonNode.Parse(contents["text"]!.GetValue<string>())!.AsObject();

        Assert.Equal(18, payload["next_seq"]!.GetValue<long>());
        var frame = payload["frames"]!.AsArray()[0]!.AsObject();
        Assert.Equal(18, frame["seq"]!.GetValue<long>());
        Assert.Equal("OK", frame["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReadRecent_InvalidTabId_IsInvalidParams()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.RequestAsync(
            2,
            "resources/read",
            new JsonObject { ["uri"] = "serial://sessions/not-a-guid/recent" });

        Assert.Equal(-32602, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("Unknown resource uri", response["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadUnknownUri_IsInvalidParams()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.RequestAsync(
            2,
            "resources/read",
            new JsonObject { ["uri"] = "serial://nope" });

        Assert.Equal(-32602, response["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ReadResource_PolicyFailure_IsInternalError()
    {
        var agent = new FakeSerialAgentService
        {
            PortsResult = AgentResult<IReadOnlyList<McpPortInfo>>.Fail(
                McpErrorCodes.McpDisabled,
                "MCP is disabled."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.RequestAsync(
            2,
            "resources/read",
            new JsonObject { ["uri"] = McpCatalog.PortsUri });

        Assert.Equal(-32603, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("MCP_DISABLED", response["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Subscribe_ThenNotifyChanged_EmitsResourceUpdated()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var subscribe = await harness.RequestAsync(
            2,
            "resources/subscribe",
            new JsonObject { ["uri"] = McpCatalog.PortsUri });
        Assert.Null(subscribe["error"]);
        Assert.True(harness.Hub.HasSubscription("test-connection", McpCatalog.PortsUri));

        harness.Hub.NotifyChanged(McpCatalog.PortsUri);

        var notification = await harness.ReadNotificationAsync();
        Assert.NotNull(notification);
        Assert.Equal("notifications/resources/updated", notification["method"]!.GetValue<string>());
        Assert.Equal(
            McpCatalog.PortsUri,
            notification["params"]!["uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unsubscribe_StopsNotifications()
    {
        await using var harness = await McpServerHarness.StartAsync();

        await harness.RequestAsync(
            2,
            "resources/subscribe",
            new JsonObject { ["uri"] = McpCatalog.SessionsUri });
        await harness.RequestAsync(
            3,
            "resources/unsubscribe",
            new JsonObject { ["uri"] = McpCatalog.SessionsUri });

        Assert.False(harness.Hub.HasSubscription("test-connection", McpCatalog.SessionsUri));

        harness.Hub.NotifyChanged(McpCatalog.SessionsUri);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.ReadNotificationAsync(timeoutMs: 200));
    }

    [Theory]
    [InlineData("serial://sessions/11111111-2222-3333-4444-555555555555/recent")]
    [InlineData("serial://unknown")]
    public async Task Subscribe_UnsubscribableUri_IsInvalidParams(string uri)
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.RequestAsync(
            2,
            "resources/subscribe",
            new JsonObject { ["uri"] = uri });

        Assert.Equal(-32602, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("does not support subscriptions", response["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    private static async Task<JsonObject> ReadResourceAsync(McpServerHarness harness, string uri)
    {
        var response = await harness.RequestAsync(
            2,
            "resources/read",
            new JsonObject { ["uri"] = uri });

        Assert.Null(response["error"]);
        return response["result"]!["contents"]!.AsArray()[0]!.AsObject();
    }
}
