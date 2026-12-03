namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Ambient identity of the Named Pipe connection currently being served. The host flows one
/// instance through each per-connection SDK server session (Spec 12 §7.2).
/// </summary>
public sealed record McpConnectionContext(string ConnectionId, int? ClientProcessId);

/// <summary>Ambient accessor for the current <see cref="McpConnectionContext"/>.</summary>
public static class McpConnectionContextAccessor
{
    private static readonly AsyncLocal<McpConnectionContext?> _current = new();

    public static McpConnectionContext? Current => _current.Value;

    internal static IDisposable Push(McpConnectionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = _current.Value;
        _current.Value = context;
        return new Scope(previous);
    }

    private sealed class Scope(McpConnectionContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _current.Value = previous;
        }
    }
}
