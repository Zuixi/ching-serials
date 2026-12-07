using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ChingSerials.App.Mcp;
using ChingSerials.App.Mcp.Http;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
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
    public async Task DualEraEndpoints_Accept2025StatefulInitializeAnd2026StatelessDiscoverOverHttp()
    {
        await using var harness = await McpHttpHostHarness.StartAsync(Token);

        const string legacyInit =
            """
            {"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"app-tests","version":"1.0.0"}}}
            """;

        using (var legacyResp = await harness.Client.SendAsync(CreateJsonRequest(legacyInit, Token)))
        {
            var legacyBody = await legacyResp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, legacyResp.StatusCode);
            Assert.True(legacyResp.Headers.Contains("Mcp-Session-Id"));
            var legacyJson = ParseJsonRpcPayload(legacyBody);
            Assert.NotNull(legacyJson["result"]);
            Assert.Null(legacyJson["error"]);
        }

        using var modernReq = CreateStatelessRequest(DiscoverBody, Token, "server/discover");
        using var modernResp = await harness.Client.SendAsync(modernReq);
        var modernBody = await modernResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, modernResp.StatusCode);
        var modernJson = ParseJsonRpcPayload(modernBody);
        Assert.NotNull(modernJson["result"]);
        Assert.Null(modernJson["error"]);
        Assert.Contains(McpCatalog.ServerName, modernBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConcurrentStatelessAndStatefulTraffic_PreservesIsolatedOptionsAndWorkingToolsCall()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        var auditLog = new McpAuditLog();
        await using var service = CreateRealGuiAgentService(env, workspace, hub, auditLog);
        service.StartRuntime();

        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            Scope = McpAccessScope.AllPorts,
            AllowRead = true,
            AllowWrite = true,
            AllowHardwareControl = true,
            MaxCallsPerSecond = 100,
        });

        var openResult = await workspace.ExecuteConnectionFromMcpAsync(new McpConnectionRequest(
            McpConnectionAction.Open,
            workspace.TabId,
            PortName: env.DemoPort.PortName));
        Assert.True(openResult.Success, openResult.Message);

        await using var harness = await McpHttpHostHarness.StartAsync(
            Token,
            agentService: service,
            coordinator: env.Coordinator,
            subscriptionHub: hub,
            auditSink: auditLog);

        // Session 1: 2025-11-25 stateful handshake, baseline discover, then release_for_flash + reconnect.
        var session1 = await InitializeStatefulSessionAsync(harness.Client, Token, "2025-11-25");
        var baselineDiscover = await CallStatefulToolAsync(harness.Client, Token, session1, "serial_discover", "{}");
        AssertToolCallSucceeded(baselineDiscover);

        var releaseResult = await CallStatefulToolAsync(
            harness.Client,
            Token,
            session1,
            "serial_connection",
            $$"""{"tab_id":"{{workspace.TabId}}","action":"release_for_flash"}""");
        AssertToolCallSucceeded(releaseResult);

        var reconnectResult = await CallStatefulToolAsync(
            harness.Client,
            Token,
            session1,
            "serial_connection",
            $$"""{"tab_id":"{{workspace.TabId}}","action":"reconnect"}""");
        AssertToolCallSucceeded(reconnectResult);

        // Concurrent burst mixing stateless 2026-07-28 requests (each creates a fresh McpServerOptions
        // through IOptionsFactory<McpServerOptions>.Create) with stateful 2025-11-25 tools/call.
        var tasks = new List<Task>(80);
        for (var i = 0; i < 64; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                using var discoverReq = CreateStatelessRequest(DiscoverBody, Token, "server/discover");
                using var discoverResp = await harness.Client.SendAsync(discoverReq);
                var body = await discoverResp.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, discoverResp.StatusCode);
                var json = ParseJsonRpcPayload(body);
                Assert.NotNull(json["result"]);
                Assert.Null(json["error"]);
            }));
        }

        for (var i = 0; i < 8; i++)
        {
            var id = i;
            tasks.Add(Task.Run(async () =>
            {
                var statelessCallBody =
                    $$"""{"jsonrpc":"2.0","id":{{100 + id}},"method":"tools/call","params":{"name":"serial_discover","arguments":{},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{} } } }""";
                using var callReq = CreateStatelessRequest(statelessCallBody, Token, "tools/call", "serial_discover");
                using var callResp = await harness.Client.SendAsync(callReq);
                var body = await callResp.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, callResp.StatusCode);
                AssertToolCallSucceeded(ParseJsonRpcPayload(body));
            }));

            tasks.Add(Task.Run(async () =>
            {
                var readResult = await CallStatefulToolAsync(
                    harness.Client,
                    Token,
                    session1,
                    "serial_read",
                    $$"""{"tab_id":"{{workspace.TabId}}","mode":"tail","max_frames":10}""");
                AssertToolCallSucceeded(readResult);
            }));
        }

        await Task.WhenAll(tasks);

        // Both the pre-existing session and a brand-new session initialized after the burst must still
        // execute tools/call cleanly (no corrupted CallToolWithAlternateFilters list).
        var session1After = await CallStatefulToolAsync(harness.Client, Token, session1, "serial_discover", "{}");
        AssertToolCallSucceeded(session1After);

        var session2 = await InitializeStatefulSessionAsync(harness.Client, Token, "2025-11-25");
        var session2Discover = await CallStatefulToolAsync(harness.Client, Token, session2, "serial_discover", "{}");
        AssertToolCallSucceeded(session2Discover);

        var session2Note = await CallStatefulToolAsync(
            harness.Client,
            Token,
            session2,
            "serial_log",
            $$"""{"tab_id":"{{workspace.TabId}}","action":"note","text":"post-burst"}""");
        AssertToolCallSucceeded(session2Note);

        // White-box invariant: every options instance created by the host owns fresh filter lists
        // with exactly one post-configured guard and one outgoing catalog-hash filter.
        var optionsFactory = harness.Host.Services!.GetRequiredService<IOptionsFactory<McpServerOptions>>();
        var freshOptions = optionsFactory.Create(Options.DefaultName);
        Assert.Single(freshOptions.Filters.Message.OutgoingFilters);
        Assert.Single(freshOptions.Filters.Request.ListToolsFilters);
