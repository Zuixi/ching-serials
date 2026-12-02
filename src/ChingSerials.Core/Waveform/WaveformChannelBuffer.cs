namespace ChingSerials.Core.Waveform;

/// <summary>
/// Thread-safe bounded circular buffer for a single waveform channel that linearizes samples into
/// strictly chronological [0..count) slices for ScottPlot SignalXY rendering.
/// </summary>
public sealed class WaveformChannelBuffer
{
    private readonly Lock _sync = new();

    private long[] _sequenceIds;
    private double[] _timestamps;
    private double[] _values;
    private int _capacity;
    private int _head;
    private int _count;

    private string _displayName;
    private long _latestSequenceId;
    private double _latestValue;
    private double _minValue;
    private double _maxValue;
    private bool _minMaxDirty;

    public WaveformChannelBuffer(int index, string key, int capacity = IWaveformEngine.DefaultCapacityPerChannel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        Index = index;
        Key = key;
        _displayName = key;
        _capacity = ClampCapacity(capacity);
        _sequenceIds = new long[_capacity];
        _timestamps = new double[_capacity];
        _values = new double[_capacity];
    }

    public int Index { get; }

    public string Key { get; }

    public string DisplayName
    {
        get
        {
            lock (_sync)
            {
                return _displayName;
            }
        }
    }

    public int Capacity
    {
        get
        {
            lock (_sync)
            {
                return _capacity;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _count;
            }
        }
    }

    public static int ClampCapacity(int samplesPerChannel) =>
        Math.Clamp(samplesPerChannel, IWaveformEngine.MinCapacityPerChannel, IWaveformEngine.MaxCapacityPerChannel);

    public void Rename(string? displayName)
    {
        var normalized = string.IsNullOrWhiteSpace(displayName) ? Key : displayName.Trim();
        lock (_sync)
        {
            _displayName = normalized;
        }
    }

    public void Append(long sampleSequenceId, double timestampSeconds, double value)
    {
        if (!double.IsFinite(timestampSeconds) || !double.IsFinite(value))
        {
            return;
        }

        lock (_sync)
        {
            int writeIndex;
            if (_count < _capacity)
            {
                writeIndex = (_head + _count) % _capacity;
                if (_count == 0)
                {
                    _minValue = value;
                    _maxValue = value;
                    _minMaxDirty = false;
                }
                else if (!_minMaxDirty)
                {
                    if (value < _minValue)
                    {
                        _minValue = value;
                    }

                    if (value > _maxValue)
                    {
                        _maxValue = value;
                    }
                }

                _count++;
            }
            else
            {
                writeIndex = _head;
                var evicted = _values[_head];
                _head = (_head + 1) % _capacity;

                if (!_minMaxDirty)
                {
                    if (evicted <= _minValue || evicted >= _maxValue)
                    {
                        // Defer O(N) min/max recompute until GetInfo() so hot-path Append stays O(1) even on monotonic ramps.
                        _minMaxDirty = true;
                    }
                    else
                    {
                        if (value < _minValue)
                        {
                            _minValue = value;
                        }

                        if (value > _maxValue)
                        {
                            _maxValue = value;
                        }
                    }
                }
            }

            _sequenceIds[writeIndex] = sampleSequenceId;
            _timestamps[writeIndex] = timestampSeconds;
            _values[writeIndex] = value;

            _latestSequenceId = sampleSequenceId;
            _latestValue = value;
        }
    }

    public int CopyOrderedWindow(
        Span<double> xs,
        Span<double> ys,
        WaveformXAxisMode xAxisMode,
        out long latestSampleSeq)
    {
        lock (_sync)
        {
            latestSampleSeq = _latestSequenceId;
            if (_count == 0 || xs.IsEmpty || ys.IsEmpty)
            {
                return 0;
            }

            var toCopy = Math.Min(_count, Math.Min(xs.Length, ys.Length));
            var skip = _count - toCopy;
            var start = (_head + skip) % _capacity;
            var firstLen = Math.Min(toCopy, _capacity - start);
            var secondLen = toCopy - firstLen;

            _values.AsSpan(start, firstLen).CopyTo(ys);
            if (secondLen > 0)
            {
                _values.AsSpan(0, secondLen).CopyTo(ys[firstLen..]);
            }

            if (xAxisMode == WaveformXAxisMode.TimeSeconds)
            {
                _timestamps.AsSpan(start, firstLen).CopyTo(xs);
                if (secondLen > 0)
                {
                    _timestamps.AsSpan(0, secondLen).CopyTo(xs[firstLen..]);
                }
            }
            else
            {
                for (var i = 0; i < firstLen; i++)
                {
                    xs[i] = _sequenceIds[start + i];
                }

                for (var i = 0; i < secondLen; i++)
                {
                    xs[firstLen + i] = _sequenceIds[i];
                }
            }

            return toCopy;
        }
    }

