using System.Net;
using System.Net.Sockets;
using System.Text;
using ChingSerials.App.Mcp;
using ChingSerials.App.Mcp.Http;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// Fail-closed Streamable HTTP guard (Spec 12 §7.1 / ADR-0011 §1.2): loopback-only binding, Host and
/// Origin allow-lists evaluated before the Bearer token, constant-time token comparison, the
/// request-size cap, and no legacy SSE endpoint.
/// </summary>
public sealed class McpHttpHostTests
{
    private const string Token = "test-token-0123456789";

    private const string InitializeBody =
        """
        {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"app-tests","version":"1.0.0"}}}
        """;

    private const string DiscoverBody =
        """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""";

    [Fact]
    public async Task MissingBearerToken_Returns401()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);

        using var response = await harness.Client.SendAsync(
            CreateJsonRequest(InitializeBody, token: null));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task NonEmptyOrigin_Returns403_EvenWithAValidToken()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);
        using var request = CreateJsonRequest(InitializeBody, Token);
        request.Headers.Add("Origin", "http://evil.example");

        using var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DisallowedHost_Returns403_EvenWithAValidToken()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);
        using var request = CreateJsonRequest(InitializeBody, Token);
        request.Headers.Host = "evil.example";

        using var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task OversizedBody_Returns413()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);
        using var request = CreateJsonRequest(new string('x', 300_000), Token);

        using var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task ValidInitialize_Returns200_AndCreatesASession()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);
        using var request = CreateJsonRequest(InitializeBody, Token);

        using var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.Contains("Mcp-Session-Id"));
    }

    [Fact]
    public async Task LegacySseEndpoint_IsNotEnabled()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, "mcp");
        request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");

        using var response = await harness.Client.SendAsync(request);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task RotatedToken_OnSamePortThroughHostManager_InvalidatesOldTokenAndPriorSessionId()
    {
        await using var env = new TestEnvironment();
        var port = FindFreePort();
        var initialToken = "initial-token-0123456789";
        env.McpSettings.SetBearerToken(initialToken);
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = port,
        });

        using var hub = new McpResourceSubscriptionHub();
        var agent = new FakeSerialAgentService();
        await using var manager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            agent,
            env.Paths,
            () => McpHttpHostFactory.Create(
                agent,
                env.Coordinator,
                () => env.McpSettings.Current.OutputMode,
                hub,
                () => env.McpSettings.Current.DefaultMaxReadBytes));

        await manager.StartAsync();
        await WaitUntilAsync(() => manager.Status.HttpRunning && manager.Status.HttpPort == port);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(15),
        };

        string oldSessionId;
        using (var initResponse = await client.SendAsync(CreateJsonRequest(InitializeBody, initialToken)))
        {
            Assert.Equal(HttpStatusCode.OK, initResponse.StatusCode);
            oldSessionId = Assert.Single(initResponse.Headers.GetValues("Mcp-Session-Id"));
        }

        // Rotate bearer token live on the exact same port through McpHostManager (driven via SettingsStore.Changed).
        var rotatedToken = await env.McpSettings.RegenerateBearerTokenAsync();
        await WaitUntilAsync(
            async () =>
            {
                try
                {
                    using var probe = await client.SendAsync(CreateJsonRequest(InitializeBody, initialToken));
                    return probe.StatusCode == HttpStatusCode.Unauthorized;
                }
                catch (HttpRequestException)
                {
                    // Kestrel briefly closes the listening socket while restarting on the same port.
                    return false;
                }
            },
            timeoutMs: 10_000);
        Assert.True(manager.Status.HttpRunning);
        Assert.Equal(port, manager.Status.HttpPort);

        using (var oldTokenResp = await client.SendAsync(CreateJsonRequest(InitializeBody, initialToken)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResp.StatusCode);
        }

        // Reusing the pre-rotation Mcp-Session-Id with the new token must not resume the old session.
        using (var staleSessionReq = CreateJsonRequest(
                   """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""",
                   rotatedToken))
        {
            staleSessionReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", oldSessionId);
            using var staleSessionResp = await client.SendAsync(staleSessionReq);
            Assert.NotEqual(HttpStatusCode.OK, staleSessionResp.StatusCode);
        }

        using var newTokenResp = await client.SendAsync(CreateJsonRequest(InitializeBody, rotatedToken));
        Assert.Equal(HttpStatusCode.OK, newTokenResp.StatusCode);
        var newSessionId = Assert.Single(newTokenResp.Headers.GetValues("Mcp-Session-Id"));
        Assert.NotEqual(oldSessionId, newSessionId);
    }

    [Fact]
    public async Task UnauthorizedBurst_Exceeding30PerMinute_Returns429TooManyRequests()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);

        for (var i = 0; i < 30; i++)
        {
            using var resp = await harness.Client.SendAsync(CreateJsonRequest(InitializeBody, token: "wrong"));
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        using var throttled = await harness.Client.SendAsync(CreateJsonRequest(InitializeBody, token: "wrong"));
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [Fact]
    public async Task HttpPortConflict_FailsClosed_WhileNamedPipeRemainsPrimary()
    {
        using var occupier = new TcpListener(IPAddress.Loopback, 0);
        occupier.Start();
        var busyPort = ((IPEndPoint)occupier.LocalEndpoint).Port;

        await using var env = new TestEnvironment();
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = busyPort,
        });

        using var hub = new McpResourceSubscriptionHub();
        var agent = new FakeSerialAgentService();
        await using var manager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            agent,
            env.Paths,
            () => McpHttpHostFactory.Create(
                agent,
                env.Coordinator,
                () => env.McpSettings.Current.OutputMode,
                hub,
                () => env.McpSettings.Current.DefaultMaxReadBytes));

        await manager.StartAsync();

        Assert.Equal(McpPipeHostRole.Primary, manager.Status.PipeRole);
        Assert.False(manager.Status.HttpRunning);
        Assert.Null(manager.Status.HttpPort);
        Assert.False(string.IsNullOrWhiteSpace(manager.Status.LastError));
    }

    [Fact]
    public async Task DualEraInitialize_AcceptsBoth2025And2026ProtocolVersionsOverHttp()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);

        const string modernInit =
            """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2026-07-28","capabilities":{},"clientInfo":{"name":"app-tests","version":"1.0.0"}}}
            """;
        const string legacyInit =
            """
            {"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"app-tests","version":"1.0.0"}}}
            """;

        using var modernResp = await harness.Client.SendAsync(CreateJsonRequest(modernInit, Token));
        Assert.Equal(HttpStatusCode.OK, modernResp.StatusCode);

        using var legacyResp = await harness.Client.SendAsync(CreateJsonRequest(legacyInit, Token));
        Assert.Equal(HttpStatusCode.OK, legacyResp.StatusCode);
    }

    [Fact]
    public async Task UncDataDirectory_RefusesHttpStartupFailClosed()
    {
        await using var env = new TestEnvironment();
        var uncPaths = new UncStoragePaths(env.Paths);
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = FindFreePort(),
        });

        var factoryCalled = false;
        using var hub = new McpResourceSubscriptionHub();
        await using var manager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            uncPaths,
            () =>
            {
                factoryCalled = true;
                return new McpHttpHost(
                    new FakeSerialAgentService(),
                    env.Coordinator,
                    static () => McpOutputMode.Full);
            });

        await manager.StartAsync();

        Assert.False(factoryCalled);
        Assert.False(manager.Status.HttpRunning);
        Assert.Contains("network", manager.Status.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ServerDiscover_ReturnsTheChingSerialsServerIdentity()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);
        using var request = CreateJsonRequest(DiscoverBody, Token);
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2026-07-28");
        request.Headers.TryAddWithoutValidation("Mcp-Method", "server/discover");

        using var response = await harness.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        Assert.Contains(McpCatalog.ServerName, body, StringComparison.OrdinalIgnoreCase);
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied in time.");
            }

            await Task.Delay(25);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 5_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (!await predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied in time.");
            }

            await Task.Delay(25);
        }
    }

    private sealed class UncStoragePaths(IStoragePaths inner) : IStoragePaths
    {
        public bool IsPortableMode => true;

        public string DataDirectory => @"\\server\share\ching-serials";

        public string SettingsFilePath => inner.SettingsFilePath;

        public string DeviceProfilesFilePath => inner.DeviceProfilesFilePath;

        public string QuickCommandsFilePath => inner.QuickCommandsFilePath;

        public string AutoReplyRulesFilePath => inner.AutoReplyRulesFilePath;

        public string SendHistoryFilePath => inner.SendHistoryFilePath;

        public string SequencesFilePath => inner.SequencesFilePath;

        public string ForwardRulesFilePath => inner.ForwardRulesFilePath;

        public string McpSettingsFilePath => inner.McpSettingsFilePath;

        public string CapturesDirectory => @"\\server\share\ching-serials\captures";
    }

    private static HttpRequestMessage CreateJsonRequest(string body, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        }

        return request;
    }

    private sealed class McpHttpHostHarness : IAsyncDisposable
    {
        private readonly HttpClient _client;

        private McpHttpHostHarness(McpHttpHost host, HttpClient client)
        {
            Host = host;
            _client = client;
        }

        public McpHttpHost Host { get; }

        public HttpClient Client => _client;

        public static async Task<McpHttpHostHarness> StartAsync(string token)
        {
            var port = FindFreePort();
            var host = new McpHttpHost(
                new FakeSerialAgentService(),
                new McpOperationCoordinator(),
                static () => McpOutputMode.Full);
            await host.StartAsync(port, token);
            Assert.Null(host.LastError);
            Assert.True(host.IsRunning);

            var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = TimeSpan.FromSeconds(15),
            };
            return new McpHttpHostHarness(host, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await Host.DisposeAsync();
        }

        private static int FindFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
