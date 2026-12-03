namespace ChingSerials.Mcp.Protocol;

/// <summary>Client side of the GUI Named Pipe used by the <c>stdio</c> relay.</summary>
public interface IMcpUpstreamConnector
{
    Task<IMcpUpstreamConnection> ConnectAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Structured failure raised by <see cref="IMcpUpstreamConnector"/> implementations (for example
/// <c>MCP_DISABLED</c> or a specific <c>GUI_UNAVAILABLE</c> diagnostic). The relay projects
/// <see cref="ErrorCode"/> and <see cref="Exception.Message"/> verbatim into the agent-facing result.
/// </summary>
public sealed class McpRelayUpstreamException : Exception
{
    public McpRelayUpstreamException()
        : this("GUI_UNAVAILABLE", "Ching Serials is unavailable.")
    {
    }

    public McpRelayUpstreamException(string message)
        : this("GUI_UNAVAILABLE", message)
    {
    }

    public McpRelayUpstreamException(string errorCode, string message)
        : this(errorCode, message, innerException: null)
    {
    }

    public McpRelayUpstreamException(string errorCode, string message, Exception? innerException)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
    }

    /// <summary>Canonical UPPER_SNAKE_CASE error code emitted in <c>data.error_code</c>.</summary>
    public string ErrorCode { get; }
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

    /// <summary>
    /// Maximum accepted JSON-RPC line length (in UTF-16 chars) for both the client stdio stream and
    /// the GUI upstream. A longer line aborts the reader instead of allocating without bound.
    /// </summary>
    public int MaxJsonRpcLineLength { get; init; } = 16 * 1024 * 1024;
}