#pragma warning disable MCPEXP002 // Assert the exact guard list that previously suffered concurrent Insert(0) corruption.
        Assert.Single(freshOptions.Filters.Request.CallToolWithAlternateFilters);
        Assert.NotNull(freshOptions.Filters.Request.CallToolWithAlternateFilters[0]);
#pragma warning restore MCPEXP002
    }

    [Fact]
    public async Task HttpTcpDisconnect_CancelsCoordinatorAndNotifiesOnConnectionClosed()
    {
        using var coordinator = new McpOperationCoordinator();
        var closedIds = new ConcurrentQueue<string>();
        string? observedConnectionId = null;
        CancellationTokenSource? linkedOperationCts = null;

        var agent = new DelegateSerialAgentService(
            onDiscover: context =>
            {
                observedConnectionId = context.ConnectionId;
                linkedOperationCts = coordinator.CreateLinkedOperationCts(
                    context.ConnectionId,
                    tabId: null,
                    isHttp: true,
                    CancellationToken.None);
                return Task.FromResult(AgentResult<McpDiscoverResult>.Ok(
                    new McpDiscoverResult(
                        Ports: [],
                        Tabs: [],
                        ChecksumIds: [],
                        HostRole: "primary")));
            });

        await using var harness = await McpHttpHostHarness.StartAsync(
            Token,
            agentService: agent,
            coordinator: coordinator,
            onConnectionClosed: id => closedIds.Enqueue(id));

        try
        {
            using (var isolatedHandler = new SocketsHttpHandler { UseProxy = false })
            using (var isolatedClient = new HttpClient(isolatedHandler)
            {
                BaseAddress = harness.Client.BaseAddress,
                Timeout = TimeSpan.FromSeconds(15),
            })
            {
                const string statelessDiscoverCall =
                    """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"serial_discover","arguments":{},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""";
                using var req = CreateStatelessRequest(statelessDiscoverCall, Token, "tools/call", "serial_discover");
                using var resp = await isolatedClient.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                AssertToolCallSucceeded(ParseJsonRpcPayload(body));
            }

            Assert.NotNull(observedConnectionId);
            Assert.StartsWith("mcp-http:", observedConnectionId, StringComparison.Ordinal);
            Assert.NotNull(linkedOperationCts);

            // Closing the isolated HttpClient closes its TCP connection; Kestrel connection middleware
            // must cancel the coordinator's per-connection CTS and notify onConnectionClosed.
            await WaitUntilAsync(
                () => linkedOperationCts!.IsCancellationRequested
                    && closedIds.Contains(observedConnectionId, StringComparer.Ordinal),
                timeoutMs: 5_000);
        }
        finally
        {
            linkedOperationCts?.Dispose();
        }
    }

    [Fact]
    public async Task UnhandledToolException_IsRecordedRedactedInAuditSink()
    {
        var auditLog = new McpAuditLog();
        var agent = new DelegateSerialAgentService(
            onDiscover: _ => throw new InvalidOperationException("Bearer secret-token-leak-test internal boom"));

        await using var harness = await McpHttpHostHarness.StartAsync(
            Token,
            agentService: agent,
            auditSink: auditLog);

        var sessionId = await InitializeStatefulSessionAsync(harness.Client, Token, "2025-11-25");
        var resultJson = await CallStatefulToolAsync(harness.Client, Token, sessionId, "serial_discover", "{}");

        // SDK still returns a sanitized tool error to the client without leaking exception details.
        var result = resultJson["result"] as JsonObject;
        Assert.NotNull(result);
        Assert.True(result["isError"]?.GetValue<bool>());
        Assert.DoesNotContain("secret-token-leak-test", resultJson.ToJsonString(), StringComparison.Ordinal);

        // Audit sink receives a redacted entry surfacing the exact exception type.
        await WaitUntilAsync(() => auditLog.GetRecent().Count > 0, timeoutMs: 3_000);
        var entry = Assert.Single(auditLog.GetRecent());
        Assert.Equal(McpTransportKind.StreamableHttp, entry.Transport);
        Assert.Equal("serial_discover", entry.OperationName);
        Assert.False(entry.Succeeded);
        Assert.Equal("UNHANDLED:InvalidOperationException", entry.ErrorCode);
        Assert.StartsWith("mcp-http:", entry.ConnectionId, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token-leak-test", entry.ErrorCode, StringComparison.Ordinal);
        Assert.DoesNotContain("internal boom", entry.ErrorCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostManager_ViaDependencyInjection_WiresAuditSinkIntoHttpHost()
    {
        await using var env = new TestEnvironment();
        var port = FindFreePort();
        env.McpSettings.SetBearerToken(Token);
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = port,
        });

        using var hub = new McpResourceSubscriptionHub();
        var auditLog = new McpAuditLog();
        var services = new ServiceCollection();
        services.AddSingleton<IMcpSettingsStore>(env.McpSettings);
        services.AddSingleton(env.Coordinator);
        services.AddSingleton(hub);
        services.AddSingleton<McpHostRoleProvider>();
        services.AddSingleton<ISerialAgentService>(
            new DelegateSerialAgentService(
                onDiscover: _ => throw new InvalidOperationException("di-wired boom")));
        services.AddSingleton<IStoragePaths>(env.Paths);
        services.AddSingleton<IMcpAuditSink>(auditLog);
        services.AddSingleton<McpHostManager>();

        await using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<McpHostManager>();
        await manager.StartAsync();
        await WaitUntilAsync(() => manager.Status.HttpRunning && manager.Status.HttpPort == port);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(15),
        };

        var sessionId = await InitializeStatefulSessionAsync(client, Token, "2025-11-25");
        _ = await CallStatefulToolAsync(client, Token, sessionId, "serial_discover", "{}");

        await WaitUntilAsync(() => auditLog.GetRecent().Count > 0, timeoutMs: 3_000);
        var entry = Assert.Single(auditLog.GetRecent());
        Assert.Equal("UNHANDLED:InvalidOperationException", entry.ErrorCode);
        Assert.Equal("serial_discover", entry.OperationName);
    }

    [Fact]
    public void DiagnosticLoggerProvider_OnlyAuditsKnownMcpOperations_AndSanitizesUnknownIdentifiers()
    {
        var auditLog = new McpAuditLog();
        using var provider = new McpHttpDiagnosticLoggerProvider(auditLog, static () => "mcp-http:conn-1");

        var mcpLogger = provider.CreateLogger("ModelContextProtocol.Server.McpServer");
        var kestrelLogger = provider.CreateLogger("Microsoft.AspNetCore.Server.Kestrel");

        // Unknown tool name must be collapsed so untrusted input cannot pollute McpAuditLog.
        mcpLogger.Log(
            LogLevel.Error,
            new EventId(1, "ToolCallError"),
            new KeyValuePair<string, object?>[] { new("ToolName", "spoofed-Bearer-secret-tool") },
            new InvalidDataException("secret"),
            static (_, _) => "failed");

        // Safe catalog resource URI is preserved; malformed URI is collapsed.
        mcpLogger.Log(
            LogLevel.Error,
            new EventId(2, "ReadResourceError"),
            new KeyValuePair<string, object?>[] { new("ResourceUri", McpCatalog.SessionsUri) },
            new InvalidOperationException("boom"),
            static (_, _) => "failed");
        mcpLogger.Log(
            LogLevel.Error,
            new EventId(3, "ReadResourceError"),
            new KeyValuePair<string, object?>[] { new("ResourceUri", "serial://sessions/not-a-guid/recent") },
            new InvalidOperationException("boom"),
            static (_, _) => "failed");

        // Non-MCP category errors go to Trace only and must not pollute the MCP audit ring.
        kestrelLogger.Log(
            LogLevel.Error,
            new EventId(4, "ToolCallError"),
            new KeyValuePair<string, object?>[] { new("ToolName", "serial_discover") },
            new IOException("reset"),
            static (_, _) => "failed");

        var entries = auditLog.GetRecent(10);
        Assert.Equal(3, entries.Count);
        Assert.Equal("resource:unknown", entries[0].OperationName);
        Assert.Equal("UNHANDLED:InvalidOperationException", entries[0].ErrorCode);
        Assert.Equal("resource:serial://sessions", entries[1].OperationName);
        Assert.Equal("tool:unknown", entries[2].OperationName);
        Assert.Equal("UNHANDLED:InvalidDataException", entries[2].ErrorCode);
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

    private static HttpRequestMessage CreateStatelessRequest(
        string body,
        string token,
        string method,
        string? name = null)
    {
        var request = CreateJsonRequest(body, token);
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2026-07-28");
        request.Headers.TryAddWithoutValidation("Mcp-Method", method);
        if (!string.IsNullOrEmpty(name))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Name", name);
        }

        return request;
    }

    private static async Task<string> InitializeStatefulSessionAsync(
        HttpClient client,
        string token,
        string protocolVersion)
    {
        var initBody =
            $$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"{{protocolVersion}}","capabilities":{},"clientInfo":{"name":"app-tests","version":"1.0.0"} } }""";
        using var initResp = await client.SendAsync(CreateJsonRequest(initBody, token));
        var body = await initResp.Content.ReadAsStringAsync();
        Assert.True(initResp.StatusCode == HttpStatusCode.OK, $"{(int)initResp.StatusCode}: {body}");
        var initJson = ParseJsonRpcPayload(body);
        Assert.NotNull(initJson["result"]);
        Assert.Null(initJson["error"]);

        var sessionId = Assert.Single(initResp.Headers.GetValues("Mcp-Session-Id"));

        using var notifReq = CreateJsonRequest(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            token);
        notifReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        notifReq.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion);
        using var notifResp = await client.SendAsync(notifReq);
        Assert.True(
            notifResp.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK or HttpStatusCode.NoContent,
            $"Unexpected initialized notification status {(int)notifResp.StatusCode}");

        return sessionId;
    }

    private static async Task<JsonObject> CallStatefulToolAsync(
        HttpClient client,
        string token,
        string sessionId,
        string toolName,
        string argumentsJson)
    {
        var body =
            $$"""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"{{toolName}}","arguments":{{argumentsJson}} } }""";
        using var req = CreateJsonRequest(body, token);
        req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-11-25");

        using var resp = await client.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"{toolName} returned {(int)resp.StatusCode}: {text}");
        return ParseJsonRpcPayload(text);
    }

    private static void AssertToolCallSucceeded(JsonObject jsonRpc)
    {
        Assert.Null(jsonRpc["error"]);
        var result = jsonRpc["result"] as JsonObject;
        Assert.NotNull(result);
        Assert.False(result["isError"]?.GetValue<bool>() ?? false, jsonRpc.ToJsonString());
        Assert.DoesNotContain("An error occurred invoking", jsonRpc.ToJsonString(), StringComparison.Ordinal);
    }

    private static JsonObject ParseJsonRpcPayload(string responseBody)
    {
        var trimmed = responseBody.Trim();
        if (trimmed.StartsWith('{'))
        {
            return JsonNode.Parse(trimmed)!.AsObject();
        }

        // Streamable HTTP may wrap the JSON-RPC message in an SSE `data:` frame.
        foreach (var rawLine in trimmed.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var payload = line["data:".Length..].Trim();
                if (payload.StartsWith('{'))
                {
                    return JsonNode.Parse(payload)!.AsObject();
                }
            }
        }

        throw new Xunit.Sdk.XunitException($"Expected JSON-RPC payload, got: {responseBody}");
    }

    private static GuiSerialAgentService CreateRealGuiAgentService(
        TestEnvironment env,
        SessionWorkspace workspace,
        McpResourceSubscriptionHub hub,
        McpAuditLog auditLog) =>
        new(
            new SingleWorkspaceCoordinator(workspace),
            env.Discovery,
            env.Leases,
            env.McpSettings,
            env.Paths,
            auditLog,
            env.Coordinator,
            new FrameReadQueryEngine(),
            env.Checksums,
            new EmptySequenceDefinitionStore(),
            new WinUiDispatcher(),
            hub,
            new McpHostRoleProvider());

    private sealed class SingleWorkspaceCoordinator(ITabWorkspaceBase tab) : ITabShellCoordinator
    {
        public IReadOnlyList<ITabWorkspaceBase> OpenTabs => new[] { tab };

        public ITabWorkspaceBase? ActiveTab => tab;

        public ISessionWorkspace? ActiveSerialWorkspace => tab as ISessionWorkspace;

        public IMessenger? ActiveTabMessenger => null;

        public event EventHandler? ActiveTabChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? TabsChanged
        {
            add { }
            remove { }
        }

        public Guid CreateSerialTab(bool activate = true) => Guid.Empty;

        public Guid CreateBusMonitorTab(bool activate = true) => Guid.Empty;

        public bool ActivateTab(Guid tabId) => false;

        public Task<bool> RequestCloseTabAsync(Guid tabId) => Task.FromResult(false);
    }

    private sealed class EmptySequenceDefinitionStore : ISequenceDefinitionStore
    {
        public IReadOnlyList<SequenceDefinition> GetAll() => Array.Empty<SequenceDefinition>();

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task UpsertAsync(SequenceDefinition sequence, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task DeleteAsync(string sequenceId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default) =>
            Task.CompletedTask;

        public SequenceDefinition CreateFromQuickCommandGroup(
            QuickCommandGroup group,
            IReadOnlyList<QuickCommand> commands) => throw new NotSupportedException();

        public Task<int> ImportAsync(
            string filePath,
            bool merge = true,
            CancellationToken ct = default) => Task.FromResult(0);

        public Task ExportAsync(
            string filePath,
            string? sequenceId = null,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class DelegateSerialAgentService(
        Func<McpRequestContext, Task<AgentResult<McpDiscoverResult>>> onDiscover) : ISerialAgentService
    {
        public Task<AgentResult<McpDiscoverResult>> DiscoverAsync(
            McpRequestContext context,
            CancellationToken ct = default) => onDiscover(context);

        public Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionAsync(
            McpRequestContext context,
            McpConnectionRequest request,
            CancellationToken ct = default) => Disabled<ConnectionOperationResult>();

        public Task<AgentResult<McpReadResult>> ReadFramesAsync(
            McpRequestContext context,
            McpReadRequest request,
            CancellationToken ct = default) => Disabled<McpReadResult>();

        public Task<AgentResult<McpSendResult>> SendAsync(
            McpRequestContext context,
            McpSendRequest request,
            CancellationToken ct = default) => Disabled<McpSendResult>();

        public Task<AgentResult<McpRunSequenceResult>> RunSequenceAsync(
            McpRequestContext context,
            McpRunSequenceRequest request,
            IProgress<McpSequenceProgress>? progress = null,
            CancellationToken ct = default) => Disabled<McpRunSequenceResult>();

        public Task<AgentResult<McpWaveformSummaryResult>> GetWaveformSummaryAsync(
            McpRequestContext context,
            McpWaveformSummaryRequest request,
            CancellationToken ct = default) => Disabled<McpWaveformSummaryResult>();

        public Task<AgentResult<PinControlResult>> ControlPinsAsync(
            McpRequestContext context,
            McpLineControlRequest request,
            CancellationToken ct = default) => Disabled<PinControlResult>();

        public Task<AgentResult<McpLogResult>> ExecuteLogAsync(
            McpRequestContext context,
            McpLogRequest request,
            CancellationToken ct = default) => Disabled<McpLogResult>();

        public Task<AgentResult<IReadOnlyList<McpPortInfo>>> ReadPortsResourceAsync(
            McpRequestContext context,
            CancellationToken ct = default) => Disabled<IReadOnlyList<McpPortInfo>>();

        public Task<AgentResult<McpDiscoverResult>> ReadSessionsResourceAsync(
            McpRequestContext context,
            CancellationToken ct = default) => Disabled<McpDiscoverResult>();

        public Task<AgentResult<McpReadResult>> ReadRecentResourceAsync(
            McpRequestContext context,
            Guid tabId,
            CancellationToken ct = default) => Disabled<McpReadResult>();

        public Task<AgentResult<McpPromptPayload>> GetPromptAsync(
            McpRequestContext context,
            string promptName,
            Guid tabId,
            string? hint,
            CancellationToken ct = default) => Disabled<McpPromptPayload>();

        private static Task<AgentResult<T>> Disabled<T>() =>
            Task.FromResult(AgentResult<T>.Fail(McpErrorCodes.McpDisabled, "MCP is disabled."));
    }

    private sealed class McpHttpHostHarness : IAsyncDisposable
    {
        private readonly HttpClient _client;
        private readonly McpOperationCoordinator? _ownedCoordinator;

        private McpHttpHostHarness(McpHttpHost host, HttpClient client, McpOperationCoordinator? ownedCoordinator)
        {
            Host = host;
            _client = client;
            _ownedCoordinator = ownedCoordinator;
        }

        public McpHttpHost Host { get; }

        public HttpClient Client => _client;

        public static async Task<McpHttpHostHarness> StartAsync(
            string token,
            ISerialAgentService? agentService = null,
            McpOperationCoordinator? coordinator = null,
            McpResourceSubscriptionHub? subscriptionHub = null,
            Action<string>? onConnectionClosed = null,
            IMcpAuditSink? auditSink = null)
        {
            var port = FindFreePort();
            McpOperationCoordinator? ownedCoordinator = null;
            if (coordinator is null)
            {
                ownedCoordinator = new McpOperationCoordinator();
                coordinator = ownedCoordinator;
            }

            var host = new McpHttpHost(
                agentService ?? new FakeSerialAgentService(),
                coordinator,
                static () => McpOutputMode.Full,
                subscriptionHub,
                defaultMaxReadBytesProvider: null,
                onConnectionClosed: onConnectionClosed,
                auditSink: auditSink);
            await host.StartAsync(port, token);
            Assert.Null(host.LastError);
            Assert.True(host.IsRunning);

            var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = TimeSpan.FromSeconds(15),
            };
            return new McpHttpHostHarness(host, client, ownedCoordinator);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await Host.DisposeAsync();
            _ownedCoordinator?.Dispose();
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
