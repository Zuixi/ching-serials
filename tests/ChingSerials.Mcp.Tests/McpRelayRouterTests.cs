using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpRelayRouterTests
{
    private const string ModernVersion = TestCatalog.ModernVersion;
    private const string LegacyVersion = TestCatalog.LegacyVersion;
    private const string ProtocolVersionKey = McpRelayRouterOptions.ProtocolVersionMetaKey;
    private const string CatalogHashKey = McpRelayRouterOptions.CatalogHashMetaKey;

    [Fact]
    public async Task LocalDiscoveryAndListMethods_AreAnsweredWithoutConnectingUpstream()
    {
        var catalog = TestCatalog.Create();
        await using var harness = RelayHarness.Create(catalog);

        var discover = await SendModernAsync(harness, 1, "server/discover");
        var discoverResult = discover["result"]!.AsObject();
        Assert.Equal("complete", discoverResult["resultType"]!.GetValue<string>());
        Assert.Equal(catalog.CatalogHash, discoverResult["_meta"]?[CatalogHashKey]?.GetValue<string>()
            ?? discoverResult["serverInfo"]!["_meta"]![CatalogHashKey]!.GetValue<string>());

        foreach (var method in new[]
        {
            "tools/list",
            "resources/list",
            "resources/templates/list",
            "prompts/list",
        })
        {
            var response = await SendModernAsync(harness, 2, method);
            var result = response["result"]!.AsObject();
            Assert.Equal("complete", result["resultType"]!.GetValue<string>());
            Assert.True(result.ContainsKey("ttlMs"));
            Assert.Equal("private", result["cacheScope"]!.GetValue<string>());
        }

        var ping = await SendModernAsync(harness, 3, "ping");
        Assert.Equal("complete", ping["result"]!["resultType"]!.GetValue<string>());

        Assert.Equal(0, harness.Connector.ConnectCount);
    }

    [Fact]
    public async Task LocalToolsList_LegacyEra_HasNoModernResultFields()
    {
        await using var harness = RelayHarness.Create();

        await harness.SendRequestAsync(1, "tools/list");
        var response = await harness.Client.ReadRequiredAsync();

        var result = response["result"]!.AsObject();
        Assert.False(result.ContainsKey("resultType"));
        Assert.False(result.ContainsKey("ttlMs"));
        Assert.Equal(2, result["tools"]!.AsArray().Count);
        Assert.Equal(0, harness.Connector.ConnectCount);
    }

    [Fact]
    public async Task UnsupportedProtocolVersion_ReturnsMinus32022WithSupportedList()
    {
        await using var harness = RelayHarness.Create();

        await harness.SendRequestAsync(
            1,
            "initialize",
            new JsonObject
            {
                ["protocolVersion"] = "1999-01-01",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
            });

        var response = await harness.Client.ReadRequiredAsync();
        var error = response["error"]!.AsObject();

        Assert.Equal(-32022, error["code"]!.GetValue<int>());
        var supported = error["data"]!["supported"]!.AsArray()
            .Select(static node => node!.GetValue<string>())
            .ToArray();
        Assert.Contains(LegacyVersion, supported);
        Assert.Contains(ModernVersion, supported);
    }

    [Fact]
    public async Task UnsupportedModernMetadataVersion_ReturnsMinus32022()
    {
        await using var harness = RelayHarness.Create();

        await harness.SendRequestAsync(
            1,
            "tools/list",
            new JsonObject
            {
                ["_meta"] = new JsonObject { [ProtocolVersionKey] = "1999-01-01" },
            });

        var response = await harness.Client.ReadRequiredAsync();
        Assert.Equal(-32022, response["error"]!["code"]!.GetValue<int>());
        Assert.NotNull(response["error"]!["data"]!["supported"]);
    }

    [Fact]
    public async Task LegacyInitialize_IsReplayedWithReservedIdBeforeForwardingFirstGuiCall()
    {
        var catalog = TestCatalog.Create();
        var events = new ConcurrentQueue<string>();
        string? initializeParameters = null;

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);

                var initialize = await server.ReadRequiredAsync();
                events.Enqueue("initialize:" + initialize["id"]!.GetValue<string>());
                initializeParameters = initialize["params"]!["protocolVersion"]!.GetValue<string>();
                await server.SendAsync(InitializeResponse(initialize["id"], catalog.CatalogHash));

                var initialized = await server.ReadRequiredAsync();
                events.Enqueue(initialized["method"]!.GetValue<string>());

                var call = await server.ReadRequiredAsync();
                events.Enqueue("forward:" + call["method"]!.GetValue<string>());
                await server.SendAsync(ToolSuccessResponse(call["id"], "pong"));
            });

        await SendLegacyInitializeAsync(harness);

        await harness.SendRequestAsync(2, "tools/call", ToolCallParameters("serial_read"));
        var response = await harness.Client.ReadRequiredAsync();

        Assert.Equal("pong", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(1, harness.Connector.ConnectCount);
        Assert.Equal(LegacyVersion, initializeParameters);

        var recorded = events.ToArray();
        Assert.Equal(3, recorded.Length);
        Assert.StartsWith("initialize:cs-relay-init-", recorded[0], StringComparison.Ordinal);
        Assert.Equal("notifications/initialized", recorded[1]);
        Assert.Equal("forward:tools/call", recorded[2]);
    }

    [Fact]
    public async Task AfterUpstreamDisconnect_NextGuiCallReconnectsAndReplaysLegacyHandshake()
    {
        var catalog = TestCatalog.Create();
        var handshakeIds = new ConcurrentQueue<string>();
        var connectionCount = 0;

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                var number = Interlocked.Increment(ref connectionCount);
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);

                var initialize = await server.ReadRequiredAsync();
                handshakeIds.Enqueue(initialize["id"]!.GetValue<string>());
                await server.SendAsync(InitializeResponse(initialize["id"], catalog.CatalogHash));
                _ = await server.ReadRequiredAsync(); // notifications/initialized

                var call = await server.ReadRequiredAsync();
                await server.SendAsync(ToolSuccessResponse(call["id"], $"conn-{number}"));

                connection.DisconnectFromServer();
            });

        await SendLegacyInitializeAsync(harness);

        await harness.SendRequestAsync(2, "tools/call", ToolCallParameters("serial_read"));
        var first = await harness.Client.ReadRequiredAsync();
        Assert.Equal("conn-1", first["result"]!["content"]![0]!["text"]!.GetValue<string>());

        await WaitUntilAsync(() => !harness.Router.IsUpstreamConnected, TimeSpan.FromSeconds(5));

        await harness.SendRequestAsync(3, "tools/call", ToolCallParameters("serial_read"));
        var second = await harness.Client.ReadRequiredAsync();
        Assert.Equal("conn-2", second["result"]!["content"]![0]!["text"]!.GetValue<string>());

        Assert.Equal(2, harness.Connector.ConnectCount);
        Assert.Equal(2, handshakeIds.Count);
        Assert.All(handshakeIds, id => Assert.StartsWith("cs-relay-init-", id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PendingRequests_GetGuiUnavailableOnDisconnect_AndRelayStaysAlive()
    {
        var catalog = TestCatalog.Create();

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);
                var initialize = await server.ReadRequiredAsync();
                await server.SendAsync(InitializeResponse(initialize["id"], catalog.CatalogHash));
                _ = await server.ReadRequiredAsync(); // notifications/initialized

                _ = await server.ReadRequiredAsync(); // tools/call
                _ = await server.ReadRequiredAsync(); // resources/read
                connection.DisconnectFromServer();
            });

        await SendLegacyInitializeAsync(harness);

        await harness.SendRequestAsync(10, "tools/call", ToolCallParameters("serial_read"));
        await harness.SendRequestAsync(
            11,
            "resources/read",
            new JsonObject { ["uri"] = "serial://ports" });

        var messages = await ReadUntilAsync(harness, 2, TimeSpan.FromSeconds(5));
        var callResponse = messages.Single(message => message["id"] is JsonValue value && value.GetValue<int>() == 10);
        var readResponse = messages.Single(message => message["id"] is JsonValue value && value.GetValue<int>() == 11);

        Assert.True(callResponse["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "GUI_UNAVAILABLE",
            callResponse["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.Equal(
            "GUI_UNAVAILABLE",
            readResponse["error"]!["data"]!["error_code"]!.GetValue<string>());
        Assert.Equal(-32603, readResponse["error"]!["code"]!.GetValue<int>());

        // The relay stays alive: a local method still answers.
        await harness.SendRequestAsync(12, "ping");
        var ping = await harness.Client.ReadRequiredAsync();
        Assert.True(ping.ContainsKey("result"));
    }

    [Fact]
    public async Task CatalogHashSkew_EmitsListChangedAndProxiesSubsequentLists()
    {
        var catalog = TestCatalog.Create();

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);
                var initialize = await server.ReadRequiredAsync();
                await server.SendAsync(InitializeResponse(initialize["id"], "mismatched-catalog-hash"));
                _ = await server.ReadRequiredAsync(); // notifications/initialized

                var call = await server.ReadRequiredAsync();
                await server.SendAsync(ToolSuccessResponse(call["id"], "ok"));

                var list = await server.ReadRequiredAsync();
                await server.SendAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = list["id"]!.DeepClone(),
                        ["result"] = new JsonObject
                        {
                            ["tools"] = new JsonArray(
                                new JsonObject { ["name"] = "proxied_tool" }),
                        },
                    });
            });

        await SendLegacyInitializeAsync(harness);

        await harness.SendRequestAsync(2, "tools/call", ToolCallParameters("serial_read"));

        var notifications = new List<JsonObject>();
        JsonObject? callResponse = null;
        for (var index = 0; index < 2; index++)
        {
            var message = await harness.Client.ReadRequiredAsync();
            if (message.ContainsKey("id"))
            {
                callResponse = message;
            }
            else
            {
                notifications.Add(message);
            }
        }

        Assert.Contains(
            notifications,
            message => message["method"]!.GetValue<string>() == "notifications/tools/list_changed");
        Assert.NotNull(callResponse);
        Assert.True(harness.Router.IsProxyMode);

        await harness.SendRequestAsync(3, "tools/list", new JsonObject());
        var listResponse = await harness.Client.ReadRequiredAsync();
        Assert.Equal(
            "proxied_tool",
            listResponse["result"]!["tools"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ModernClient_ForwardsGuiCallsVerbatimWithoutInitializeReplay()
    {
        var catalog = TestCatalog.Create();
        string? firstMethod = null;

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);
                var call = await server.ReadRequiredAsync();
                firstMethod = call["method"]!.GetValue<string>();
                await server.SendAsync(ToolSuccessResponse(call["id"], "modern-ok"));
            });

        await harness.SendRequestAsync(
            1,
            "tools/call",
            new JsonObject
            {
                ["name"] = "serial_read",
                ["arguments"] = new JsonObject(),
                ["_meta"] = new JsonObject { [ProtocolVersionKey] = ModernVersion },
            });

        var response = await harness.Client.ReadRequiredAsync();

        Assert.Equal("modern-ok", response["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("tools/call", firstMethod);
        Assert.Equal(1, harness.Connector.ConnectCount);
    }

    [Fact]
    public async Task ClientStdinEof_StopsTheRelayPromptly()
    {
        await using var harness = RelayHarness.Create();

        await harness.SendRequestAsync(1, "ping");
        _ = await harness.Client.ReadRequiredAsync();

        var stopwatch = Stopwatch.StartNew();
        harness.CloseClientInput();
        await harness.RunTask.WaitAsync(TimeSpan.FromSeconds(2));
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(200),
            $"Relay took {stopwatch.ElapsedMilliseconds} ms to stop on stdin EOF.");
    }

    [Fact]
    public async Task StructuredUpstreamFailure_PropagatesVerbatimForToolCallsAndResources()
    {
        const string message = "MCP is disabled in Ching Serials settings.";
        await using var harness = RelayHarness.Create();
        harness.Connector.ConnectException = new McpRelayUpstreamException("MCP_DISABLED", message);

        await harness.SendRequestAsync(1, "tools/call", ToolCallParameters("serial_read"));
        var toolResponse = await harness.Client.ReadRequiredAsync();

        Assert.True(toolResponse["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "MCP_DISABLED",
            toolResponse["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.Equal(
            message,
            toolResponse["result"]!["structuredContent"]!["message"]!.GetValue<string>());
        var textPayload = JsonNode.Parse(
            toolResponse["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("MCP_DISABLED", textPayload["error_code"]!.GetValue<string>());
        Assert.Equal(message, textPayload["message"]!.GetValue<string>());

        await harness.SendRequestAsync(
            2,
            "resources/read",
            new JsonObject { ["uri"] = "serial://ports" });
        var readResponse = await harness.Client.ReadRequiredAsync();

        Assert.Equal(-32603, readResponse["error"]!["code"]!.GetValue<int>());
        Assert.Equal(message, readResponse["error"]!["message"]!.GetValue<string>());
        Assert.Equal(
            "MCP_DISABLED",
            readResponse["error"]!["data"]!["error_code"]!.GetValue<string>());
        Assert.False(harness.Router.IsUpstreamConnected);
    }

    [Fact]
    public async Task Capabilities_AdvertiseResourcesSubscribeTrueAndListChangedFalse()
    {
        await using var harness = RelayHarness.Create();

        await harness.SendRequestAsync(
            20,
            "initialize",
            new JsonObject
            {
                ["protocolVersion"] = LegacyVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "relay-test", ["version"] = "1.0" },
            });
        var initialize = await harness.Client.ReadRequiredAsync();
        var initializeResources = initialize["result"]!["capabilities"]!["resources"]!;
        Assert.True(initializeResources["subscribe"]!.GetValue<bool>());
        Assert.False(initializeResources["listChanged"]!.GetValue<bool>());
        Assert.True(initialize["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());

        await harness.SendRequestAsync(
            21,
            "server/discover",
            new JsonObject
            {
                ["_meta"] = new JsonObject { [ProtocolVersionKey] = ModernVersion },
            });
        var discover = await harness.Client.ReadRequiredAsync();
        var discoverResources = discover["result"]!["capabilities"]!["resources"]!;
        Assert.True(discoverResources["subscribe"]!.GetValue<bool>());
        Assert.False(discoverResources["listChanged"]!.GetValue<bool>());
    }

    [Fact]
    public async Task HandshakeError_FailsCleanlyWithoutSendingInitializedNotification()
    {
        var catalog = TestCatalog.Create();
        var unexpectedAfterError = new ConcurrentQueue<string>();

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);
                var initialize = await server.ReadRequiredAsync();
                await server.SendAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = initialize["id"]!.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32603, ["message"] = "boom" },
                    });

                var next = await server.ReadAsync(timeoutMs: 2_000);
                if (next is not null)
                {
                    unexpectedAfterError.Enqueue(
                        next["method"]?.GetValue<string>() ?? "<no-method>");
                }
            });

        await SendLegacyInitializeAsync(harness);
        await harness.SendRequestAsync(2, "tools/call", ToolCallParameters("serial_read"));

        var response = await harness.Client.ReadRequiredAsync();

        Assert.True(response["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "GUI_UNAVAILABLE",
            response["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.True(unexpectedAfterError.IsEmpty);
        Assert.False(harness.Router.IsUpstreamConnected);
        Assert.Equal(1, harness.Connector.ConnectCount);

        // The relay remains alive after the failed handshake.
        await harness.SendRequestAsync(3, "ping");
        var ping = await harness.Client.ReadRequiredAsync();
        Assert.True(ping.ContainsKey("result"));
    }

    [Fact]
    public async Task OversizedClientLine_ReturnsInvalidRequestAndStopsReading()
    {
        await using var harness = RelayHarness.Create(
            options: new McpRelayRouterOptions { MaxJsonRpcLineLength = 64 });

        await harness.Client.SendRawAsync(new string('x', 512));

        var response = await harness.Client.ReadRequiredAsync();
        Assert.Equal(-32600, response["error"]!["code"]!.GetValue<int>());
        Assert.Equal(0, harness.Connector.ConnectCount);

        // The reader stops instead of buffering an unbounded line.
        await harness.RunTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task UnexpectedConnectorFailure_ReturnsInternalErrorAndRemovesPending()
    {
        await using var harness = RelayHarness.Create();
        harness.Connector.ConnectException = new InvalidOperationException("connector boom");

        await harness.SendRequestAsync(1, "tools/call", ToolCallParameters("serial_read"));

        var response = await harness.Client.ReadRequiredAsync();
        Assert.Equal(-32603, response["error"]!["code"]!.GetValue<int>());
        Assert.Equal(0, harness.Router.PendingRequestCount);
    }

    [Fact]
    public async Task CancelledNotification_RemovesPendingSoDisconnectEmitsNoStaleError()
    {
        var catalog = TestCatalog.Create();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);
                var initialize = await server.ReadRequiredAsync();
                await server.SendAsync(InitializeResponse(initialize["id"], catalog.CatalogHash));
                _ = await server.ReadRequiredAsync(); // notifications/initialized
                _ = await server.ReadRequiredAsync(); // tools/call (never answered)
                await release.Task;
                connection.DisconnectFromServer();
            });

        await SendLegacyInitializeAsync(harness);
        await harness.SendRequestAsync(7, "tools/call", ToolCallParameters("serial_read"));
        await WaitUntilAsync(() => harness.Router.PendingRequestCount == 1, TimeSpan.FromSeconds(5));

        await harness.Client.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/cancelled",
                ["params"] = new JsonObject { ["requestId"] = 7, ["reason"] = "user" },
            });

        await WaitUntilAsync(() => harness.Router.PendingRequestCount == 0, TimeSpan.FromSeconds(5));
        release.TrySetResult();

        JsonObject? stale = null;
        try
        {
            stale = await harness.Client.ReadAsync(600);
        }
        catch (OperationCanceledException)
        {
            // No response within the window is the expected outcome.
        }

        Assert.Null(stale);
        Assert.Equal(0, harness.Router.PendingRequestCount);
    }

    [Fact]
    public async Task HungUpstreamDisconnect_FailsOutPendingCallsWithin250Ms()
    {
        var catalog = TestCatalog.Create();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = RelayHarness.Create(
            catalog,
            async connection =>
            {
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);
                var initialize = await server.ReadRequiredAsync();
                await server.SendAsync(InitializeResponse(initialize["id"], catalog.CatalogHash));
                _ = await server.ReadRequiredAsync(); // notifications/initialized
                _ = await server.ReadRequiredAsync(); // tools/call
                await Task.Delay(20);
                connection.DisconnectFromServer(); // EOF without a response
                disconnected.TrySetResult();
            });

        await SendLegacyInitializeAsync(harness);
        await harness.SendRequestAsync(20, "tools/call", ToolCallParameters("serial_read"));
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopwatch = Stopwatch.StartNew();
        var response = await harness.Client.ReadRequiredAsync();
        stopwatch.Stop();

        Assert.True(response["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            "GUI_UNAVAILABLE",
            response["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.True(
            stopwatch.ElapsedMilliseconds < 250,
            $"Pending call took {stopwatch.ElapsedMilliseconds} ms to fail out.");
    }

    private static async Task<JsonObject> SendModernAsync(
        RelayHarness harness,
        long id,
        string method)
    {
        await harness.SendRequestAsync(
            id,
            method,
            new JsonObject
            {
                ["_meta"] = new JsonObject { [ProtocolVersionKey] = ModernVersion },
            });

        return await harness.Client.ReadRequiredAsync();
    }

    private static async Task SendLegacyInitializeAsync(RelayHarness harness)
    {
        await harness.SendRequestAsync(
            1,
            "initialize",
            new JsonObject
            {
                ["protocolVersion"] = LegacyVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "relay-test", ["version"] = "1.0" },
            });

        var response = await harness.Client.ReadRequiredAsync();
        Assert.True(response.ContainsKey("result"));

        await harness.Client.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            });
    }

    private static JsonObject ToolCallParameters(string toolName) =>
        new()
        {
            ["name"] = toolName,
            ["arguments"] = new JsonObject(),
        };

    private static JsonObject InitializeResponse(JsonNode? id, string catalogHash) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = new JsonObject
            {
                ["protocolVersion"] = LegacyVersion,
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = "ChingSerials",
                    ["version"] = "2.1.0",
                    ["_meta"] = new JsonObject { [CatalogHashKey] = catalogHash },
                },
            },
        };

    private static JsonObject ToolSuccessResponse(JsonNode? id, string text) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = new JsonObject
            {
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = text }),
                ["isError"] = false,
            },
        };

    private static async Task<List<JsonObject>> ReadUntilAsync(
        RelayHarness harness,
        int responseCount,
        TimeSpan timeout)
    {
        var messages = new List<JsonObject>();
        var responses = 0;
        var deadline = DateTime.UtcNow + timeout;

        while (responses < responseCount)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException(
                    $"Expected {responseCount} responses but saw {responses}.");
            }

            var message = await harness.Client.ReadRequiredAsync((int)remaining.TotalMilliseconds);
            messages.Add(message);
            if (message.ContainsKey("id"))
            {
                responses++;
            }
        }

        return messages;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not met before the timeout.");
            }

            await Task.Delay(25);
        }
    }
}
