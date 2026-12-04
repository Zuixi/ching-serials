using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpRequestContextResolverTests
{
    [Fact]
    public void AmbientPipeContext_WinsOverTheConfiguredFactory()
    {
        var resolver = new McpRequestContextResolver(
            new McpServerHostConfig
            {
                RequestContextFactory = static () => new McpRequestContext(
                    McpTransportKind.StreamableHttp,
                    "factory-context",
                    ClientProcessId: null,
                    IsHttp: true),
            });

        using (McpConnectionContextAccessor.Push(new McpConnectionContext("pipe-7", 4242)))
        {
            var context = resolver.Resolve();

            Assert.Equal(McpTransportKind.NamedPipe, context.Transport);
            Assert.Equal("pipe-7", context.ConnectionId);
            Assert.Equal(4242, context.ClientProcessId);
            Assert.False(context.IsHttp);
        }

        // Leaving the push restores the configured fallback.
        Assert.Equal("factory-context", resolver.Resolve().ConnectionId);
    }

    [Fact]
    public void FactoryTakesPrecedenceOverStaticConfiguration()
    {
        var resolver = new McpRequestContextResolver(
            new McpServerHostConfig
            {
                Transport = McpTransportKind.StreamableHttp,
                ConnectionId = "static-connection",
                RequestContextFactory = static () => new McpRequestContext(
                    McpTransportKind.HeadlessStdio,
                    "headless-1",
                    ClientProcessId: 9,
                    IsHttp: false),
            });

        var context = resolver.Resolve();

        Assert.Equal(McpTransportKind.HeadlessStdio, context.Transport);
        Assert.Equal("headless-1", context.ConnectionId);
        Assert.Equal(9, context.ClientProcessId);
    }

    [Fact]
    public void StaticConfiguration_IsTheFinalFallback()
    {
        var resolver = new McpRequestContextResolver(
            new McpServerHostConfig
            {
                Transport = McpTransportKind.StreamableHttp,
                ConnectionId = "http-9",
            });

        var context = resolver.Resolve();

        Assert.Equal(McpTransportKind.StreamableHttp, context.Transport);
        Assert.Equal("http-9", context.ConnectionId);
        Assert.True(context.IsHttp);
    }

    [Fact]
    public void UnconfiguredConnectionId_UsesTheLocalDefault()
    {
        var context = new McpRequestContextResolver(new McpServerHostConfig()).Resolve();

        Assert.Equal(McpTransportKind.NamedPipe, context.Transport);
        Assert.Equal("mcp-local", context.ConnectionId);
        Assert.False(context.IsHttp);
    }
}
