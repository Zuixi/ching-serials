using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Mcp.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.Mcp.Headless;

/// <summary>
/// Self-contained stdio MCP host for <c>--headless</c> (Spec 12 §7.5). It never reads settings
/// files, never writes <c>mcp.json</c>, and emits diagnostics only on stderr so stdout stays a
/// clean newline-delimited JSON-RPC channel.
/// </summary>
internal static class HeadlessMcpHost
{
    private const string ConnectionId = "headless";

    public static async Task<int> RunAsync(
        HeadlessOptions options,
        Stream stdin,
        Stream stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        using var discovery = new Win32PortDiscoveryService();
        using var coordinator = new McpOperationCoordinator();
        using var subscriptionHub = new McpResourceSubscriptionHub();
        var storagePaths = new StoragePaths();

        await using var service = new HeadlessSerialAgentService(
            options,
            new SerialPortStreamTransportFactory(),
            discovery,
            storagePaths,
            coordinator: coordinator);

        try
        {
            await service.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (McpRelayUpstreamException ex)
        {
            await stderr.WriteLineAsync($"Ching Serials headless: {ex.Message}", CancellationToken.None)
                .ConfigureAwait(false);
            return 1;
        }
        catch (Exception ex) when (ex is SerialTransportException or IOException or InvalidOperationException)
        {
            await stderr.WriteLineAsync($"Ching Serials headless: {ex.Message}", CancellationToken.None)
                .ConfigureAwait(false);
            return 1;
        }

        var serverOptions = McpServerOptionsFactory.Create(
            service,
            new McpServerHostConfig
            {
                Transport = McpTransportKind.HeadlessStdio,
                ConnectionId = ConnectionId,
                SubscriptionHub = subscriptionHub,
                DefaultMaxReadBytesProvider = () => service.CurrentSettings.DefaultMaxReadBytes,
                RequestContextFactory = static () =>
                    new McpRequestContext(McpTransportKind.HeadlessStdio, ConnectionId),
            });

#pragma warning disable CA2000 // McpServer owns the transport and disposes it with the session.
        var transport = new StreamServerTransport(stdin, stdout, ConnectionId, loggerFactory: null);
        await using var server = McpServer.Create(transport, serverOptions);
#pragma warning restore CA2000

        try
        {
            await server.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stdin EOF or host cancellation: exit cleanly.
        }
        catch (IOException)
        {
            // The client closed its side of stdio.
        }
        finally
        {
            coordinator.CancelServer();
        }

        return 0;
    }
}
