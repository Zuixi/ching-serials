namespace ChingSerials.Core.Session;

public sealed class TrafficCounterTap : ISessionTap
{
    private const int BucketCount = 10;
    private const long BucketDurationMs = 100;

    private readonly Lock _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly long _startTimestamp;
    private readonly long[] _bucketTicks = new long[BucketCount];
    private readonly long[] _rxBucketBytes = new long[BucketCount];
    private readonly long[] _txBucketBytes = new long[BucketCount];

    private long _rxBytes;
    private long _txBytes;
    private long _rxFrames;
    private long _txFrames;
    private volatile bool _isEnabled = true;

    public TrafficCounterTap(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startTimestamp = _timeProvider.GetTimestamp();
        Array.Fill(_bucketTicks, -1);
    }

    public string Id => "core.traffic-counter";

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public void OnFrame(in DataFrame frame)
    {
        if (!IsEnabled || frame.Direction == FrameDirection.Marker)
        {
            return;
        }

        var bucketId = GetCurrentBucketId();
        var slot = (int)(bucketId % BucketCount);
        var length = frame.Payload.Length;

        lock (_lock)
        {
            if (_bucketTicks[slot] != bucketId)
            {
                _bucketTicks[slot] = bucketId;
                _rxBucketBytes[slot] = 0;
                _txBucketBytes[slot] = 0;
            }

            if (frame.Direction == FrameDirection.Rx)
            {
                _rxBytes += length;
                _rxFrames++;
                _rxBucketBytes[slot] += length;
            }
            else if (frame.Direction == FrameDirection.Tx)
            {
                _txBytes += length;
                _txFrames++;
                _txBucketBytes[slot] += length;
            }
        }
    }

    public TrafficSnapshot GetSnapshot()
    {
        var currentBucket = GetCurrentBucketId();
        var oldestValidBucket = currentBucket - (BucketCount - 1);

        lock (_lock)
        {
            long rxWindow = 0;
            long txWindow = 0;

            for (var i = 0; i < BucketCount; i++)
            {
                if (_bucketTicks[i] >= oldestValidBucket && _bucketTicks[i] <= currentBucket)
                {
                    rxWindow += _rxBucketBytes[i];
                    txWindow += _txBucketBytes[i];
                }
            }

            // Rolling 1-second window (10 buckets * 100 ms = 1.0 s).
            return new TrafficSnapshot(
                _rxBytes,
                _txBytes,
                _rxFrames,
                _txFrames,
                rxWindow,
                txWindow);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _rxBytes = 0;
            _txBytes = 0;
            _rxFrames = 0;
            _txFrames = 0;
            Array.Fill(_bucketTicks, -1);
            Array.Clear(_rxBucketBytes);
            Array.Clear(_txBucketBytes);
        }
    }

    private long GetCurrentBucketId()
    {
        var elapsedMs = (long)_timeProvider.GetElapsedTime(_startTimestamp).TotalMilliseconds;
        return Math.Max(0, elapsedMs / BucketDurationMs);
    }
}
