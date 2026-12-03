using System.Diagnostics;
using System.Text.Json.Nodes;

namespace ChingSerials.Mcp.Protocol;

public sealed partial class McpRelayRouter
{
    private async Task WriteLocalResultAsync(
        JsonNode id,
        JsonObject result,
        bool modern,
        bool cacheable,
        CancellationToken token)
    {
        if (modern)
        {
            result["resultType"] = "complete";
            if (cacheable)
            {
                result["ttlMs"] = _options.CacheTtlMs;
                result["cacheScope"] = "private";
            }
        }

        await WriteClientAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["result"] = result,
            },
            token).ConfigureAwait(false);
    }

    private async Task WriteUnsupportedVersionAsync(JsonNode id, CancellationToken token)
    {
        var supported = new JsonArray(
            _catalog.SupportedProtocolVersions
                .Select(static version => (JsonNode?)JsonValue.Create(version))
                .ToArray());

        await WriteClientErrorAsync(
            id,
            -32022,
            "Unsupported protocol version",
            new JsonObject { ["supported"] = supported },
            token).ConfigureAwait(false);
    }

    private async Task WriteGuiUnavailableAsync(JsonNode id, string method, CancellationToken token)
    {
        if (string.Equals(method, "tools/call", StringComparison.Ordinal))
        {
            var payload = new JsonObject
            {
                ["error_code"] = GuiUnavailableCode,
                ["message"] = GuiUnavailableMessage,
            };

            await WriteClientAsync(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(
                            new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = payload.ToJsonString(),
                            }),
                        ["structuredContent"] = payload,
                        ["isError"] = true,
                    },
                },
                token).ConfigureAwait(false);
            return;
        }

        await WriteClientErrorAsync(
            id,
            -32603,
            "Internal error",
            new JsonObject { ["error_code"] = GuiUnavailableCode },
            token).ConfigureAwait(false);
    }

    /// <summary>
    /// Projects a structured upstream failure (<see cref="McpRelayUpstreamException"/>) verbatim:
    /// tool calls receive an <c>isError</c> result, other GUI methods a JSON-RPC <c>-32603</c>
    /// whose <c>data.error_code</c> carries the connector's code.
    /// </summary>
    private async Task WriteUpstreamErrorAsync(
        JsonNode id,
        string method,
        string errorCode,
        string message,
        CancellationToken token)
    {
        if (string.Equals(method, "tools/call", StringComparison.Ordinal))
        {
            var payload = new JsonObject
            {
                ["error_code"] = errorCode,
                ["message"] = message,
            };

            await WriteClientAsync(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(
                            new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = payload.ToJsonString(),
                            }),
                        ["structuredContent"] = payload,
                        ["isError"] = true,
                    },
                },
                token).ConfigureAwait(false);
            return;
        }

        await WriteClientErrorAsync(
            id,
            -32603,
            message,
            new JsonObject { ["error_code"] = errorCode },
            token).ConfigureAwait(false);
    }

    private async Task WriteClientErrorAsync(
        JsonNode? id,
        int code,
        string message,
        JsonNode? data,
        CancellationToken token)
    {
        var error = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        };

        if (data is not null)
        {
            error["data"] = data;
        }

        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = error,
        };

        await WriteClientAsync(response, token).ConfigureAwait(false);
    }

    private async Task WriteClientAsync(JsonObject message, CancellationToken token)
    {
        try
        {
            await _clientWriteLock.WaitAsync(token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await _clientWriter.WriteLineAsync(message.ToJsonString().AsMemory(), token).ConfigureAwait(false);
            await _clientWriter.FlushAsync(token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Client went away.
        }
        finally
        {
            try
            {
                _clientWriteLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently.
            }
        }
    }

    private async Task WriteUpstreamAsync(JsonObject message, CancellationToken token)
    {
        StreamWriter? writer;
        lock (_stateLock)
        {
            writer = _upstreamWriter;
        }

        if (writer is null)
        {
            throw new IOException("No MCP upstream connection is available.");
        }

        await _upstreamWriteLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(message.ToJsonString().AsMemory(), token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _upstreamWriteLock.Release();
        }
    }

    private async Task EnableProxyModeAsync(CancellationToken token)
    {
        lock (_stateLock)
        {
            if (_catalogMismatchNotified)
            {
                return;
            }

            _catalogMismatchNotified = true;
            _proxyMode = true;
        }

        Trace.TraceWarning("[MCP] Upstream catalog hash differs; relay switched to proxy mode.");
        await WriteClientAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/tools/list_changed",
            },
            token).ConfigureAwait(false);
    }

    private JsonObject BuildDiscoverResult() =>
        new()
        {
            ["serverInfo"] = BuildServerInfo(),
            ["capabilities"] = BuildCapabilities(),
            ["instructions"] = _catalog.ServerInstructions,
            ["supportedVersions"] = new JsonArray(
                _catalog.SupportedProtocolVersions
                    .Select(static version => (JsonNode?)JsonValue.Create(version))
                    .ToArray()),
            ["_meta"] = new JsonObject
            {
                [McpRelayRouterOptions.CatalogHashMetaKey] = _catalog.CatalogHash,
            },
        };

    private JsonObject BuildServerInfo() =>
        new()
        {
            ["name"] = _catalog.ServerName,
            ["version"] = _catalog.ServerVersion,
            ["_meta"] = new JsonObject
            {
                [McpRelayRouterOptions.CatalogHashMetaKey] = _catalog.CatalogHash,
            },
        };

    private static JsonObject BuildCapabilities() =>
        new()
        {
            ["tools"] = new JsonObject { ["listChanged"] = true },
            ["resources"] = new JsonObject { ["subscribe"] = true, ["listChanged"] = false },
            ["prompts"] = new JsonObject { ["listChanged"] = true },
            ["completions"] = new JsonObject(),
        };

    private JsonObject BuildToolsResult() =>
        new() { ["tools"] = CloneArray(_catalog.Tools) };

    private JsonObject BuildResourcesResult() =>
        new() { ["resources"] = CloneArray(_catalog.Resources) };

    private JsonObject BuildResourceTemplatesResult() =>
        new() { ["resourceTemplates"] = CloneArray(_catalog.ResourceTemplates) };

    private JsonObject BuildPromptsResult() =>
        new() { ["prompts"] = CloneArray(_catalog.Prompts) };

    private static JsonArray CloneArray(IReadOnlyList<JsonNode> nodes) =>
        new(nodes.Select(static node => node.DeepClone()).ToArray());
}
