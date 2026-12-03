using ChingSerials.Core.Mcp;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Resolves the transport identity of the MCP call currently executing. The pipe host flows an
/// ambient <see cref="McpConnectionContext"/>; HTTP and headless hosts supply an
/// <see cref="McpServerHostConfig.RequestContextFactory"/> instead (Spec 12 §7.1/§7.5).
/// </summary>
public interface IMcpRequestContextResolver
{
    McpRequestContext Resolve();
}

/// <summary>
/// Default resolver: prefers the ambient pipe connection, then the host-supplied factory, then the
/// static host configuration so every transport (Pipe, HTTP, Headless, in-memory tests) produces an
/// accurate <see cref="McpRequestContext"/> (ADR-0011 §2.5).
/// </summary>
public sealed class McpRequestContextResolver : IMcpRequestContextResolver
{
    private readonly McpServerHostConfig _config;

    public McpRequestContextResolver(McpServerHostConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
    }

    public McpRequestContext Resolve()
    {
        if (McpConnectionContextAccessor.Current is { } ambient)
        {
            return new McpRequestContext(
                McpTransportKind.NamedPipe,
                ambient.ConnectionId,
                ambient.ClientProcessId,
                IsHttp: false);
        }

        if (_config.RequestContextFactory is { } factory)
        {
            var context = factory();
            ArgumentNullException.ThrowIfNull(context);
            return context;
        }

        var transport = _config.Transport;
        return new McpRequestContext(
            transport,
            _config.ConnectionId ?? "mcp-local",
            _config.ClientProcessId,
            IsHttp: transport == McpTransportKind.StreamableHttp);
    }
}

/// <summary>Host-specific wiring for <see cref="McpServerOptionsFactory"/> (Spec 12 §7).</summary>
public sealed record McpServerHostConfig
{
    /// <summary>Transport that carries calls served by these options.</summary>
    public McpTransportKind Transport { get; init; } = McpTransportKind.NamedPipe;

    /// <summary>Stable connection id used by audit and per-connection budgets.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Pipe client process id when the OS exposes it.</summary>
    public int? ClientProcessId { get; init; }

    /// <summary>Optional per-call context factory (used by the HTTP and <c>--headless</c> hosts).</summary>
    public Func<McpRequestContext>? RequestContextFactory { get; init; }

    /// <summary>Optional pre-built resolver (takes precedence over <see cref="RequestContextFactory"/>).</summary>
    public IMcpRequestContextResolver? RequestContextResolver { get; init; }

    /// <summary>Reads the current output projection mode from settings.</summary>
    public Func<McpOutputMode>? OutputModeProvider { get; init; }

    /// <summary>Static output mode used when no provider is supplied (default <see cref="McpOutputMode.Full"/>).</summary>
    public McpOutputMode OutputMode { get; init; } = McpOutputMode.Full;

    /// <summary>Reads the default <c>max_bytes</c> budget for <c>serial_read</c> when omitted by the caller.</summary>
    public Func<int>? DefaultMaxReadBytesProvider { get; init; }

    /// <summary>Shared subscription hub; a private hub is created when omitted.</summary>
    public McpResourceSubscriptionHub? SubscriptionHub { get; init; }

    /// <summary>Debounce applied to <c>notifications/resources/updated</c> (Spec 12 §6.7).</summary>
    public TimeSpan SubscriptionDebounce { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Time source for subscription debouncing (tests supply a deterministic provider).</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Overrides the advertised server version (defaults to <see cref="McpCatalog.ServerVersion"/>).</summary>
    public string? ServerVersion { get; init; }
}
