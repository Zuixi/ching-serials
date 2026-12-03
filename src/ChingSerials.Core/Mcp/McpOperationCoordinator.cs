namespace ChingSerials.Core.Mcp;

/// <summary>
/// Owns the hierarchical cancellation tree for MCP operations:
/// <c>ServerCts</c> → <c>HttpCts</c> / per-connection CTS / per-tab CTS.
/// Every cancelled source is replaced by a fresh instance so later operations are unaffected.
/// </summary>
public sealed class McpOperationCoordinator : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _connectionCts = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, CancellationTokenSource> _tabCts = new();
    private readonly Dictionary<Guid, string?> _tabConflictSources = new();

    private CancellationTokenSource _serverCts = new();
    private CancellationTokenSource _httpCts = new();
    private bool _isEmergencyPaused;
    private bool _disposed;

    public bool IsEmergencyPaused
    {
        get
        {
            lock (_gate)
            {
                return _isEmergencyPaused;
            }
        }
    }

    /// <summary>
    /// Creates one operation CTS linked to the server, the connection, the optional HTTP host, the
    /// optional tab, and the request token. The caller owns and must dispose the returned source.
    /// </summary>
    public CancellationTokenSource CreateLinkedOperationCts(
        string connectionId,
        Guid? tabId,
        bool isHttp,
        CancellationToken requestCt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var tokens = new List<CancellationToken>(5)
            {
                _serverCts.Token,
                GetOrCreateConnectionCtsLocked(connectionId).Token,
                requestCt,
            };

            if (isHttp)
            {
                tokens.Add(_httpCts.Token);
            }

            if (tabId is Guid id)
            {
                tokens.Add(GetOrCreateTabCtsLocked(id).Token);
            }

            return CancellationTokenSource.CreateLinkedTokenSource(tokens.ToArray());
        }
    }

    /// <summary>Cancels the tab's in-flight operation and records the conflict reason (for user-wins results).</summary>
    public void CancelTabOperation(Guid tabId, string? conflictSource = null)
    {
        lock (_gate)
        {
            _tabConflictSources[tabId] = conflictSource;
            _tabCts[tabId] = ReplaceLocked(_tabCts.GetValueOrDefault(tabId));
        }
    }

    public void CancelConnection(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            if (_connectionCts.TryGetValue(connectionId, out var existing))
            {
                _connectionCts.Remove(connectionId);
                toCancel = existing;
            }
        }

        if (toCancel is not null)
        {
            CancelAndDispose(toCancel);
        }
    }

    public void CancelHttp()
    {
        lock (_gate)
        {
            _httpCts = ReplaceLocked(_httpCts);
        }
    }

    public void CancelServer()
    {
        lock (_gate)
        {
            _serverCts = ReplaceLocked(_serverCts);
        }
    }

    /// <summary>Records the conflict source attached to the most recent tab cancellation.</summary>
    public string? GetTabConflictSource(Guid tabId)
    {
        lock (_gate)
        {
            return _tabConflictSources.TryGetValue(tabId, out var source) ? source : null;
        }
    }

    /// <summary>Removes all per-tab state when a tab closes.</summary>
    public void RemoveTab(Guid tabId)
    {
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            _tabConflictSources.Remove(tabId);
            if (_tabCts.TryGetValue(tabId, out var existing))
            {
                _tabCts.Remove(tabId);
                toCancel = existing;
            }
        }

        if (toCancel is not null)
        {
            CancelAndDispose(toCancel);
        }
    }

    /// <summary>
    /// Emergency Pause: cancels <see cref="CancelServer"/> synchronously first (so active waits and
    /// sequences stop immediately), sets the in-memory paused flag, then persists. If persistence fails,
    /// the in-memory pause stays active and the exception propagates.
    /// </summary>
    public async Task TriggerEmergencyPauseAsync(IMcpSettingsStore store, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        CancelServer();
        lock (_gate)
        {
            _isEmergencyPaused = true;
        }

        await store.UpdateAsync(static settings => settings with { IsEmergencyPaused = true }, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Clears the in-memory pause flag after the user resumes (persistence is caller-owned).</summary>
    public void ClearEmergencyPause()
    {
        lock (_gate)
        {
            _isEmergencyPaused = false;
        }
    }

    public void Dispose()
    {
        List<CancellationTokenSource> sources;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sources = new List<CancellationTokenSource>(_connectionCts.Count + _tabCts.Count + 2)
            {
                _serverCts,
                _httpCts,
            };
            sources.AddRange(_connectionCts.Values);
            sources.AddRange(_tabCts.Values);
            _connectionCts.Clear();
            _tabCts.Clear();
            _tabConflictSources.Clear();
        }

        foreach (var source in sources)
        {
            CancelAndDispose(source);
        }
    }

    private CancellationTokenSource GetOrCreateConnectionCtsLocked(string connectionId)
    {
        if (!_connectionCts.TryGetValue(connectionId, out var cts))
        {
            cts = new CancellationTokenSource();
            _connectionCts[connectionId] = cts;
        }

        return cts;
    }

    private CancellationTokenSource GetOrCreateTabCtsLocked(Guid tabId)
    {
        if (!_tabCts.TryGetValue(tabId, out var cts))
        {
            cts = new CancellationTokenSource();
            _tabCts[tabId] = cts;
        }

        return cts;
    }

    private static CancellationTokenSource ReplaceLocked(CancellationTokenSource? existing)
    {
        if (existing is not null)
        {
            CancelAndDispose(existing);
        }

        return new CancellationTokenSource();
    }

    private static void CancelAndDispose(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by a concurrent winner.
        }
        finally
        {
            source.Dispose();
        }
    }
}
