namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

/// <summary>
/// Monotonic decreasing sliding-window deque tracking the exact maximum unwrapped row width
/// across the live frame buffer in amortized <c>O(1)</c> time. When wide frames are evicted from
/// the ring buffer head, the horizontal scrollbar width shrinks back automatically.
/// </summary>
public sealed class LogMaxWidthWindow
{
    private const int InitialCapacity = 16;

    private (long SequenceId, double Width)[] _deque = new (long, double)[InitialCapacity];
    private int _head;
    private int _count;

    public int Count => _count;

    public double CurrentMaxWidth => _count == 0 ? 0.0 : _deque[_head].Width;

    /// <summary>
    /// Appends a frame's width in strictly increasing <paramref name="sequenceId"/> order.
    /// Amortized <c>O(1)</c>; typically retains only a handful of entries even at 100,000 rows.
    /// </summary>
    public void Push(long sequenceId, double width)
    {
        if (width <= 0.0)
        {
            return;
        }

        var mask = _deque.Length - 1;
        while (_count > 0)
        {
            var tailIdx = (_head + _count - 1) & mask;
            if (_deque[tailIdx].Width <= width)
            {
                _count--;
            }
            else
            {
                break;
            }
        }

        if (_count == _deque.Length)
        {
            Grow();
            mask = _deque.Length - 1;
        }

        var insertIdx = (_head + _count) & mask;
        _deque[insertIdx] = (sequenceId, width);
        _count++;
    }

    /// <summary>
    /// Pops entries strictly older than <paramref name="firstRemainingSequenceId"/> in amortized <c>O(1)</c>.
    /// </summary>
    public void EvictOlderThan(long firstRemainingSequenceId)
    {
        var mask = _deque.Length - 1;
        while (_count > 0 && _deque[_head].SequenceId < firstRemainingSequenceId)
        {
            _head = (_head + 1) & mask;
            _count--;
        }
    }

    /// <summary>
    /// Incorporates an exact DirectWrite-measured width if it exceeds the current maximum.
    /// </summary>
    public void PromoteMeasuredWidth(long sequenceId, double measuredWidth)
    {
        if (measuredWidth <= CurrentMaxWidth)
        {
            return;
        }

        var mask = _deque.Length - 1;
        // Drop any older entries that are now strictly narrower than this newer/equal entry.
        while (_count > 0 && _deque[_head].SequenceId <= sequenceId && _deque[_head].Width <= measuredWidth)
        {
            _head = (_head + 1) & mask;
            _count--;
        }

        if (_count == 0)
        {
            _head = 0;
            _deque[0] = (sequenceId, measuredWidth);
            _count = 1;
            return;
        }

        if (sequenceId < _deque[_head].SequenceId)
        {
            if (_count == _deque.Length)
            {
                Grow();
                mask = _deque.Length - 1;
            }

            _head = (_head - 1) & mask;
            _deque[_head] = (sequenceId, measuredWidth);
            _count++;
        }
        else
        {
            // Rebuild the tiny deque keeping monotonic invariant around sequenceId.
            var rebuilt = new List<(long SequenceId, double Width)>(_count + 1);
            var inserted = false;
            for (var i = 0; i < _count; i++)
            {
                var entry = _deque[(_head + i) & mask];
                if (!inserted && entry.SequenceId >= sequenceId)
                {
                    rebuilt.Add((sequenceId, measuredWidth));
                    inserted = true;
                    if (entry.SequenceId == sequenceId)
                    {
                        continue;
                    }
                }

                if (inserted)
                {
                    if (entry.Width < measuredWidth)
                    {
                        rebuilt.Add(entry);
                    }
                }
                else if (entry.Width > measuredWidth)
                {
                    rebuilt.Add(entry);
                }
            }

            if (!inserted)
            {
                rebuilt.Add((sequenceId, measuredWidth));
            }

            _head = 0;
            _count = 0;
            for (var i = 0; i < rebuilt.Count; i++)
            {
                Push(rebuilt[i].SequenceId, rebuilt[i].Width);
            }
        }
    }

    /// <summary>
    /// Scales all tracked widths proportionally on font zoom (typically &lt; 10 entries).
    /// </summary>
    public void ScaleAll(double factor)
    {
        if (factor <= 0.0 || Math.Abs(factor - 1.0) < 1e-6)
        {
            return;
        }

        var mask = _deque.Length - 1;
        for (var i = 0; i < _count; i++)
        {
            var idx = (_head + i) & mask;
            var entry = _deque[idx];
            _deque[idx] = (entry.SequenceId, entry.Width * factor);
        }
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
    }

    private void Grow()
    {
        var next = new (long, double)[_deque.Length << 1];
        var mask = _deque.Length - 1;
        for (var i = 0; i < _count; i++)
        {
            next[i] = _deque[(_head + i) & mask];
        }

        _deque = next;
        _head = 0;
    }
}
