namespace ChingSerials.Core.Session;

public sealed class RawFrameStore : IRawFrameStore
{
    public const int DefaultMaxFrames = 10_000;
    public const long DefaultMaxTotalBytes = 16L * 1024 * 1024;
    private const long DefaultBytesPerFrameBudget = 1_600L;
    private const long MaxAutoTotalBytes = 128L * 1024 * 1024;

    private readonly Lock _lock = new();
    private DataFrame[] _ring;
    private int _maxFrames;
    private long _maxTotalBytes;

    private int _head;
    private int _count;
    private long _totalBytes;
    private long _evictedFrameCount;
    private long _latestSequenceId;
    private long _clearedThroughSequenceId;

    public RawFrameStore(int maxFrames = DefaultMaxFrames, long maxTotalBytes = DefaultMaxTotalBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFrames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes);

        _maxFrames = maxFrames;
        _maxTotalBytes = maxTotalBytes;
        _ring = new DataFrame[maxFrames];
    }

    public int MaxFrames
    {
        get
        {
            lock (_lock)
            {
                return _maxFrames;
            }
        }
    }

    public long MaxTotalBytes
    {
        get
        {
            lock (_lock)
            {
                return _maxTotalBytes;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _count;
            }
        }
    }

    public long TotalBytes
    {
        get
        {
            lock (_lock)
            {
                return _totalBytes;
            }
        }
    }

    public long EvictedFrameCount
    {
        get
        {
            lock (_lock)
            {
                return _evictedFrameCount;
            }
        }
    }

    public long LatestSequenceId
    {
        get
        {
            lock (_lock)
            {
                return _latestSequenceId;
            }
        }
    }

    public long ClearedThroughSequenceId
    {
        get
        {
            lock (_lock)
            {
                return _clearedThroughSequenceId;
            }
        }
    }

    public long OldestSequenceId
    {
        get
        {
            lock (_lock)
            {
                return _count > 0 ? _ring[_head].SequenceId : 0;
            }
        }
    }

    public void Append(in DataFrame frame)
    {
        lock (_lock)
        {
            if (frame.SequenceId < _latestSequenceId)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(frame),
                    frame.SequenceId,
                    $"Frame SequenceId ({frame.SequenceId}) must be >= LatestSequenceId ({_latestSequenceId}).");
            }

            _latestSequenceId = frame.SequenceId;

            if (_count == _maxFrames)
            {
                EvictOldestLocked();
            }

            var tail = (_head + _count) % _maxFrames;
            _ring[tail] = frame;
            _count++;
            _totalBytes += frame.Payload.Length;

            // Always retain at least the newest single frame even if it exceeds MaxTotalBytes.
            while (_count > 1 && _totalBytes > _maxTotalBytes)
            {
                EvictOldestLocked();
            }
        }
    }

    public int CopySince(long afterSequenceId, List<DataFrame> destination, int maxCount = 2000)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);

        lock (_lock)
        {
            if (_count == 0 || _latestSequenceId <= afterSequenceId)
            {
                return 0;
            }

            var startOffset = FindFirstOffsetAfterLocked(afterSequenceId);
            if (startOffset >= _count)
            {
                return 0;
            }

            var available = _count - startOffset;
            var toCopy = Math.Min(available, maxCount);
            if (destination.Capacity < destination.Count + toCopy)
            {
                destination.Capacity = destination.Count + toCopy;
            }

            for (var i = 0; i < toCopy; i++)
            {
                var ringIndex = (_head + startOffset + i) % _maxFrames;
                destination.Add(_ring[ringIndex]);
            }

            return toCopy;
        }
    }

    public int CopyLatest(List<DataFrame> destination, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);

        lock (_lock)
        {
            if (_count == 0)
            {
                return 0;
            }

            var toCopy = Math.Min(_count, maxCount);
            var startOffset = _count - toCopy;
            if (destination.Capacity < destination.Count + toCopy)
            {
                destination.Capacity = destination.Count + toCopy;
            }

            for (var i = 0; i < toCopy; i++)
            {
                var ringIndex = (_head + startOffset + i) % _maxFrames;
                destination.Add(_ring[ringIndex]);
            }

            return toCopy;
        }
    }

    public IReadOnlyList<DataFrame> SnapshotAll()
    {
        lock (_lock)
        {
            if (_count == 0)
            {
                return [];
            }

            var snapshot = new DataFrame[_count];
            var firstPart = Math.Min(_count, _maxFrames - _head);
            Array.Copy(_ring, _head, snapshot, 0, firstPart);
            if (firstPart < _count)
            {
                Array.Copy(_ring, 0, snapshot, firstPart, _count - firstPart);
            }

            return snapshot;
        }
    }

    public void SetCapacity(int maxFrames, long? maxTotalBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFrames);
        if (maxTotalBytes.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes.Value);
        }

        var resolvedMaxBytes = maxTotalBytes
            ?? Math.Clamp((long)maxFrames * DefaultBytesPerFrameBudget, DefaultMaxTotalBytes, MaxAutoTotalBytes);

        lock (_lock)
        {
            if (maxFrames == _maxFrames && resolvedMaxBytes == _maxTotalBytes)
            {
                return;
            }

            var keepCount = Math.Min(_count, maxFrames);
            var droppedByCount = _count - keepCount;
            var nextRing = new DataFrame[maxFrames];
            long nextTotalBytes = 0;

            for (var i = 0; i < keepCount; i++)
            {
                var frame = _ring[(_head + droppedByCount + i) % _maxFrames];
                nextRing[i] = frame;
                nextTotalBytes += frame.Payload.Length;
            }

            _ring = nextRing;
            _maxFrames = maxFrames;
            _maxTotalBytes = resolvedMaxBytes;
            _head = 0;
            _count = keepCount;
            _totalBytes = nextTotalBytes;
            _evictedFrameCount += droppedByCount;

            while (_count > 1 && _totalBytes > _maxTotalBytes)
            {
                EvictOldestLocked();
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _clearedThroughSequenceId = _latestSequenceId;

            if (_count == 0)
            {
                return;
            }

            // Clear references so payloads become eligible for GC; preserve LatestSequenceId.
            Array.Clear(_ring, 0, _ring.Length);
            _head = 0;
            _count = 0;
            _totalBytes = 0;
        }
    }

    private void EvictOldestLocked()
    {
        var evicted = _ring[_head];
        _ring[_head] = default;
        _head = (_head + 1) % _maxFrames;
        _count--;
        _totalBytes -= evicted.Payload.Length;
        _evictedFrameCount++;
    }

    private int FindFirstOffsetAfterLocked(long afterSequenceId)
    {
        var lo = 0;
        var hi = _count;

        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var seq = _ring[(_head + mid) % _maxFrames].SequenceId;
            if (seq <= afterSequenceId)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}
