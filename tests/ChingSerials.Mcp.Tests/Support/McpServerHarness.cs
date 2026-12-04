using System.IO.Pipelines;
using System.Text.Json.Nodes;
using ChingSerials.Mcp.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.Mcp.Tests.Support;

/// <summary>Runs a real <see cref="McpServer"/> over in-memory streams and talks JSON-RPC to it.</summary>
internal sealed class McpServerHarness : IAsyncDisposable
{
    public const string LegacyVersion = "2025-06-18";
    public const string ModernVersion = "2026-07-28";

    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly McpServer _server;
    private readonly Task _runTask;

    private McpServerHarness(McpServerHostConfig config, FakeSerialAgentService agent)
    {
        Agent = agent;
        Hub = config.SubscriptionHub!;
        Options = McpServerOptionsFactory.Create(agent, config);

        _server = McpServer.Create(
            new StreamServerTransport(
                _clientToServer.Reader.AsStream(leaveOpen: true),
                _serverToClient.Writer.AsStream(leaveOpen: true),
                "test-session",
                loggerFactory: null),
            Options);

        Client = new JsonLineChannel(
            _serverToClient.Reader.AsStream(leaveOpen: true),
            _clientToServer.Writer.AsStream(leaveOpen: true));

        _runTask = _server.RunAsync(_cts.Token);
    }

    public FakeSerialAgentService Agent { get; }

    public McpResourceSubscriptionHub Hub { get; }

    public McpServerOptions Options { get; }

    public JsonLineChannel Client { get; }

    public static async Task<McpServerHarness> StartAsync(
        FakeSerialAgentService? agent = null,
        McpServerHostConfig? config = null,
        string protocolVersion = LegacyVersion)
    {
        var hub = config?.SubscriptionHub
            ?? new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(20));

        var harness = new McpServerHarness(
            (config ?? new McpServerHostConfig()) with
            {
                ConnectionId = config?.ConnectionId ?? "test-connection",
                SubscriptionHub = hub,
            },
            agent ?? new FakeSerialAgentService());

        await harness.InitializeAsync(protocolVersion).ConfigureAwait(false);
        return harness;
    }

    public JsonObject? InitializeResponse { get; private set; }

    public async Task<JsonObject> InitializeAsync(string protocolVersion)
    {
        await Client.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = protocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "mcp-tests", ["version"] = "1.0" },
                },
            }).ConfigureAwait(false);

        var response = await Client.ReadRequiredAsync().ConfigureAwait(false);

        await Client.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            }).ConfigureAwait(false);

        InitializeResponse = response;
        return response;
    }

    public Task SendRequestAsync(long id, string method, JsonObject? parameters = null) =>
        Client.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters ?? new JsonObject(),
            });

    public async Task<JsonObject> RequestAsync(
        long id,
        string method,
        JsonObject? parameters = null,
        List<JsonObject>? notifications = null,
        int timeoutMs = 10_000)
    {
        await SendRequestAsync(id, method, parameters).ConfigureAwait(false);
        return await ReadUntilResponseAsync(id, notifications, timeoutMs).ConfigureAwait(false);
    }

    public async Task<JsonObject> CallToolAsync(
        string name,
        JsonObject? arguments = null,
        string? progressToken = null,
        List<JsonObject>? notifications = null,
        int timeoutMs = 10_000)
    {
        var parameters = new JsonObject
        {
            ["name"] = name,
            ["arguments"] = arguments ?? new JsonObject(),
        };

        if (progressToken is not null)
        {
            parameters["_meta"] = new JsonObject { ["progressToken"] = progressToken };
        }

        return await RequestAsync(
            NextId(),
            "tools/call",
            parameters,
            notifications,
            timeoutMs).ConfigureAwait(false);
    }

    public async Task<JsonObject> ReadUntilResponseAsync(
        long id,
        List<JsonObject>? notifications = null,
        int timeoutMs = 10_000)
    {
        while (true)
        {
            var message = await Client.ReadRequiredAsync(timeoutMs).ConfigureAwait(false);
            if (message["id"] is { } messageId && messageId.GetValue<long>() == id)
            {
                return message;
            }

            notifications?.Add(message);
        }
    }

    public async Task<JsonObject?> ReadNotificationAsync(int timeoutMs = 5_000) =>
        await Client.ReadAsync(timeoutMs).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _runTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // Normal teardown.
        }

        Client.Dispose();
        _cts.Dispose();
        await _server.DisposeAsync().ConfigureAwait(false);
        await _clientToServer.Writer.CompleteAsync().ConfigureAwait(false);
        await _serverToClient.Writer.CompleteAsync().ConfigureAwait(false);
    }

    private static long NextId() => Interlocked.Increment(ref _requestId);

    private static long _requestId = 100;
}
