using System.Net;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Thread-safe, hard-capped table of UDP peers learned from inbound datagrams. Membership is
/// bounded by <see cref="ForwardingLimits.MaxUdpPeers"/>; a new peer evicts the least-recently-seen
/// peer when the table is full, and peers idle beyond the TTL are swept lazily at most once per
/// <c>TTL / 4</c> (no dedicated timer thread). The write loop reads an immutable snapshot that is
/// rebuilt only when membership changes, so the steady-state send path allocates nothing.
/// </summary>
internal sealed class UdpPeerRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<IPEndPoint, long> _peers = [];
    private readonly TimeProvider _timeProvider;
    private readonly long _idleTtlTicks;
    private readonly long _sweepIntervalTicks;
    private readonly int _maxPeers;

    private IPEndPoint[] _snapshot = [];
    private IPEndPoint[]? _combinedSnapshot;
    private IPEndPoint? _combinedTarget;
    private int _version;
    private int _combinedVersion = -1;
    private long _nextSweepUtcTicks;

    internal UdpPeerRegistry(
        TimeSpan idleTtl,
        TimeProvider timeProvider,
        int maxPeers = ForwardingLimits.MaxUdpPeers)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(idleTtl, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPeers, 1);

        _timeProvider = timeProvider;
        _maxPeers = maxPeers;
        _idleTtlTicks = idleTtl.Ticks;
        _sweepIntervalTicks = Math.Max(1, _idleTtlTicks / 4);
        _nextSweepUtcTicks = _timeProvider.GetUtcNow().UtcTicks + _sweepIntervalTicks;
    }

    /// <summary>Number of learned dynamic peers (a static unicast target is not counted).</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _peers.Count;
            }
        }
    }

    /// <summary>
    /// Records a datagram source. An existing peer only refreshes its last-seen tick; the snapshot
    /// is not rebuilt. A new peer evicts the least-recently-seen peer when the table is full.
    /// Returns <see langword="true"/> when peer membership changed.
    /// </summary>
    internal bool RecordOrRefresh(IPEndPoint peer)
    {
        ArgumentNullException.ThrowIfNull(peer);

        var nowUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            if (_peers.ContainsKey(peer))
            {
                _peers[peer] = nowUtcTicks;
                return false;
            }

            if (_peers.Count >= _maxPeers)
            {
                EvictLeastRecentlySeenLocked();
            }

            _peers.Add(peer, nowUtcTicks);
            RebuildSnapshotLocked();
            return true;
        }
    }

    /// <summary>
    /// Returns the current send targets, optionally including a static unicast target (deduplicated
    /// when that endpoint also appears as a learned peer). The returned array is a cached immutable
    /// snapshot and must not be mutated by callers.
    /// </summary>
    internal IPEndPoint[] GetTargetsSnapshot(IPEndPoint? unicastTarget)
    {
        var nowUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            if (nowUtcTicks >= _nextSweepUtcTicks)
            {
                SweepExpiredLocked(nowUtcTicks);
            }

            if (unicastTarget is null)
            {
                return _snapshot;
            }

            if (_combinedSnapshot is not null
                && _combinedVersion == _version
                && Equals(_combinedTarget, unicastTarget))
            {
                return _combinedSnapshot;
            }

            IPEndPoint[] combined;
            if (_snapshot.Length == 0)
            {
                combined = [unicastTarget];
            }
            else if (Array.IndexOf(_snapshot, unicastTarget) >= 0)
            {
                combined = _snapshot;
            }
            else
            {
                combined = [.. _snapshot, unicastTarget];
            }

            _combinedTarget = unicastTarget;
            _combinedVersion = _version;
            _combinedSnapshot = combined;
            return combined;
        }
    }

    private void EvictLeastRecentlySeenLocked()
    {
        var oldestPeer = default(IPEndPoint);
        var oldestTicks = long.MaxValue;
        foreach (var (peer, lastSeenUtcTicks) in _peers)
        {
            if (lastSeenUtcTicks < oldestTicks)
            {
                oldestTicks = lastSeenUtcTicks;
                oldestPeer = peer;
            }
        }

        if (oldestPeer is not null)
        {
            _peers.Remove(oldestPeer);
            RebuildSnapshotLocked();
        }
    }

    private void SweepExpiredLocked(long nowUtcTicks)
    {
        List<IPEndPoint>? expired = null;
        foreach (var (peer, lastSeenUtcTicks) in _peers)
        {
            if (nowUtcTicks - lastSeenUtcTicks > _idleTtlTicks)
            {
                (expired ??= []).Add(peer);
            }
        }

        if (expired is not null)
        {
            foreach (var peer in expired)
            {
                _peers.Remove(peer);
            }

            RebuildSnapshotLocked();
        }

        _nextSweepUtcTicks = nowUtcTicks + _sweepIntervalTicks;
    }

    private void RebuildSnapshotLocked()
    {
        _snapshot = [.. _peers.Keys];
        _version++;
        _combinedSnapshot = null;
        _combinedVersion = -1;
        _combinedTarget = null;
    }
}
