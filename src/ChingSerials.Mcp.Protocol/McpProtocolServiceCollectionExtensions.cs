using ChingSerials.Core.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Server;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// DI helpers used by <c>ChingSerials.Mcp</c> (<c>--headless</c>), <c>ChingSerials.App</c> (pipe and
/// HTTP hosts) and integration tests so every transport builds the same server options.
/// </summary>
public static class McpProtocolServiceCollectionExtensions
{
    /// <summary>
    /// Registers the MCP protocol services: the static catalog-backed options factory, the shared
    /// subscription hub and the request-context resolver (Spec 12 §7).
    /// </summary>
    public static IServiceCollection AddChingSerialsMcpProtocol(
        this IServiceCollection services,
        ISerialAgentService agentService,
        McpServerHostConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(agentService);

        services.TryAddSingleton(agentService);
        services.TryAddSingleton(config ?? new McpServerHostConfig());

        services.TryAddSingleton<McpResourceSubscriptionHub>(
            static provider =>
            {
                var hostConfig = provider.GetRequiredService<McpServerHostConfig>();
                return hostConfig.SubscriptionHub
                    ?? new McpResourceSubscriptionHub(hostConfig.SubscriptionDebounce, hostConfig.TimeProvider);
            });

        services.TryAddSingleton<IMcpRequestContextResolver>(
            static provider =>
            {
                var hostConfig = provider.GetRequiredService<McpServerHostConfig>();
                return hostConfig.RequestContextResolver ?? new McpRequestContextResolver(hostConfig);
            });

        services.TryAddSingleton<McpServerOptions>(
            static provider =>
            {
                var hostConfig = provider.GetRequiredService<McpServerHostConfig>();
                return McpServerOptionsFactory.Create(
                    provider.GetRequiredService<ISerialAgentService>(),
                    hostConfig with
                    {
                        SubscriptionHub = provider.GetRequiredService<McpResourceSubscriptionHub>(),
                        RequestContextResolver = provider.GetRequiredService<IMcpRequestContextResolver>(),
                    });
            });

        return services;
    }

    /// <summary>
    /// Registers the MCP server with DI using per-instance <see cref="McpServerOptions"/> configuration
    /// and reusable immutable <see cref="McpServerTool"/> singletons. Every
    /// <c>IOptionsFactory&lt;McpServerOptions&gt;.Create</c> call (such as per stateful HTTP session or
    /// stateless <c>2026-07-28</c> request) receives isolated mutable <c>Filters</c>, <c>Handlers</c>,
    /// <c>Capabilities</c>, and <c>ToolCollection</c> instances.
    /// </summary>
    public static IMcpServerBuilder AddChingSerialsMcpServer(
        this IServiceCollection services,
        ISerialAgentService agentService,
        McpServerHostConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(agentService);

        var wiring = McpServerOptionsFactory.CreateWiring(agentService, config);
        return services
            .AddMcpServer(options => wiring.Configure(options, populateTools: false))
            .WithTools(wiring.Tools);
    }
}
