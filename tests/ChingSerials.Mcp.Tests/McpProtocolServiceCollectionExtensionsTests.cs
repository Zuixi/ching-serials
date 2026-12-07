using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpProtocolServiceCollectionExtensionsTests
{
    [Fact]
    public void AddChingSerialsMcpProtocol_ResolvesSharedOptionsAndHub()
    {
        var services = new ServiceCollection();
        services.AddChingSerialsMcpProtocol(new FakeSerialAgentService());

        using var provider = services.BuildServiceProvider();

        var hub = provider.GetRequiredService<McpResourceSubscriptionHub>();
        Assert.Same(hub, provider.GetRequiredService<McpResourceSubscriptionHub>());

        var options = provider.GetRequiredService<McpServerOptions>();
        Assert.Same(options, provider.GetRequiredService<McpServerOptions>());
        Assert.Equal(McpCatalog.ServerName, options.ServerInfo!.Name);
        Assert.Equal(McpCatalog.ServerVersion, options.ServerInfo.Version);
        Assert.Equal(McpCatalog.ServerInstructions, options.ServerInstructions);
        Assert.Equal(8, options.ToolCollection!.Count);
        Assert.Equal(
            McpCatalog.Tools.Select(static tool => tool.Name),
            options.ToolCollection.Select(static tool => tool.ProtocolTool.Name));
    }

    [Fact]
    public void AddChingSerialsMcpProtocol_HonorsInjectedHubAndResolver()
    {
        var hub = new McpResourceSubscriptionHub();
        var resolver = new McpRequestContextResolver(
            new McpServerHostConfig
            {
                Transport = McpTransportKind.StreamableHttp,
                ConnectionId = "di-connection",
            });

        var services = new ServiceCollection();
        services.AddChingSerialsMcpProtocol(
            new FakeSerialAgentService(),
            new McpServerHostConfig { ConnectionId = "di-connection", SubscriptionHub = hub });

        services.AddSingleton<IMcpRequestContextResolver>(resolver);

        using var provider = services.BuildServiceProvider();
        Assert.Same(hub, provider.GetRequiredService<McpResourceSubscriptionHub>());
        Assert.Same(resolver, provider.GetRequiredService<IMcpRequestContextResolver>());
        Assert.Equal("di-connection", resolver.Resolve().ConnectionId);
    }

    [Fact]
    public void AddChingSerialsMcpServer_ProducesIsolatedOptionsPerFactoryCall_WhileReusingTools()
    {
        var services = new ServiceCollection();
        services.AddChingSerialsMcpServer(new FakeSerialAgentService());

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IOptionsFactory<McpServerOptions>>();

        var first = factory.Create(Options.DefaultName);
        var second = factory.Create(Options.DefaultName);

        Assert.NotSame(first, second);
        Assert.NotSame(first.Filters, second.Filters);
        Assert.NotSame(first.Handlers, second.Handlers);
        Assert.NotSame(first.Capabilities, second.Capabilities);
        Assert.NotSame(first.ToolCollection, second.ToolCollection);

        Assert.NotNull(first.ToolCollection);
        Assert.NotNull(second.ToolCollection);
        Assert.Equal(8, first.ToolCollection.Count);
        Assert.Equal(
            McpCatalog.Tools.Select(static tool => tool.Name),
            first.ToolCollection.Select(static tool => tool.ProtocolTool.Name));
        Assert.Equal(
            first.ToolCollection.Select(static tool => tool.ProtocolTool.Name),
            second.ToolCollection.Select(static tool => tool.ProtocolTool.Name));

        // Immutable McpServerTool instances are shared across options without sharing mutable collections.
        foreach (var (tool1, tool2) in first.ToolCollection.Zip(second.ToolCollection))
        {
            Assert.Same(tool1, tool2);
        }

        Assert.Single(first.Filters.Message.OutgoingFilters);
        Assert.Single(second.Filters.Message.OutgoingFilters);

#pragma warning disable MCPEXP002 // Verify isolation of the SDK's CallToolWithAlternateFilters list directly.
        first.Filters.Request.CallToolWithAlternateFilters.Insert(
            0,
            static (ctx, next, ct) => next(ctx, ct));
        Assert.Single(first.Filters.Request.CallToolWithAlternateFilters);
        Assert.Empty(second.Filters.Request.CallToolWithAlternateFilters);
#pragma warning restore MCPEXP002
    }
}