    public IReadOnlyList<WaveformSamplePoint> Snapshot()
    {
        lock (_sync)
        {
            if (_count == 0)
            {
                return [];
            }

            var result = new WaveformSamplePoint[_count];
            var firstLen = Math.Min(_count, _capacity - _head);
            var secondLen = _count - firstLen;

            for (var i = 0; i < firstLen; i++)
            {
                var idx = _head + i;
                result[i] = new WaveformSamplePoint(_sequenceIds[idx], _timestamps[idx], _values[idx]);
            }

            for (var i = 0; i < secondLen; i++)
            {
                result[firstLen + i] = new WaveformSamplePoint(_sequenceIds[i], _timestamps[i], _values[i]);
            }

            return result;
        }
    }

    public WaveformChannelInfo GetInfo()
    {
        lock (_sync)
        {
            if (_count == 0)
            {
                return new WaveformChannelInfo(
                    Index,
                    Key,
                    _displayName,
                    _latestSequenceId,
                    0.0,
                    0.0,
                    0.0,
                    0);
            }

            if (_minMaxDirty)
            {
                RecomputeMinMaxLocked();
            }

            return new WaveformChannelInfo(
                Index,
                Key,
                _displayName,
                _latestSequenceId,
                _latestValue,
                _minValue,
                _maxValue,
                _count);
        }
    }

    public void SetCapacity(int samplesPerChannel)
    {
        var newCapacity = ClampCapacity(samplesPerChannel);

        lock (_sync)
        {
            if (newCapacity == _capacity)
            {
                return;
            }

            var newSeqs = new long[newCapacity];
            var newTs = new double[newCapacity];
            var newVals = new double[newCapacity];

            var keepCount = Math.Min(_count, newCapacity);
            if (keepCount > 0)
            {
                var skip = _count - keepCount;
                var start = (_head + skip) % _capacity;
                var firstLen = Math.Min(keepCount, _capacity - start);
                var secondLen = keepCount - firstLen;

                Array.Copy(_sequenceIds, start, newSeqs, 0, firstLen);
                Array.Copy(_timestamps, start, newTs, 0, firstLen);
                Array.Copy(_values, start, newVals, 0, firstLen);

                if (secondLen > 0)
                {
                    Array.Copy(_sequenceIds, 0, newSeqs, firstLen, secondLen);
                    Array.Copy(_timestamps, 0, newTs, firstLen, secondLen);
                    Array.Copy(_values, 0, newVals, firstLen, secondLen);
                }

                if (skip > 0)
                {
                    _minMaxDirty = true;
                }
            }

            _sequenceIds = newSeqs;
            _timestamps = newTs;
            _values = newVals;
            _capacity = newCapacity;
            _head = 0;
            _count = keepCount;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _head = 0;
            _count = 0;
            _latestValue = 0.0;
            _minValue = 0.0;
            _maxValue = 0.0;
            _minMaxDirty = false;
        }
    }

    private void RecomputeMinMaxLocked()
    {
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        var firstLen = Math.Min(_count, _capacity - _head);
        var secondLen = _count - firstLen;

        for (var i = 0; i < firstLen; i++)
        {
            var v = _values[_head + i];
            if (v < min)
            {
                min = v;
            }

            if (v > max)
            {
                max = v;
            }
        }

        for (var i = 0; i < secondLen; i++)
        {
            var v = _values[i];
            if (v < min)
            {
                min = v;
            }

            if (v > max)
            {
                max = v;
            }
        }

        _minValue = min;
        _maxValue = max;
        _minMaxDirty = false;
    }
}
