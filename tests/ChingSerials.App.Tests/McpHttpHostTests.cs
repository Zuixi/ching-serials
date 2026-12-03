using System.Net;
using System.Net.Sockets;
using System.Text;
using ChingSerials.App.Mcp.Http;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Mcp;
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
    public async Task RotatedToken_InvalidatesTheOldToken_AndAcceptsTheNewOne()
    {
        await using var first = await McpHttpHostHarness.StartAsync(Token);
        using (var ok = await first.Client.SendAsync(CreateJsonRequest(InitializeBody, Token)))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        await first.Host.StopAsync();
        await using var second = await McpHttpHostHarness.StartAsync("rotated-token-9876543210");

        using (var oldToken = await second.Client.SendAsync(
                   CreateJsonRequest(InitializeBody, Token)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldToken.StatusCode);
        }

        using var newToken = await second.Client.SendAsync(
            CreateJsonRequest(InitializeBody, "rotated-token-9876543210"));
        Assert.Equal(HttpStatusCode.OK, newToken.StatusCode);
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
