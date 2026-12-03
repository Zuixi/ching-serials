using System.Text.Json.Nodes;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 8: dual-era protocol support in the real companion relay executable. Local answers
/// must be identical for the legacy (2025-11-25) and modern (2026-07-28) dialects, and the relay must
/// never launch the GUI just to answer discovery/list calls.
/// </summary>
public sealed class McpRelayProtocolTests
{
    private static readonly string[] _expectedTools =
    [
        "serial_discover",
        "serial_connection",
        "serial_read",
        "serial_send",
        "serial_run_sequence",
        "serial_waveform_summary",
        "serial_control_pins",
        "serial_log",
    ];

    [Fact]
    public async Task LegacyRelay_AnswersInitializeAndToolsList_WithoutLaunchingTheGui()
    {
        var guiBefore = GuiProcessProbe.Count();
        await using var process = McpProcess.Start(McpExecutableLocator.Require());

        var initialize = await process.InitializeAsync("2025-11-25");
        Assert.Equal("2025-11-25", initialize["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("ching-serials", initialize["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        await process.SendAsync(
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list" });
        var tools = await process.ReadResponseAsync(2);
        AssertEightTools(tools, modern: false);

        var (exitCode, elapsedMs) = await process.CloseStdinAndWaitAsync(timeoutMs: 15_000);
        Assert.Equal(0, exitCode);
        // Spec 12 §2.3 targets 250 ms; allow 1000 ms for loaded CI schedulers.
        Assert.True(elapsedMs < 1_000, $"The relay took {elapsedMs} ms to exit after stdin EOF.");
        Assert.Equal(guiBefore, GuiProcessProbe.Count());
    }

    [Fact]
    public async Task ModernRelay_AnswersServerDiscoverAndToolsList_WithCompleteResultType()
    {
        var guiBefore = GuiProcessProbe.Count();
        await using var process = McpProcess.Start(McpExecutableLocator.Require());

        await process.SendAsync(ModernRequest(1, "server/discover"));
        var discover = await process.ReadResponseAsync(1);

        var discoverResult = discover["result"]!;
        Assert.Equal("complete", discoverResult["resultType"]!.GetValue<string>());
        Assert.Equal("ching-serials", discoverResult["serverInfo"]!["name"]!.GetValue<string>());
        var supported = discoverResult["supportedVersions"]!
            .AsArray()
            .Select(static node => node!.GetValue<string>())
            .ToArray();
        Assert.Contains("2026-07-28", supported);
        Assert.Contains("2025-11-25", supported);

        await process.SendAsync(ModernRequest(2, "tools/list"));
        var tools = await process.ReadResponseAsync(2);
        AssertEightTools(tools, modern: true);
        Assert.NotNull(tools["result"]!["ttlMs"]);
        Assert.Equal("private", tools["result"]!["cacheScope"]!.GetValue<string>());

        var (exitCode, elapsedMs) = await process.CloseStdinAndWaitAsync(timeoutMs: 15_000);
        Assert.Equal(0, exitCode);
        // Spec 12 §2.3 targets 250 ms; allow 1000 ms for loaded CI schedulers.
        Assert.True(elapsedMs < 1_000, $"The relay took {elapsedMs} ms to exit after stdin EOF.");
        Assert.Equal(guiBefore, GuiProcessProbe.Count());
    }

    private static JsonObject ModernRequest(long id, string method) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = new JsonObject
            {
                ["_meta"] = new JsonObject
                {
                    [McpRelayRouterOptions.ProtocolVersionMetaKey] = McpRelayRouterOptions.ModernProtocolVersion,
                },
            },
        };

    private static void AssertEightTools(JsonObject response, bool modern)
    {
        var result = response["result"]!;
        if (modern)
        {
            Assert.Equal("complete", result["resultType"]!.GetValue<string>());
        }

        var tools = result["tools"]!.AsArray();
        Assert.Equal(8, tools.Count);

        var names = tools.Select(static tool => tool!["name"]!.GetValue<string>()).ToArray();
        foreach (var expected in _expectedTools)
        {
            Assert.Contains(expected, names);
        }
    }
}
