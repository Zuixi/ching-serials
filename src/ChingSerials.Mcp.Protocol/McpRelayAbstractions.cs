namespace ChingSerials.Mcp.Protocol;

/// <summary>Client side of the GUI Named Pipe used by the <c>stdio</c> relay.</summary>
public interface IMcpUpstreamConnector
{
    Task<IMcpUpstreamConnection> ConnectAsync(CancellationToken cancellationToken);
}

/// <summary>Duplex stream pair of one upstream (GUI) connection.</summary>
public interface IMcpUpstreamConnection : IAsyncDisposable
{
    /// <summary>Server-to-relay bytes (responses and notifications).</summary>
    Stream Input { get; }

    /// <summary>Relay-to-server bytes (requests and notifications).</summary>
    Stream Output { get; }
}

/// <summary>Tuning seams for <see cref="McpRelayRouter"/>.</summary>
public sealed class McpRelayRouterOptions
{
    /// <summary>Protocol revision that uses stateless per-request metadata (Spec 12 §7.3).</summary>
    public const string ModernProtocolVersion = "2026-07-28";

    /// <summary>Metadata key carrying the negotiated protocol version on modern requests.</summary>
    public const string ProtocolVersionMetaKey = "io.modelcontextprotocol/protocolVersion";

    /// <summary>Metadata key advertising the static catalog hash.</summary>
    public const string CatalogHashMetaKey = "io.chingserials/catalogHash";

    /// <summary>How long the relay waits for the replayed legacy handshake to complete.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Reserved id prefix for the replayed legacy <c>initialize</c> request.</summary>
    public string RelayReservedIdPrefix { get; init; } = "cs-relay-init-";

    /// <summary>Cache TTL advertised on modern cacheable local answers.</summary>
    public long CacheTtlMs { get; init; }
}
