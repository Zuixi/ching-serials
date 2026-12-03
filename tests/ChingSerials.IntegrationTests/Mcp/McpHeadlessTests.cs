using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 9: <c>--headless</c> mode. Capability flags fail closed without a pinned port,
/// stdio serves clean JSON-RPC, and a pinned port opens as 8N1 with DTR/RTS held low.
/// </summary>
public sealed class McpHeadlessTests
{
    [Fact]
    public async Task AllowWrite_WithoutAPinnedPort_ExitsWithCode2_AndExplainsWhy()
    {
        await using var process = McpProcess.Start(
            McpExecutableLocator.Require(),
            "--headless",
            "--allow-write");

        var (exitCode, _) = await process.WaitForExitAsync(timeoutMs: 15_000);
        Assert.Equal(2, exitCode);

        var stderr = await process.ReadStderrAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("--allow-write requires --port", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HeadlessStdio_AnswersSerialDiscover_WithHostRoleHeadless_AndShutsDownCleanly()
    {
        await using var process = McpProcess.Start(McpExecutableLocator.Require(), "--headless");

        var initialize = await process.InitializeAsync("2025-11-25");
        Assert.Equal("ching-serials", initialize["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        var call = await process.CallToolAsync(2, "serial_discover");
        var result = call["result"]!;
        Assert.False(result["isError"]?.GetValue<bool>() ?? false);
        Assert.Equal(
            "headless",
            result["structuredContent"]!["host_role"]!.GetValue<string>());

        var (exitCode, elapsedMs) = await process.CloseStdinAndWaitAsync(timeoutMs: 15_000);
        Assert.Equal(0, exitCode);
        Assert.True(elapsedMs < 5_000, $"Headless mode took {elapsedMs} ms to exit after stdin EOF.");
    }

    [Com0ComFact]
    public async Task HeadlessPinnedPort_Opens8N1WithPinsLow_RejectsOtherPorts_AndShutsDownCleanly()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;

        await using var process = McpProcess.Start(
            McpExecutableLocator.Require(),
            "--headless",
            "--port",
            portA,
            "--baud",
            "115200");

        var initialize = await process.InitializeAsync("2025-11-25");
        Assert.NotNull(initialize["result"]);

        var discover = await process.CallToolAsync(2, "serial_discover");
        var structured = discover["result"]!["structuredContent"]!;
        Assert.Equal("headless", structured["host_role"]!.GetValue<string>());

        var tabs = structured["tabs"]!.AsArray();
        Assert.Single(tabs);
        var tab = tabs[0]!;
        Assert.Equal(portA, tab["port_name"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal("connected", tab["state"]!.GetValue<string>());

        var config = tab["config"]!;
        Assert.Equal(8, config["data_bits"]!.GetValue<int>());
        Assert.Equal("none", config["parity"]!.GetValue<string>());
        Assert.Equal("one", config["stop_bits"]!.GetValue<string>());
        Assert.False(config["initial_dtr"]!.GetValue<bool>());
        Assert.False(config["initial_rts"]!.GetValue<bool>());

        var pins = tab["pins"]!;
        Assert.False(pins["dtr"]!.GetValue<bool>());
        Assert.False(pins["rts"]!.GetValue<bool>());

        // Pinned-port isolation: any other port is rejected before it can touch hardware.
        var denied = await process.CallToolAsync(
            3,
            "serial_connection",
            new JsonObject { ["action"] = "open", ["port_name"] = "COM1" });
        Assert.True(denied["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            McpErrorCodes.TabMcpNotAuthorized,
            denied["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());

        var (exitCode, elapsedMs) = await process.CloseStdinAndWaitAsync(timeoutMs: 15_000);
        Assert.Equal(0, exitCode);
        Assert.True(elapsedMs < 5_000, $"Headless mode took {elapsedMs} ms to exit after stdin EOF.");
    }
}
