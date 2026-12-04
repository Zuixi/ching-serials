using System.Text.Json.Nodes;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.Mcp.Tests.Support;

/// <summary>Wires an <see cref="McpRelayRouter"/> to an in-memory client stdio pair.</summary>
internal sealed class RelayHarness : IAsyncDisposable
{
    private readonly InMemoryDuplex _client;
    private readonly CancellationTokenSource _cts = new();

    private RelayHarness(
        McpCatalogSnapshot catalog,
        ScriptedUpstreamConnector connector,
        McpRelayRouterOptions? options = null)
    {
        _client = new InMemoryDuplex();
        Connector = connector;
        Router = new McpRelayRouter(
            catalog,
            connector,
            _client.RouterInput,
            _client.RouterOutput,
            options ?? new McpRelayRouterOptions { HandshakeTimeout = TimeSpan.FromSeconds(3) });
        Client = new JsonLineChannel(_client.ClientInput, _client.ClientOutput);
        RunTask = Router.RunAsync(_cts.Token);
    }

    public McpRelayRouter Router { get; }

    public ScriptedUpstreamConnector Connector { get; }

    public JsonLineChannel Client { get; }

    public Task RunTask { get; }

    public static RelayHarness Create(
        McpCatalogSnapshot? catalog = null,
        Func<InMemoryUpstreamConnection, Task>? upstreamHandler = null,
        McpRelayRouterOptions? options = null) =>
        new(catalog ?? TestCatalog.Create(), new ScriptedUpstreamConnector(upstreamHandler), options);

    public void CloseClientInput() => _client.CloseClientInput();

    public async Task SendRequestAsync(long id, string method, JsonObject? parameters = null)
    {
        await Client.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters ?? new JsonObject(),
            }).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await RunTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // The harness is tearing down.
        }

        Client.Dispose();
        await Router.DisposeAsync().ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
