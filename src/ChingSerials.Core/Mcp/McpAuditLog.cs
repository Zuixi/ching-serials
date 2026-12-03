using System.Diagnostics;

namespace ChingSerials.Core.Mcp;

/// <summary>
/// Thread-safe, bounded, in-memory audit ring. Entries are redacted by construction
/// (<see cref="McpAuditEntry"/> carries no payload, pattern, token, or header text) and are never persisted.
/// Backing storage is allocated lazily on the first <see cref="Record"/> call so disabled MCP incurs
/// zero buffer allocation (Z4).
/// </summary>
public sealed class McpAuditLog : IMcpAuditSink
{
    public const int Capacity = 10_000;

    private readonly Lock _gate = new();
    private McpAuditEntry[]? _ring;
    private int _writeIndex;
    private int _count;

    public event EventHandler? Changed;

    public void Record(McpAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            _ring ??= new McpAuditEntry[Capacity];
            _ring[_writeIndex] = entry;
            _writeIndex = (_writeIndex + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }

        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.Core.Mcp] McpAuditLog.Changed subscriber threw: {ex.Message}");
        }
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
            if (_ring is null || _count == 0)
            {
                return [];
            }

            var take = Math.Min(maxCount, _count);
            var newestFirst = new McpAuditEntry[take];
            var idx = _writeIndex;
            for (var i = 0; i < take; i++)
            {
                idx = idx == 0 ? Capacity - 1 : idx - 1;
                newestFirst[i] = _ring[idx];
            }

            return newestFirst;
        }
    }
}
