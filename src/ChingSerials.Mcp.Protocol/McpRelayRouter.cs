using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Newline-delimited JSON-RPC 2.0 router that sits between an AI host's <c>stdio</c> streams and
/// the GUI Named Pipe (Spec 12 §7.3, ADR-0011 §1.3). It answers discovery locally, replays the
/// legacy handshake and active resource subscriptions before forwarding GUI-requiring calls, and
/// converts an upstream disconnect into deterministic <c>GUI_UNAVAILABLE</c> responses while staying alive.
/// </summary>
public sealed partial class McpRelayRouter : IAsyncDisposable
{
    private const string GuiUnavailableCode = "GUI_UNAVAILABLE";
    private const string GuiUnavailableMessage = "Ching Serials restarted; retry.";
    private const string InitializeMethod = "initialize";
    private const string InitializedNotification = "notifications/initialized";

    private static readonly HashSet<string> _guiMethods = new(StringComparer.Ordinal)
    {
        "tools/call",
        "resources/read",
        "prompts/get",
        "resources/subscribe",
        "resources/unsubscribe",
        "subscriptions/listen",
        "completion/complete",
    };

    private readonly McpCatalogSnapshot _catalog;
    private readonly IMcpUpstreamConnector _connector;
    private readonly McpRelayRouterOptions _options;
    private readonly StreamReader _clientReader;
    private readonly BoundedLineReader _clientLineReader;
    private readonly StreamWriter _clientWriter;
    private readonly SemaphoreSlim _clientWriteLock = new(1, 1);
    private readonly SemaphoreSlim _upstreamWriteLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _stateLock = new();

    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _subscribedUris = new(StringComparer.Ordinal);
    private readonly HashSet<string> _replaySubscriptionIds = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _inFlightClientTasks = [];

    private IMcpUpstreamConnection? _upstream;
    private StreamReader? _upstreamReader;
    private StreamWriter? _upstreamWriter;
    private CancellationTokenSource? _upstreamCts;
    private Task? _upstreamLoop;
    private TaskCompletionSource<bool>? _handshakeCompletion;
    private string? _handshakeReservedId;
    private string? _cachedInitializeParams;
    private string? _negotiatedProtocolVersion;
    private bool _legacyHandshakeRequired;
    private bool _upstreamReady;
    private bool _proxyMode;
    private bool _catalogMismatchNotified;
    private bool _disposed;

