namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

/// <summary>
/// Circular <c>long[]</c> ring of matching <see cref="RenderedFrameItem.SequenceId"/>s for
/// <c>O(added + evicted)</c> incremental search tracking with zero per-tick allocations or index shifts.
/// </summary>
public sealed class LogMatchSequenceRing
{
    private const int DefaultCapacity = 64;

    private long[] _items;
    private int _head;
    private int _count;

    public LogMatchSequenceRing(int initialCapacity = DefaultCapacity)
    {
        var cap = 16;
        while (cap < initialCapacity)
        {
            cap <<= 1;
        }

        _items = new long[cap];
    }

    public int Count => _count;

    public bool IsEmpty => _count == 0;

    public long this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _items[(_head + index) & (_items.Length - 1)];
        }
    }

    public void Append(long sequenceId)
    {
        if (_count == _items.Length)
        {
            Grow();
        }

        var tail = (_head + _count) & (_items.Length - 1);
        _items[tail] = sequenceId;
        _count++;
    }

    /// <summary>
    /// Pops all match sequence IDs strictly older than <paramref name="firstRemainingSequenceId"/>
    /// in amortized <c>O(evicted)</c> time.
    /// </summary>
    public int EvictOlderThan(long firstRemainingSequenceId)
    {
        var evicted = 0;
        var mask = _items.Length - 1;
        while (_count > 0 && _items[_head] < firstRemainingSequenceId)
        {
            _head = (_head + 1) & mask;
            _count--;
            evicted++;
        }

        return evicted;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
    }

    /// <summary>
    /// Binary-searches the ring for <paramref name="sequenceId"/> in <c>O(log M)</c>.
    /// </summary>
    public bool TryFindIndex(long sequenceId, out int index)
    {
        var lo = 0;
        var hi = _count - 1;
        var mask = _items.Length - 1;

        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var midSeq = _items[(_head + mid) & mask];
            if (midSeq == sequenceId)
            {
                index = mid;
                return true;
            }

            if (midSeq < sequenceId)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// Returns the index of the first match with <c>SequenceId &gt;= sequenceId</c>, or <see cref="Count"/>.
    /// </summary>
    public int FindLowerBoundIndex(long sequenceId)
    {
        var lo = 0;
        var hi = _count;
        var mask = _items.Length - 1;

        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_items[(_head + mid) & mask] < sequenceId)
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

    private void Grow()
    {
        var newCap = _items.Length << 1;
        var next = new long[newCap];
        var mask = _items.Length - 1;
        for (var i = 0; i < _count; i++)
        {
            next[i] = _items[(_head + i) & mask];
        }

        _items = next;
        _head = 0;
    }
}
