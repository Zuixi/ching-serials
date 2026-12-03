using System.Text.Json.Nodes;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests.Relay;

/// <summary>CLI dispatch and stdout hygiene of the companion executable (Spec 12 §7.3/§7.6).</summary>
public sealed class McpEntryPointTests
{
    [Fact]
    public async Task Interactive_invocation_prints_usage_and_exits_2()
    {
        var stderr = new StringWriter();
        using var stdin = new MemoryStream();
        using var stdout = new MemoryStream();

        var exit = await McpEntryPoint.RunAsync([], isInputRedirected: false, stdin, stdout, stderr);

        Assert.Equal(2, exit);
        Assert.Contains("stdin is not redirected", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Usage:", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, stdout.Length);
    }

    [Theory]
    [InlineData("--headless", "--allow-write")]
    [InlineData("--headless", "--allow-hw-control")]
    [InlineData("--headless", "--baud", "0")]
    [InlineData("--headless", "--unknown")]
    [InlineData("--port", "COM3")]
    public async Task Invalid_headless_combinations_exit_2(params string[] args)
    {
        var stderr = new StringWriter();
        using var stdin = new MemoryStream();
        using var stdout = new MemoryStream();

        var exit = await McpEntryPoint.RunAsync(args, isInputRedirected: true, stdin, stdout, stderr);

        Assert.Equal(2, exit);
        Assert.False(string.IsNullOrWhiteSpace(stderr.ToString()));
        Assert.Equal(0, stdout.Length);
    }

    [Fact]
    public async Task Relay_answers_local_lists_and_exits_promptly_on_eof()
    {
        await using var duplex = new InMemoryDuplex();
        using var client = new JsonLineChannel(duplex.ClientInput, duplex.ClientOutput);
        using var stderr = new StringWriter();

        var run = McpEntryPoint.RunAsync(
            [],
            isInputRedirected: true,
            duplex.RouterInput,
            duplex.RouterOutput,
            stderr);

        await client.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "tests", ["version"] = "1.0" },
            },
        });

        var initialize = await client.ReadRequiredAsync();
        Assert.Equal(1L, initialize["id"]!.GetValue<long>());
        Assert.Null(initialize["error"]);
        Assert.NotNull(initialize["result"]?["serverInfo"]);

        await client.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/list",
            ["params"] = new JsonObject(),
        });

        var tools = await client.ReadRequiredAsync();
        var toolList = tools["result"]?["tools"]?.AsArray();
        Assert.NotNull(toolList);
        Assert.Equal(8, toolList.Count);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        duplex.CloseClientInput();
        var exit = await run.WaitAsync(TimeSpan.FromMilliseconds(4_000));
        stopwatch.Stop();

        Assert.Equal(0, exit);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Relay took {stopwatch.Elapsed.TotalMilliseconds:F0} ms to exit after stdin EOF.");
        Assert.Equal(string.Empty, stderr.ToString());
    }
}
