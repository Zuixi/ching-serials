using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChingSerials.Mcp.Protocol;

public sealed partial class McpRelayRouter
{
    private async Task<bool> EnsureUpstreamReadyAsync(CancellationToken token)
    {
        if (IsUpstreamReady())
        {
            return true;
        }

        try
        {
            await _connectLock.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (IsUpstreamReady())
            {
                return true;
            }

            await ConnectUpstreamAsync(token).ConfigureAwait(false);

            if (!IsLegacyHandshakeRequired())
            {
                lock (_stateLock)
                {
                    _upstreamReady = true;
                }

                await ReplaySubscriptionsAsync(token).ConfigureAwait(false);
                return true;
            }

            if (!await ReplayLegacyHandshakeAsync(token).ConfigureAwait(false))
            {
                return await DropUpstreamAndFailAsync().ConfigureAwait(false);
            }

            await ReplaySubscriptionsAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (McpRelayUpstreamException)
        {
            // A structured connector failure: never leave a partially linked upstream behind.
            await DropUpstreamAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException
            or OperationCanceledException
            or TimeoutException
            or ObjectDisposedException)
        {
            await DropUpstreamAsync().ConfigureAwait(false);
            return false;
        }
        finally
        {
            try
            {
                _connectLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently.
            }
        }
    }

    private async Task ConnectUpstreamAsync(CancellationToken token)
    {
        var connection = await _connector.ConnectAsync(token).ConfigureAwait(false);
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var reader = new StreamReader(connection.Input, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var writer = new StreamWriter(connection.Output, encoding, leaveOpen: true)
        {
            AutoFlush = false,
            NewLine = "\n",
        };

        var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);

        lock (_stateLock)
        {
            _upstream = connection;
            _upstreamReader = reader;
            _upstreamWriter = writer;
            _upstreamCts = upstreamCts;
            _upstreamReady = false;
            _upstreamLoop = Task.Run(
                () => PumpUpstreamAsync(connection, reader, upstreamCts.Token),
                CancellationToken.None);
        }
    }

    private async Task<bool> ReplayLegacyHandshakeAsync(CancellationToken token)
    {
        var reservedId = _options.RelayReservedIdPrefix + Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_stateLock)
        {
            _handshakeReservedId = reservedId;
            _handshakeCompletion = completion;
        }

        var parameters = ParseCachedInitializeParams() ?? new JsonObject
        {
            ["protocolVersion"] = _negotiatedProtocolVersion
                ?? (_catalog.SupportedProtocolVersions.Count > 0
                    ? _catalog.SupportedProtocolVersions[^1]
                    : McpRelayRouterOptions.ModernProtocolVersion),
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "ching-serials-relay", ["version"] = "1.0" },
        };

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = reservedId,
            ["method"] = InitializeMethod,
            ["params"] = parameters,
        };

        await WriteUpstreamAsync(request, token).ConfigureAwait(false);

        try
        {
            return await completion.Task
                .WaitAsync(_options.HandshakeTimeout, token)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ReplaySubscriptionsAsync(CancellationToken token)
    {
        string[] uris;
        lock (_stateLock)
        {
            if (_subscribedUris.Count == 0)
            {
                return;
            }

            uris = [.. _subscribedUris];
        }

        foreach (var uri in uris)
        {
            var replayId = _options.RelayReservedIdPrefix + "sub-" + Guid.NewGuid().ToString("N");
            lock (_stateLock)
            {
                _replaySubscriptionIds.Add(replayId);
            }

            var message = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = replayId,
                ["method"] = "resources/subscribe",
                ["params"] = new JsonObject
                {
                    ["uri"] = uri,
                },
            };

            try
            {
                await WriteUpstreamAsync(message, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                lock (_stateLock)
                {
                    _replaySubscriptionIds.Remove(replayId);
                }

                Trace.TraceWarning($"[MCP] Unable to replay resource subscription '{uri}': {ex.Message}");
                break;
            }
        }
    }

    private async Task PumpUpstreamAsync(
        IMcpUpstreamConnection connection,
        StreamReader reader,
        CancellationToken token)
    {
        try
        {
            var lineReader = new BoundedLineReader(reader);
            while (!token.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await lineReader.ReadLineAsync(_options.MaxJsonRpcLineLength, token)
                        .ConfigureAwait(false);
                }
                catch (JsonRpcLineTooLongException ex)
                {
                    // Treat an oversized upstream frame as a broken GUI connection; the finally
                    // block fails every pending request with GUI_UNAVAILABLE.
                    Trace.TraceWarning($"[MCP] Dropping the GUI upstream: {ex.Message}");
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

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (node is JsonObject message)
                {
                    await HandleUpstreamMessageAsync(message, token).ConfigureAwait(false);
                }
            }
        }
        catch (IOException)
        {
            // Upstream pipe broken.
        }
        catch (ObjectDisposedException)
        {
            // Normal teardown.
        }
        finally
        {
            await OnUpstreamDisconnectedAsync(connection).ConfigureAwait(false);
        }
    }

    private async Task HandleUpstreamMessageAsync(JsonObject message, CancellationToken token)
    {
        var id = message["id"];
        if (id is null)
        {
            // Server notification: pass through to the client unchanged.
            await WriteClientAsync(message, token).ConfigureAwait(false);
            return;
        }

        var key = IdKey(id);
        var stringId = TryGetString(id);
        string? reservedId;
        var isReplaySubscriptionResponse = false;
        lock (_stateLock)
        {
            reservedId = _handshakeReservedId;
            if (stringId is not null)
            {
                isReplaySubscriptionResponse = _replaySubscriptionIds.Remove(stringId);
            }
        }

        if (isReplaySubscriptionResponse)
        {
            return;
        }

        if (reservedId is not null && string.Equals(stringId, reservedId, StringComparison.Ordinal))
        {
            await CompleteHandshakeAsync(message, token).ConfigureAwait(false);
            return;
        }

        if (message["method"] is not null)
        {
            // A server-initiated request: forward verbatim.
            await WriteClientAsync(message, token).ConfigureAwait(false);
            return;
        }

        var catalogHash = ExtractCatalogHash(message);
        if (catalogHash is not null && !IsCatalogHashEqual(catalogHash))
        {
            await EnableProxyModeAsync(token).ConfigureAwait(false);
        }

        lock (_stateLock)
        {
            _pending.Remove(key);
        }

        await WriteClientAsync(message, token).ConfigureAwait(false);
    }

    private async Task CompleteHandshakeAsync(JsonObject message, CancellationToken token)
    {
        if (message["error"] is not null)
        {
            // The host rejected the replayed initialize: fail the handshake without sending
            // notifications/initialized or marking the connection ready.
            lock (_stateLock)
            {
                _handshakeCompletion?.TrySetResult(false);
                _handshakeCompletion = null;
                _handshakeReservedId = null;
            }

            return;
        }

        var catalogHash = ExtractCatalogHash(message);
        var shouldProxy = catalogHash is not null && !IsCatalogHashEqual(catalogHash);

        // Replay notifications/initialized before any forwarded client request reaches the host.
        try
        {
            await WriteUpstreamAsync(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = InitializedNotification,
                },
                token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Trace.TraceWarning($"[MCP] Unable to replay notifications/initialized: {ex.Message}");
            lock (_stateLock)
            {
                _handshakeCompletion?.TrySetResult(false);
                _handshakeCompletion = null;
                _handshakeReservedId = null;
            }

            return;
        }

        lock (_stateLock)
        {
            _upstreamReady = true;
        }

        if (shouldProxy)
        {
            await EnableProxyModeAsync(token).ConfigureAwait(false);
        }

        lock (_stateLock)
        {
            _handshakeCompletion?.TrySetResult(true);
            _handshakeCompletion = null;
            _handshakeReservedId = null;
        }
    }

    private async Task OnUpstreamDisconnectedAsync(IMcpUpstreamConnection connection)
    {
        List<PendingRequest> pending;
        TaskCompletionSource<bool>? handshake;
        StreamReader? reader = null;
        StreamWriter? writer = null;
        CancellationTokenSource? cts = null;
        var isCurrentConnection = false;

        lock (_stateLock)
        {
            // A newer connection may already have replaced this one (disconnect racing a
            // reconnect); only the current connection may mutate shared state.
            if (ReferenceEquals(_upstream, connection))
            {
                isCurrentConnection = true;
                _upstreamReady = false;
                _upstream = null;
                reader = _upstreamReader;
                writer = _upstreamWriter;
                cts = _upstreamCts;
                _upstreamReader = null;
                _upstreamWriter = null;
                _upstreamCts = null;
                _upstreamLoop = null;
                handshake = _handshakeCompletion;
                _handshakeCompletion = null;
                _handshakeReservedId = null;
                _replaySubscriptionIds.Clear();
                pending = _pending.Values.ToList();
                _pending.Clear();
            }
            else
            {
                handshake = null;
                pending = [];
            }
        }

        if (!isCurrentConnection)
        {
            await DisposeConnectionAsync(connection).ConfigureAwait(false);
            return;
        }

        handshake?.TrySetResult(false);

        foreach (var request in pending)
        {
            try
            {
                await WriteGuiUnavailableAsync(request.Id, request.Method, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The client may already be gone.
            }
        }

        DisposeUpstreamIo(reader, writer, cts);
        await DisposeConnectionAsync(connection).ConfigureAwait(false);
    }

    private static void DisposeUpstreamIo(
        StreamReader? reader,
        StreamWriter? writer,
        CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        cts?.Dispose();

        try
        {
            reader?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Best effort.
        }

        try
        {
            writer?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Best effort.
        }
    }

    private static async Task DisposeConnectionAsync(IMcpUpstreamConnection connection)
    {
        try
        {
            await connection.DisposeAsync().AsTask()
                .WaitAsync(TimeSpan.FromMilliseconds(250))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException
            or IOException
            or ObjectDisposedException
            or OperationCanceledException)
        {
            // Best effort.
        }
    }

    private async Task DropUpstreamAsync()
    {
        IMcpUpstreamConnection? connection;
        StreamReader? reader;
        StreamWriter? writer;
        CancellationTokenSource? cts;
        Task? upstreamLoop;
        TaskCompletionSource<bool>? handshake;

        lock (_stateLock)
        {
            connection = _upstream;
            reader = _upstreamReader;
            writer = _upstreamWriter;
            cts = _upstreamCts;
            upstreamLoop = _upstreamLoop;
            handshake = _handshakeCompletion;
            _upstream = null;
            _upstreamReader = null;
            _upstreamWriter = null;
            _upstreamCts = null;
            _upstreamLoop = null;
            _upstreamReady = false;
            _handshakeCompletion = null;
            _handshakeReservedId = null;
            _replaySubscriptionIds.Clear();
        }

        handshake?.TrySetResult(false);
        DisposeUpstreamIo(reader, writer, cts);

        if (connection is not null)
        {
            await DisposeConnectionAsync(connection).ConfigureAwait(false);
        }

        if (upstreamLoop is not null)
        {
            try
            {
                await upstreamLoop.WaitAsync(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Best effort.
            }
        }
    }

    private async Task<bool> DropUpstreamAndFailAsync()
    {
        await DropUpstreamAsync().ConfigureAwait(false);
        return false;
    }

    private async Task TeardownAsync()
    {
        try
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        TaskCompletionSource<bool>? handshake;
        IMcpUpstreamConnection? connection;
        StreamReader? reader;
        StreamWriter? writer;
        CancellationTokenSource? cts;
        Task? upstreamLoop;
        Task[] clientTasks;

        lock (_stateLock)
        {
            handshake = _handshakeCompletion;
            connection = _upstream;
            reader = _upstreamReader;
            writer = _upstreamWriter;
            cts = _upstreamCts;
            upstreamLoop = _upstreamLoop;
            clientTasks = [.. _inFlightClientTasks];
            _handshakeCompletion = null;
            _handshakeReservedId = null;
            _pending.Clear();
            _replaySubscriptionIds.Clear();
            _upstream = null;
            _upstreamReader = null;
            _upstreamWriter = null;
            _upstreamCts = null;
            _upstreamLoop = null;
            _upstreamReady = false;
        }

        handshake?.TrySetResult(false);
        DisposeUpstreamIo(reader, writer, cts);

        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync().AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(40))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
            {
                // The relay must return promptly on stdin EOF.
            }
        }

        var drainTasks = new List<Task>(clientTasks.Length + 1);
        drainTasks.AddRange(clientTasks);
        if (upstreamLoop is not null)
        {
            drainTasks.Add(upstreamLoop);
        }

        if (drainTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(drainTasks)
                    .WaitAsync(TimeSpan.FromMilliseconds(60))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Best effort bounded drain so relay exits promptly on stdin EOF (Spec 12 §2.3).
            }
        }
    }

    private bool IsLegacyHandshakeRequired()
    {
        lock (_stateLock)
        {
            return _legacyHandshakeRequired;
        }
    }

    private bool IsCatalogHashEqual(string catalogHash)
    {
        lock (_stateLock)
        {
            return string.Equals(catalogHash, _catalog.CatalogHash, StringComparison.Ordinal);
        }
    }

    private JsonObject? ParseCachedInitializeParams()
    {
        string? raw;
        lock (_stateLock)
        {
            raw = _cachedInitializeParams;
        }

        if (raw is null)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(raw) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractCatalogHash(JsonObject message)
    {
        var result = message["result"] as JsonObject;
        return TryGetString(result?["_meta"]?[McpRelayRouterOptions.CatalogHashMetaKey])
            ?? TryGetString(result?["serverInfo"]?["_meta"]?[McpRelayRouterOptions.CatalogHashMetaKey])
            ?? TryGetString(message["_meta"]?[McpRelayRouterOptions.CatalogHashMetaKey]);
    }
}
