namespace ChingSerials.Core.Mcp;

/// <summary>
/// Thread-safe, bounded, in-memory audit ring. Entries are redacted by construction
/// (<see cref="McpAuditEntry"/> carries no payload, pattern, token, or header text) and are never persisted.
/// </summary>
public sealed class McpAuditLog : IMcpAuditSink
{
    public const int Capacity = 10_000;

    private readonly Lock _gate = new();
    private readonly Queue<McpAuditEntry> _entries = new(Capacity);

    public event EventHandler? Changed;

    public void Record(McpAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > Capacity)
            {
                _entries.Dequeue();
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Returns the newest entries first, capped at <paramref name="maxCount"/>.</summary>
    public IReadOnlyList<McpAuditEntry> GetRecent(int maxCount = 50)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        lock (_gate)
        {
            var take = Math.Min(maxCount, _entries.Count);
            if (take == 0)
            {
                return [];
            }

            var newestFirst = new McpAuditEntry[take];
            var source = _entries.ToArray();
            for (var i = 0; i < take; i++)
            {
                newestFirst[i] = source[source.Length - 1 - i];
            }

            return newestFirst;
        }
    }
}
