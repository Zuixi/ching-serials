using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Headless;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Relay;

namespace ChingSerials.Mcp;

internal static class McpEntryPoint
{
    public static async Task<int> RunAsync(
        string[] args,
        bool isInputRedirected,
        Stream stdin,
        Stream stdout,
        TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        var parsed = McpCliParser.Parse(args);
        if (parsed.Error is { } error)
        {
            await stderr.WriteLineAsync($"Ching Serials MCP: {error}").ConfigureAwait(false);
            await stderr.WriteLineAsync(McpCliParser.Usage).ConfigureAwait(false);
            return 2;
        }

        if (parsed.Options is null)
        {
            await stderr.WriteLineAsync("Ching Serials MCP: no options were parsed.").ConfigureAwait(false);
            return 2;
        }

        var options = parsed.Options;

        if (!options.Headless && !isInputRedirected)
        {
            // Interactive invocation cannot serve an AI host; fail loudly instead of blocking on a
            // console that will never speak JSON-RPC.
            await stderr.WriteLineAsync(
                "Ching Serials MCP: stdin is not redirected. Run this executable from an MCP client, or use --headless.")
                .ConfigureAwait(false);
            await stderr.WriteLineAsync(McpCliParser.Usage).ConfigureAwait(false);
            return 2;
        }

        try
        {
            if (options.Headless)
            {
                return await HeadlessMcpHost
                    .RunAsync(
                        new HeadlessOptions(
                            options.Port,
                            options.BaudRate,
                            options.AllowWrite,
                            options.AllowHardwareControl,
                            options.AllowCapture,
                            options.AllPorts),
                        stdin,
                        stdout,
                        stderr)
                    .ConfigureAwait(false);
            }

            return await RunRelayAsync(stdin, stdout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"Ching Serials MCP: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> RunRelayAsync(Stream stdin, Stream stdout)
    {
        var storagePaths = new StoragePaths();
        using var settingsStore = new McpSettingsStore(storagePaths, new AtomicJsonStore());

        var connector = new GuiPipeUpstreamConnector(
            new GuiPipeConnectorOptions(),
            settingsStore,
            new NamedPipeClientConnector(),
            new Win32SessionProcessProbe(),
            new GuiExecutableValidator(),
            new DetachedGuiLauncher(),
            storagePaths);

        await using var router = new McpRelayRouter(McpCatalog.Default, connector, stdin, stdout);
        await router.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
