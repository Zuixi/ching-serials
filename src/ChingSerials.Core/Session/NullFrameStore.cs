namespace ChingSerials.Core.Session;

/// <summary>
/// Zero-retention <see cref="IRawFrameStore"/> used by the internal Bus Monitor sessions.
/// Appending is a no-op so dual-port monitoring never allocates duplicate ring buffers;
/// the merged <see cref="IBusMonitorSession.Frames"/> store is the sole authoritative buffer.
/// </summary>
public sealed class NullFrameStore : IRawFrameStore
{
    public static NullFrameStore Instance { get; } = new();

    private NullFrameStore()
    {
    }

    public int Count => 0;

    public long TotalBytes => 0;

    public long EvictedFrameCount => 0;

    public long LatestSequenceId => 0;

    public long ClearedThroughSequenceId => 0;

    public long OldestSequenceId => 0;

    public int MaxFrames => 0;

    public long MaxTotalBytes => 0;

    public void Append(in DataFrame frame)
    {
        // Intentionally discarded.
    }

    public int CopySince(long afterSequenceId, List<DataFrame> destination, int maxCount = 2000)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        return 0;
    }

    public int CopyLatest(List<DataFrame> destination, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        return 0;
    }

    public IReadOnlyList<DataFrame> SnapshotAll() => [];

    public void SetCapacity(int maxFrames, long? maxTotalBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFrames);
        if (maxTotalBytes.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes.Value);
        }
    }

    public void Clear()
    {
        // Nothing retained.
    }
}
