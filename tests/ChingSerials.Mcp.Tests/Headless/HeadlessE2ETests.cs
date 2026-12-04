using System.Diagnostics;
using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Headless;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Relay;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests.Headless;

/// <summary>
/// Read-only end-to-end slices: relay → real <see cref="McpPipeHost"/> → headless agent, and the
/// shipped executable in <c>--headless</c> mode over real stdio (Spec 12 §7.5/§7.6).
/// </summary>
[Collection("McpProcessLaunch")]
public sealed class HeadlessE2ETests
{
    [Fact]
    public async Task Relay_to_pipe_host_serves_serial_discover_and_serial_read()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            new HeadlessOptions("COM7", 115_200, AllowWrite: false, AllowHardwareControl: true, AllowCapture: false, AllPorts: false),
            transports,
            discovery,
            paths);

        await service.InitializeAsync();

        var pipeName = $"ChingSerials.Mcp.Tests.{Guid.NewGuid():N}";
        await using var host = new McpPipeHost(
            pipeName,
            _ => McpServerOptionsFactory.Create(
                service,
                new McpServerHostConfig
                {
                    Transport = McpTransportKind.NamedPipe,
                    ConnectionId = "e2e-pipe",
                }));

        await host.StartAsync();
        await host.WaitUntilListeningAsync();

        var connector = new GuiPipeUpstreamConnector(
            new GuiPipeConnectorOptions
            {
                PipeName = pipeName,
                LaunchMutexName = $@"Local\ChingSerials.Mcp.Tests.Launch.{Guid.NewGuid():N}",
                DirectConnectTimeout = TimeSpan.FromSeconds(1),
            },
            new FakeSettingsStore(new McpSettings(IsEnabled: true)),
            new NamedPipeClientConnector(),
            new FakeSessionProcessProbe(),
            new FakeExecutableValidator(),
            new FakeGuiLauncher(),
            paths);

        await using var duplex = new InMemoryDuplex();
        using var client = new JsonLineChannel(duplex.ClientInput, duplex.ClientOutput);
        await using var router = new McpRelayRouter(McpCatalog.Default, connector, duplex.RouterInput, duplex.RouterOutput);
        var run = router.RunAsync();

        await InitializeAsync(client);

        var discoverResponse = await CallToolAsync(client, 2, "serial_discover", new JsonObject());
        var discover = Structured(discoverResponse);
        Assert.Equal("headless", discover["host_role"]!.GetValue<string>());
        var tabId = discover["tabs"]!.AsArray()[0]!["tab_id"]!.GetValue<string>();
        Assert.Equal(HeadlessSerialAgentService.ComputeSyntheticTabId("COM7"), Guid.Parse(tabId));

        var readResponse = await CallToolAsync(
            client,
            3,
            "serial_read",
            new JsonObject
            {
                ["tab_id"] = tabId,
                ["format"] = "text",
                ["max_frames"] = 10,
            });

        Assert.False(IsError(readResponse));
        var read = Structured(readResponse);
        Assert.NotNull(read["frames"]);
        Assert.Empty(read["frames"]!.AsArray());

        duplex.CloseClientInput();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Shipped_executable_headless_answers_tools_list_and_serial_discover_over_stdio()
    {
        var executable = FindCompanionExecutable();
        if (executable is null)
        {
            return; // The exe is produced by the build that runs this test; skip if unavailable.
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = "--headless",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        try
        {
            await InitializeAsync(process.StandardInput, process.StandardOutput);

            await SendAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 2,
                    ["method"] = "tools/list",
                    ["params"] = new JsonObject(),
                });
            var tools = await ReadMessageAsync(process.StandardOutput);
            Assert.Equal(8, tools["result"]!["tools"]!.AsArray().Count);

            await SendAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 3,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject
                    {
                        ["name"] = "serial_discover",
                        ["arguments"] = new JsonObject(),
                    },
                });
            var discover = await ReadMessageAsync(process.StandardOutput);
            Assert.False(IsError(discover));
            Assert.Equal("headless", Structured(discover)["host_role"]!.GetValue<string>());

            process.StandardInput.Close();
            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(exitCts.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private static async Task InitializeAsync(JsonLineChannel client)
    {
        await client.SendAsync(InitializeMessage(1));
        var response = await client.ReadRequiredAsync();
        Assert.Null(response["error"]);
        Assert.NotNull(response["result"]?["serverInfo"]);
    }

    private static async Task InitializeAsync(StreamWriter input, StreamReader output)
    {
        await SendAsync(input, InitializeMessage(1));
        var response = await ReadMessageAsync(output);
        Assert.Null(response["error"]);
        Assert.NotNull(response["result"]?["serverInfo"]);
    }

    private static JsonObject InitializeMessage(long id) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = "initialize",
        ["params"] = new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "e2e-tests", ["version"] = "1.0" },
        },
    };

    private static async Task<JsonObject> CallToolAsync(
        JsonLineChannel client,
        long id,
        string name,
        JsonObject arguments)
    {
        await client.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
        });

        return await client.ReadRequiredAsync();
    }

    private static async Task SendAsync(StreamWriter writer, JsonObject message)
    {
        await writer.WriteLineAsync(message.ToJsonString());
        await writer.FlushAsync();
    }

    private static async Task<JsonObject> ReadMessageAsync(StreamReader reader)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                throw new Xunit.Sdk.XunitException("The headless server closed stdout unexpectedly.");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            return JsonNode.Parse(line)!.AsObject();
        }
    }

    private static JsonObject Structured(JsonObject response) =>
        JsonNode.Parse(Text(response))!.AsObject();

    private static string Text(JsonObject response) =>
        response["result"]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>();

    private static bool IsError(JsonObject response) =>
        response["result"]?["isError"]?.GetValue<bool>() == true || response["error"] is not null;

    private static string? FindCompanionExecutable()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "ChingSerials.Mcp.exe");
        if (File.Exists(local))
        {
            return local;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ChingSerials.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            return null;
        }

        var candidate = Path.Combine(
            directory.FullName,
            "src",
            "ChingSerials.Mcp",
            "bin",
            "Release",
            "net11.0-windows10.0.19041.0",
            "ChingSerials.Mcp.exe");

        return File.Exists(candidate) ? candidate : null;
    }
}