    public McpRelayRouter(
        McpCatalogSnapshot localCatalog,
        IMcpUpstreamConnector connector,
        Stream clientInput,
        Stream clientOutput,
        McpRelayRouterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(localCatalog);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(clientInput);
        ArgumentNullException.ThrowIfNull(clientOutput);

        _catalog = localCatalog;
        _connector = connector;
        _options = options ?? new McpRelayRouterOptions();

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        _clientReader = new StreamReader(clientInput, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _clientLineReader = new BoundedLineReader(_clientReader);
        _clientWriter = new StreamWriter(clientOutput, encoding, leaveOpen: true)
        {
            AutoFlush = false,
            NewLine = "\n",
        };
    }

    /// <summary>True once the upstream catalog hash differed and list requests are proxied.</summary>
    public bool IsProxyMode
    {
        get
        {
            lock (_stateLock)
            {
                return _proxyMode;
            }
        }
    }

    public int PendingRequestCount
    {
        get
        {
            lock (_stateLock)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>True while a usable upstream (GUI) connection is linked.</summary>
    public bool IsUpstreamConnected => IsUpstreamReady();

    /// <summary>Runs the router until client <c>stdin</c> reaches EOF or the token is cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _disposeCts.Token);
        var token = linked.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _clientLineReader.ReadLineAsync(_options.MaxJsonRpcLineLength, token)
                        .ConfigureAwait(false);
                }
                catch (JsonRpcLineTooLongException ex)
                {
                    // Never buffer an unbounded client line: answer and stop reading this stream.
                    Trace.TraceWarning($"[MCP] Closing the relay: {ex.Message}");
                    try
                    {
                        await WriteClientErrorAsync(
                            null,
                            -32600,
                            ex.Message,
                            data: null,
                            token).ConfigureAwait(false);
                    }
                    catch (Exception writeEx) when (writeEx is IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        // Client already gone.
                    }

                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    await HandleClientLineAsync(line, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            // Client closed its side of the pipe.
        }
        finally
        {
            // Cancel any in-flight GUI connect/launch/handshake immediately on stdin EOF (Spec 12 §2.3).
            await linked.CancelAsync().ConfigureAwait(false);
            await TeardownAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await _disposeCts.CancelAsync().ConfigureAwait(false);
        await TeardownAsync().ConfigureAwait(false);

        _disposeCts.Dispose();
        _clientWriteLock.Dispose();
        _upstreamWriteLock.Dispose();
        _connectLock.Dispose();
        _clientReader.Dispose();
        _clientWriter.Dispose();
    }

    private async Task HandleClientLineAsync(string line, CancellationToken token)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            await WriteClientErrorAsync(null, -32700, "Parse error", data: null, token).ConfigureAwait(false);
            return;
        }

        if (node is not JsonObject message)
        {
            await WriteClientErrorAsync(null, -32600, "Invalid Request", data: null, token).ConfigureAwait(false);
            return;
        }

        var method = TryGetString(message["method"]);
        var id = message["id"];

        if (method is null)
        {
            await WriteClientErrorAsync(id, -32600, "Invalid Request", data: null, token).ConfigureAwait(false);
            return;
        }

        if (id is null)
        {
            await HandleClientNotificationAsync(method, message, token).ConfigureAwait(false);
            return;
        }

        var requestVersion = TryGetRequestProtocolVersion(message);
        if (requestVersion is not null && !IsSupportedVersion(requestVersion))
        {
            await WriteUnsupportedVersionAsync(id, token).ConfigureAwait(false);
            return;
        }

        switch (method)
        {
            case InitializeMethod:
                await HandleInitializeAsync(message, id, token).ConfigureAwait(false);
                return;

            case "server/discover":
                if (IsProxyMode)
                {
                    DispatchGuiRequest(message, id, method, token);
                }
                else
                {
                    await WriteLocalResultAsync(id, BuildDiscoverResult(), modern: true, cacheable: true, token)
                        .ConfigureAwait(false);
                }

                return;

            case "ping":
                await WriteLocalResultAsync(id, new JsonObject(), IsModern(message), cacheable: false, token)
                    .ConfigureAwait(false);
                return;

            case "tools/list":
                await HandleListRequestAsync(message, id, BuildToolsResult, token).ConfigureAwait(false);
                return;

            case "resources/list":
                await HandleListRequestAsync(message, id, BuildResourcesResult, token).ConfigureAwait(false);
                return;

            case "resources/templates/list":
                await HandleListRequestAsync(message, id, BuildResourceTemplatesResult, token).ConfigureAwait(false);
                return;

            case "prompts/list":
                await HandleListRequestAsync(message, id, BuildPromptsResult, token).ConfigureAwait(false);
                return;
        }

        if (_guiMethods.Contains(method))
        {
            DispatchGuiRequest(message, id, method, token);
            return;
        }

        await ForwardOrRejectAsync(message, id, method, token).ConfigureAwait(false);
    }

    private void TrackSubscriptionMutation(string method, JsonObject message)
    {
        if (!string.Equals(method, "resources/subscribe", StringComparison.Ordinal)
            && !string.Equals(method, "resources/unsubscribe", StringComparison.Ordinal))
        {
            return;
        }

        var uri = TryGetString(message["params"]?["uri"]);
        if (string.IsNullOrWhiteSpace(uri))
        {
            return;
        }

        lock (_stateLock)
        {
            if (string.Equals(method, "resources/subscribe", StringComparison.Ordinal))
            {
                _subscribedUris.Add(uri);
            }
            else
            {
                _subscribedUris.Remove(uri);
            }
        }
    }

    private void DispatchGuiRequest(JsonObject message, JsonNode id, string method, CancellationToken token)
    {
        // Dispatch off the stdin read loop so stdin EOF cancels an in-flight GUI connect/launch promptly.
        Task? task = null;
        task = Task.Run(
            async () =>
            {
                try
                {
                    await ForwardGuiRequestAsync(message, id, method, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Client disconnected or router torn down.
                }
                catch (IOException)
                {
                    // Client stream closed.
                }
                catch (Exception ex)
                {
                    // Backstop: never let a client request hang unanswered.
                    await WriteUnexpectedFailureAsync(id, method, ex, token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_stateLock)
                    {
                        if (task is not null)
                        {
                            _inFlightClientTasks.Remove(task);
                        }
                    }
                }
            },
            CancellationToken.None);

        lock (_stateLock)
        {
            if (!task.IsCompleted)
            {
                _inFlightClientTasks.Add(task);
            }
        }
    }

    private async Task HandleClientNotificationAsync(string method, JsonObject message, CancellationToken token)
    {
        switch (method)
        {
            case InitializedNotification:
                // The relay synthesizes notifications/initialized on the upstream handshake.
                return;

            case "notifications/cancelled":
                // Drop the tracked request so a later upstream disconnect cannot emit a stale
                // GUI_UNAVAILABLE response for a request the client already cancelled.
                if (message["params"]?["requestId"] is { } cancelledId)
                {
                    lock (_stateLock)
                    {
                        _pending.Remove(IdKey(cancelledId));
                    }
                }

                if (IsUpstreamReady())
                {
                    await WriteUpstreamAsync(message, token).ConfigureAwait(false);
                }

                return;

            default:
                if (IsUpstreamReady())
                {
                    await WriteUpstreamAsync(message, token).ConfigureAwait(false);
                }

                return;
        }
    }

    private async Task HandleInitializeAsync(JsonObject message, JsonNode id, CancellationToken token)
    {
        var parameters = message["params"] as JsonObject;
        var requested = TryGetString(parameters?["protocolVersion"]);

        if (requested is null || !IsSupportedVersion(requested))
        {
            await WriteUnsupportedVersionAsync(id, token).ConfigureAwait(false);
            return;
        }

        lock (_stateLock)
        {
            _negotiatedProtocolVersion = requested;
            _legacyHandshakeRequired = !string.Equals(
                requested,
                McpRelayRouterOptions.ModernProtocolVersion,
                StringComparison.Ordinal);
            _cachedInitializeParams = parameters?.ToJsonString();
        }

        var result = new JsonObject
        {
            ["protocolVersion"] = requested,
            ["capabilities"] = BuildCapabilities(),
            ["serverInfo"] = BuildServerInfo(),
            ["instructions"] = _catalog.ServerInstructions,
        };

        await WriteLocalResultAsync(id, result, IsModern(message), cacheable: false, token).ConfigureAwait(false);
    }

    private async Task HandleListRequestAsync(
        JsonObject message,
        JsonNode id,
        Func<JsonObject> localResultFactory,
        CancellationToken token)
    {
        if (IsProxyMode)
        {
            DispatchGuiRequest(message, id, TryGetString(message["method"]) ?? string.Empty, token);
            return;
        }

        await WriteLocalResultAsync(id, localResultFactory(), IsModern(message), cacheable: true, token)
            .ConfigureAwait(false);
    }

    private async Task ForwardOrRejectAsync(
        JsonObject message,
        JsonNode id,
        string method,
        CancellationToken token)
    {
        if (IsUpstreamReady())
        {
            DispatchGuiRequest(message, id, method, token);
            return;
        }

        await WriteClientErrorAsync(
            id,
            -32601,
            $"Method not found: {method}",
            data: null,
            token).ConfigureAwait(false);
    }

    private async Task ForwardGuiRequestAsync(
        JsonObject message,
        JsonNode id,
        string method,
        CancellationToken token)
    {
        try
        {
            if (!await EnsureUpstreamReadyAsync(token).ConfigureAwait(false))
            {
                if (!token.IsCancellationRequested)
                {
                    await WriteGuiUnavailableAsync(id, method, token).ConfigureAwait(false);
                }

                return;
            }

            TrackSubscriptionMutation(method, message);

            lock (_stateLock)
            {
                _pending[IdKey(id)] = new PendingRequest(method, id.DeepClone());
            }

            try
            {
                await WriteUpstreamAsync(message, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                lock (_stateLock)
                {
                    _pending.Remove(IdKey(id));
                }

                if (!token.IsCancellationRequested)
                {
                    await WriteGuiUnavailableAsync(id, method, token).ConfigureAwait(false);
                }
            }
        }
        catch (McpRelayUpstreamException ex)
        {
            // Structured connector failure (MCP_DISABLED, auto-launch disabled, integrity
            // mismatch, ...): surface the connector's exact code and message.
            lock (_stateLock)
            {
                _pending.Remove(IdKey(id));
            }

            await DropUpstreamAsync().ConfigureAwait(false);
            if (!token.IsCancellationRequested)
            {
                await WriteUpstreamErrorAsync(id, method, ex.ErrorCode, ex.Message, token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or router torn down.
        }
        catch (Exception ex)
        {
            // Any unexpected failure must still produce a JSON-RPC error instead of leaving the
            // client waiting forever (for example a connector throwing a non-structured exception).
            await WriteUnexpectedFailureAsync(id, method, ex, token).ConfigureAwait(false);
        }
    }

    private async Task WriteUnexpectedFailureAsync(
        JsonNode id,
        string method,
        Exception exception,
        CancellationToken token)
    {
        lock (_stateLock)
        {
            _pending.Remove(IdKey(id));
        }

        Trace.TraceError($"[MCP] GUI request '{method}' failed unexpectedly: {exception}");

        if (token.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await WriteClientErrorAsync(id, -32603, "Internal error", data: null, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client is already gone; nothing left to answer.
        }
    }

    private bool IsModern(JsonObject message)
    {
        if (TryGetRequestProtocolVersion(message) is { } requestVersion)
        {
            return string.Equals(
                requestVersion,
                McpRelayRouterOptions.ModernProtocolVersion,
                StringComparison.Ordinal);
        }

        lock (_stateLock)
        {
            return string.Equals(
                _negotiatedProtocolVersion,
                McpRelayRouterOptions.ModernProtocolVersion,
                StringComparison.Ordinal);
        }
    }

    private bool IsSupportedVersion(string version) =>
        _catalog.SupportedProtocolVersions.Contains(version, StringComparer.Ordinal);

    private bool IsUpstreamReady()
    {
        lock (_stateLock)
        {
            return _upstreamReady && _upstreamWriter is not null;
        }
    }

    private static string? TryGetRequestProtocolVersion(JsonObject message)
    {
        var parameters = message["params"] as JsonObject;
        return TryGetString(parameters?["_meta"]?[McpRelayRouterOptions.ProtocolVersionMetaKey])
            ?? TryGetString(message["_meta"]?[McpRelayRouterOptions.ProtocolVersionMetaKey]);
    }

    private static string? TryGetString(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static string IdKey(JsonNode id) => id.ToJsonString();

    private sealed record PendingRequest(string Method, JsonNode Id);
}
