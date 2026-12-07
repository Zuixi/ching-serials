namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

/// <summary>
/// Bounded O(1)-append / O(1)-head-eviction ring buffer of <see cref="RenderedFrameItem"/> rows
/// with monotonic <c>SequenceId</c> binary search. Replaces <c>ObservableCollection</c> so burst
/// streaming never emits WinRT collection Reset notifications.
/// </summary>
public sealed class LogFrameBuffer
{
    private RenderedFrameItem[] _items;
    private int _head;
    private int _count;

    public LogFrameBuffer(int initialCapacity = 256)
    {
        var capacity = Math.Max(16, initialCapacity);
        _items = new RenderedFrameItem[capacity];
    }

    public int Count => _count;

    public bool IsEmpty => _count == 0;

    public long FirstSequenceId => _count > 0 ? this[0].SequenceId : 0;

    public long LastSequenceId => _count > 0 ? this[_count - 1].SequenceId : 0;

    public RenderedFrameItem this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _items[(_head + index) % _items.Length];
        }
    }

    /// <summary>
    /// Appends <paramref name="batch"/> while enforcing <paramref name="maxItems"/>.
    /// Returns the number of items evicted from the head.
    /// </summary>
    public int AppendRange(IReadOnlyList<RenderedFrameItem> batch, int maxItems)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var addCount = batch.Count;
        if (addCount == 0)
        {
            return 0;
        }

        var cap = maxItems > 0 ? maxItems : int.MaxValue;
        var evicted = 0;

        // If the batch alone exceeds the cap, drop everything and copy only the tail slice.
        if (addCount >= cap)
        {
            evicted = _count + (addCount - cap);
            Clear();
            EnsureCapacity(cap);
            var start = addCount - cap;
            for (var i = 0; i < cap; i++)
            {
                _items[i] = batch[start + i];
            }

            _head = 0;
            _count = cap;
            return evicted;
        }

        var projected = _count + addCount;
        if (projected > cap)
        {
            evicted = projected - cap;
            EvictHeadCore(evicted);
        }

        EnsureCapacity(_count + addCount);
        var length = _items.Length;
        for (var i = 0; i < addCount; i++)
        {
            _items[(_head + _count) % length] = batch[i];
            _count++;
        }

        return evicted;
    }

    public void ReplaceAll(IReadOnlyList<RenderedFrameItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Clear();
        if (items.Count == 0)
        {
            return;
        }

        EnsureCapacity(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            _items[i] = items[i];
        }

        _head = 0;
        _count = items.Count;
    }

    public void Clear()
    {
        if (_count == 0)
        {
            return;
        }

        var length = _items.Length;
        var firstPart = Math.Min(_count, length - _head);
        Array.Clear(_items, _head, firstPart);
        var remaining = _count - firstPart;
        if (remaining > 0)
        {
            Array.Clear(_items, 0, remaining);
        }

        _head = 0;
        _count = 0;
    }

    public bool TryFindIndexBySequenceId(long sequenceId, out int index)
    {
        var lo = 0;
        var hi = _count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var midSeq = this[mid].SequenceId;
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
    /// Returns the smallest index whose <c>SequenceId &gt;= sequenceId</c>, or <see cref="Count"/>
    /// if all frames have smaller sequence IDs.
    /// </summary>
    public int FindLowerBoundIndex(long sequenceId)
    {
        var lo = 0;
        var hi = _count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (this[mid].SequenceId < sequenceId)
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

    private void EvictHeadCore(int count)
    {
        var length = _items.Length;
        var firstPart = Math.Min(count, length - _head);
        Array.Clear(_items, _head, firstPart);
        var remaining = count - firstPart;
        if (remaining > 0)
        {
            Array.Clear(_items, 0, remaining);
        }

        _head = (_head + count) % length;
        _count -= count;
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _items.Length)
        {
            return;
        }

        var nextCapacity = _items.Length;
        while (nextCapacity < required)
        {
            nextCapacity = nextCapacity < 16_384 ? nextCapacity * 2 : nextCapacity + 16_384;
        }

        var grown = new RenderedFrameItem[nextCapacity];
        if (_count > 0)
        {
            var firstPart = Math.Min(_count, _items.Length - _head);
            Array.Copy(_items, _head, grown, 0, firstPart);
            var remaining = _count - firstPart;
            if (remaining > 0)
            {
                Array.Copy(_items, 0, grown, firstPart, remaining);
            }
        }

        _items = grown;
        _head = 0;
    }
}
