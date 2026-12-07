using System.Text.Json;
using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Builds a fully wired <see cref="McpServerOptions"/> for every transport: the Named Pipe host,
/// the opt-in Streamable HTTP host and the <c>--headless</c> stdio host (Spec 12 §7, ADR-0011 §1).
/// The static catalog is the single source of tool/resource/prompt metadata, so the relay's local
/// answers and the live server's <c>*/list</c> results are identical.
/// </summary>
public static class McpServerOptionsFactory
{
    private static readonly McpMessageFilter _catalogHashOutgoingFilter =
        static next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result })
            {
                if (result["_meta"] is not JsonObject meta)
                {
                    meta = new JsonObject();
                    result["_meta"] = meta;
                }

                meta[McpCatalog.CatalogHashMetaKey] = McpCatalog.Default.CatalogHash;
            }

            await next(context, cancellationToken).ConfigureAwait(false);
        };

    /// <summary>Creates server options backed by <paramref name="agentService"/>.</summary>
    public static McpServerOptions Create(
        ISerialAgentService agentService,
        McpServerHostConfig? config = null)
    {
        var wiring = CreateWiring(agentService, config);
        var options = new McpServerOptions();
        wiring.Configure(options, populateTools: true);
        return options;
    }

    internal static McpServerWiring CreateWiring(
        ISerialAgentService agentService,
        McpServerHostConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(agentService);

        config ??= new McpServerHostConfig();

#pragma warning disable CA2000 // The hub outlives this method and is owned by the host/session.
        var subscriptionHub = config.SubscriptionHub
            ?? new McpResourceSubscriptionHub(config.SubscriptionDebounce, config.TimeProvider);
#pragma warning restore CA2000
        var contextResolver = config.RequestContextResolver ?? new McpRequestContextResolver(config);
        var outputModeProvider = config.OutputModeProvider ?? (() => config.OutputMode);
        var handlers = new McpToolHandlers(
            agentService,
            contextResolver,
            outputModeProvider,
            config.DefaultMaxReadBytesProvider);
        var fallbackSessionId = config.ConnectionId ?? $"mcp-session-{Guid.NewGuid():N}";
        var serverVersion = config.ServerVersion ?? McpCatalog.ServerVersion;

        var tools = new McpServerTool[McpCatalog.ToolDescriptors.Count];
        for (var i = 0; i < McpCatalog.ToolDescriptors.Count; i++)
        {
            var descriptor = McpCatalog.ToolDescriptors[i];
            tools[i] = McpServerTool.Create(
                descriptor.Method,
                _ => handlers,
                McpCatalog.CreateToolOptions(descriptor));
        }

        return new McpServerWiring(
            agentService,
            subscriptionHub,
            contextResolver,
            fallbackSessionId,
            serverVersion,
            tools);
    }

    internal sealed class McpServerWiring(
        ISerialAgentService agentService,
        McpResourceSubscriptionHub subscriptionHub,
        IMcpRequestContextResolver contextResolver,
        string fallbackSessionId,
        string serverVersion,
        McpServerTool[] tools)
    {
        public IReadOnlyList<McpServerTool> Tools => tools;

        /// <summary>
        /// Configures a fresh <see cref="McpServerOptions"/> instance in place so every session or
        /// stateless HTTP request owns isolated mutable <c>Filters</c>, <c>Handlers</c>,
        /// <c>Capabilities</c>, and <c>ToolCollection</c> instances.
        /// </summary>
        public void Configure(McpServerOptions target, bool populateTools)
        {
            ArgumentNullException.ThrowIfNull(target);

            target.ServerInfo = new Implementation
            {
                Name = McpCatalog.ServerName,
                Version = serverVersion,
            };
            target.ServerInstructions = McpCatalog.ServerInstructions;
            target.Capabilities = new ServerCapabilities
            {
                Tools = new ToolsCapability { ListChanged = true },
                Resources = new ResourcesCapability { Subscribe = true, ListChanged = false },
                Prompts = new PromptsCapability { ListChanged = true },
                Completions = new CompletionsCapability(),
            };

            if (populateTools)
            {
                var collection = new McpServerPrimitiveCollection<McpServerTool>();
                foreach (var tool in tools)
                {
                    collection.Add(tool);
                }

                target.ToolCollection = collection;
            }

            var targetHandlers = target.Handlers;
            targetHandlers.ListResourcesHandler = static (_, _) => ValueTask.FromResult(
                new ListResourcesResult { Resources = [.. McpCatalog.Resources] });
            targetHandlers.ListResourceTemplatesHandler = static (_, _) => ValueTask.FromResult(
                new ListResourceTemplatesResult { ResourceTemplates = [.. McpCatalog.ResourceTemplates] });
            targetHandlers.ListPromptsHandler = static (_, _) => ValueTask.FromResult(
                new ListPromptsResult { Prompts = [.. McpCatalog.Prompts] });
            targetHandlers.ReadResourceHandler = (request, cancellationToken) =>
                ReadResourceAsync(agentService, contextResolver, request, cancellationToken);
            targetHandlers.GetPromptHandler = (request, cancellationToken) =>
                GetPromptAsync(agentService, contextResolver, request, cancellationToken);
            targetHandlers.SubscribeToResourcesHandler = (request, _) =>
                SubscribeAsync(subscriptionHub, fallbackSessionId, request);
            targetHandlers.UnsubscribeFromResourcesHandler = (request, _) =>
                UnsubscribeAsync(subscriptionHub, fallbackSessionId, request);
            targetHandlers.SubscriptionsListenHandler = (request, cancellationToken) =>
                ListenSubscriptionsAsync(subscriptionHub, request, cancellationToken);

            target.Filters.Message.OutgoingFilters.Add(_catalogHashOutgoingFilter);
        }
    }

    private static string ResolveSubscriptionSessionId(McpServer? server, string fallbackSessionId) =>
        !string.IsNullOrWhiteSpace(server?.SessionId) ? server.SessionId : fallbackSessionId;

    private static async ValueTask<EmptyResult> ListenSubscriptionsAsync(
        McpResourceSubscriptionHub hub,
        RequestContext<SubscriptionsListenRequestParams> request,
        CancellationToken cancellationToken)
    {
        var uris = request.Params?.Notifications?.ResourceSubscriptions;
        var registered = new List<string>();
        if (uris is not null)
        {
            foreach (var uri in uris)
            {
                if (string.IsNullOrEmpty(uri) || !McpResourceSubscriptionHub.IsSubscribable(uri))
                {
                    throw new McpProtocolException(
                        $"Resource '{uri}' does not support subscriptions.",
                        McpErrorCode.InvalidParams);
                }

                registered.Add(uri);
            }
        }

        var listenSessionId = $"listen-{Guid.NewGuid():N}";
        var server = request.Server;
        try
        {
            foreach (var uri in registered)
            {
                hub.Subscribe(
                    listenSessionId,
                    uri,
                    (changedUri, ct) =>
                        server.SendNotificationAsync(
                            NotificationMethods.ResourceUpdatedNotification,
                            new ResourceUpdatedNotificationParams { Uri = changedUri },
                            McpJsonUtilities.DefaultOptions,
                            ct));
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Client closed the subscriptions/listen stream.
            }
        }
        finally
        {
            hub.RemoveSession(listenSessionId);
        }

        return new EmptyResult();
    }

    private static async ValueTask<ReadResourceResult> ReadResourceAsync(
        ISerialAgentService agentService,
        IMcpRequestContextResolver contextResolver,
        RequestContext<ReadResourceRequestParams> request,
        CancellationToken cancellationToken)
    {
        var uri = request.Params?.Uri;
        if (string.IsNullOrEmpty(uri))
        {
            throw new McpProtocolException("A resource uri is required.", McpErrorCode.InvalidParams);
        }

        var context = contextResolver.Resolve();

        if (string.Equals(uri, McpCatalog.PortsUri, StringComparison.Ordinal))
        {
            var result = await agentService.ReadPortsResourceAsync(context, cancellationToken).ConfigureAwait(false);
            return BuildResourceResult(uri, RequireSuccess(result));
        }

        if (string.Equals(uri, McpCatalog.SessionsUri, StringComparison.Ordinal))
        {
            var result = await agentService.ReadSessionsResourceAsync(context, cancellationToken).ConfigureAwait(false);
            return BuildResourceResult(uri, RequireSuccess(result));
        }

        if (!TryParseRecentUri(uri, out var tabId))
        {
            throw new McpProtocolException(
                $"Unknown resource uri '{uri}'.",
                McpErrorCode.InvalidParams);
        }

        var recent = await agentService.ReadRecentResourceAsync(context, tabId, cancellationToken).ConfigureAwait(false);
        return BuildResourceResult(uri, RequireSuccess(recent));
    }

    private static async ValueTask<GetPromptResult> GetPromptAsync(
        ISerialAgentService agentService,
        IMcpRequestContextResolver contextResolver,
        RequestContext<GetPromptRequestParams> request,
        CancellationToken cancellationToken)
    {
        var name = request.Params?.Name;
        if (string.IsNullOrEmpty(name))
        {
            throw new McpProtocolException("A prompt name is required.", McpErrorCode.InvalidParams);
        }

        var arguments = request.Params?.Arguments;
        var tabId = RequireTabIdArgument(arguments);
        var hintKey = name switch
        {
            McpCatalog.DiagnoseBootLogPrompt => "mcu_hint",
            McpCatalog.AnalyzeHexProtocolPrompt => "protocol_hint",
            _ => null,
        };

        if (hintKey is null)
        {
            throw new McpProtocolException($"Unknown prompt '{name}'.", McpErrorCode.InvalidParams);
        }

        var hint = TryGetArgument(arguments, hintKey);

        var result = await agentService
            .GetPromptAsync(contextResolver.Resolve(), name, tabId, hint, cancellationToken)
            .ConfigureAwait(false);

        var payload = RequireSuccess(result);

        return new GetPromptResult
        {
            Description = payload.Description,
            Messages =
            [
                .. payload.Messages.Select(static message => new PromptMessage
                {
                    Role = string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                        ? Role.Assistant
                        : Role.User,
                    Content = new TextContentBlock { Text = message.Text },
                }),
            ],
        };
    }

    private static ValueTask<EmptyResult> SubscribeAsync(
        McpResourceSubscriptionHub hub,
        string fallbackSessionId,
        RequestContext<SubscribeRequestParams> request)
    {
        var uri = request.Params?.Uri;
        if (string.IsNullOrEmpty(uri) || !McpResourceSubscriptionHub.IsSubscribable(uri))
        {
            throw new McpProtocolException(
                $"Resource '{uri}' does not support subscriptions.",
                McpErrorCode.InvalidParams);
        }

        var server = request.Server;
        var sessionId = ResolveSubscriptionSessionId(server, fallbackSessionId);
        hub.Subscribe(
            sessionId,
            uri,
            (changedUri, cancellationToken) =>
                server.SendNotificationAsync(
                    NotificationMethods.ResourceUpdatedNotification,
                    new ResourceUpdatedNotificationParams { Uri = changedUri },
                    McpJsonUtilities.DefaultOptions,
                    cancellationToken));

        return ValueTask.FromResult(new EmptyResult());
    }

    private static ValueTask<EmptyResult> UnsubscribeAsync(
        McpResourceSubscriptionHub hub,
        string fallbackSessionId,
        RequestContext<UnsubscribeRequestParams> request)
    {
        var uri = request.Params?.Uri;
        if (string.IsNullOrEmpty(uri))
        {
            throw new McpProtocolException("A resource uri is required.", McpErrorCode.InvalidParams);
        }

        var sessionId = ResolveSubscriptionSessionId(request.Server, fallbackSessionId);
        hub.Unsubscribe(sessionId, uri);
        return ValueTask.FromResult(new EmptyResult());
    }

    private static ReadResourceResult BuildResourceResult<T>(string uri, T payload)
    {
        var json = JsonSerializer.Serialize(payload, McpProtocolJson.Options);

        return new ReadResourceResult
        {
            Contents =
            [
                new TextResourceContents
                {
                    Uri = uri,
                    MimeType = "application/json",
                    Text = json,
                },
            ],
        };
    }

    private static T RequireSuccess<T>(AgentResult<T> result)
    {
        if (result.Success && result.Value is not null)
        {
            return result.Value;
        }

        throw new McpProtocolException(
            $"{result.ErrorCode}: {result.Message ?? result.ErrorCode}",
            result.ErrorCode == McpErrorCodes.InvalidArgument || result.ErrorCode == McpErrorCodes.TabNotFound
                ? McpErrorCode.InvalidParams
                : McpErrorCode.InternalError);
    }

    private static Guid RequireTabIdArgument(IDictionary<string, JsonElement>? arguments)
    {
        var raw = TryGetArgument(arguments, "tab_id");
        if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw, out var tabId))
        {
            throw new McpProtocolException(
                "The 'tab_id' prompt argument must be a valid UUID.",
                McpErrorCode.InvalidParams);
        }

        return tabId;
    }

    private static string? TryGetArgument(IDictionary<string, JsonElement>? arguments, string name)
    {
        if (arguments is null || !arguments.TryGetValue(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static bool TryParseRecentUri(string uri, out Guid tabId)
    {
        tabId = default;

        const string prefix = "serial://sessions/";
        const string suffix = "/recent";

        if (!uri.StartsWith(prefix, StringComparison.Ordinal) ||
            !uri.EndsWith(suffix, StringComparison.Ordinal) ||
            uri.Length <= prefix.Length + suffix.Length)
        {
            return false;
        }

        var raw = uri[prefix.Length..^suffix.Length];
        return Guid.TryParse(Uri.UnescapeDataString(raw), out tabId);
    }
}
