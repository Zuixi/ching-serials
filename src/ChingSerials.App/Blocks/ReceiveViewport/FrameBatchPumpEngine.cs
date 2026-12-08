using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Session;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public readonly record struct FrameBatchTickResult(
    bool WasReset,
    int AddedCount,
    int RawRxBytes,
    int EscapedRxBytes,
    int UnexpectedControlBytes);

public sealed class FrameBatchPumpEngine
{
    public const int DefaultMaxPullPerTick = 500;

    private readonly List<DataFrame> _scratch = new(DefaultMaxPullPerTick);
    private long _lastRenderedSequenceId;
    private int _lastKnownStoreCount;

    public long LastRenderedSequenceId => _lastRenderedSequenceId;

    public int LastKnownStoreCount => _lastKnownStoreCount;

    internal IReadOnlyList<DataFrame> LastPulledRawFrames => _scratch;

    public void ResetCursor(long sequenceId, int storeCount)
    {
        _lastRenderedSequenceId = sequenceId;
        _lastKnownStoreCount = storeCount;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the backing ring buffer wrapped past
    /// <see cref="LastRenderedSequenceId"/> and requires a full snapshot reprojection.
    /// </summary>
    public bool NeedsWrapReset(IRawFrameStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.Count > 0
            && _lastRenderedSequenceId > 0
            && store.OldestSequenceId > _lastRenderedSequenceId + 1;
    }

    /// <summary>
    /// Fast UI-thread peek that copies up to <paramref name="maxPullPerTick"/> raw frames for
    /// off-UI-thread projection without advancing the cursor yet. Returns <c>false</c> when the
    /// store is idle, cleared, or wrapped (caller handles reset/idle path directly).
    /// </summary>
    public bool TryCopyIncrementalRawFrames(
        IRawFrameStore store,
        List<DataFrame> outRawFrames,
        int maxPullPerTick,
        out bool needsSyncReset,
        out int storeCount)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(outRawFrames);

        outRawFrames.Clear();
        needsSyncReset = false;

        var latest = store.LatestSequenceId;
        storeCount = store.Count;
        var oldest = store.OldestSequenceId;

        if (storeCount == 0)
        {
            needsSyncReset = _lastKnownStoreCount > 0;
            return false;
        }

        if (latest == _lastRenderedSequenceId && _lastKnownStoreCount > 0)
        {
            return false;
        }

        if (_lastRenderedSequenceId > 0 && oldest > _lastRenderedSequenceId + 1)
        {
            needsSyncReset = true;
            return false;
        }

        var copied = store.CopySince(_lastRenderedSequenceId, outRawFrames, maxPullPerTick);
        if (copied == 0)
        {
            return false;
        }

        // Catch a concurrent ring wrap that happened between reading OldestSequenceId and CopySince:
        // CopySince starts at the new oldest entry, so a gap past _lastRenderedSequenceId + 1
        // proves frames were evicted mid-read.
        if (_lastRenderedSequenceId > 0 && outRawFrames[0].SequenceId > _lastRenderedSequenceId + 1)
        {
            outRawFrames.Clear();
            needsSyncReset = true;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Projects a previously copied raw batch on a background thread (pure, zero UI state).
    /// </summary>
    public static FrameBatchTickResult ProjectRawBatch(
        IReadOnlyList<DataFrame> rawFrames,
        DisplayOptions display,
        CompiledSearchFilter filter,
        List<RenderedFrameItem> outItems,
        string? channelAAlias = null,
        string? channelBAlias = null)
    {
        ArgumentNullException.ThrowIfNull(rawFrames);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(outItems);

        outItems.Clear();
        var rawBytes = 0;
        var escapedBytes = 0;
        var controlBytes = 0;

        for (var i = 0; i < rawFrames.Count; i++)
        {
            var frame = rawFrames[i];
            var projected = FrameViewProjector.Project(
                in frame,
                display,
                filter,
                out var raw,
                out var escaped,
                out var ctrl,
                channelAAlias,
                channelBAlias);
            rawBytes += raw;
            escapedBytes += escaped;
            controlBytes += ctrl;
            if (projected is not null)
            {
                outItems.Add(projected);
            }
        }

        return new FrameBatchTickResult(WasReset: false, outItems.Count, rawBytes, escapedBytes, controlBytes);
    }

    public FrameBatchTickResult PullDelta(
        IRawFrameStore store,
        DisplayOptions display,
        CompiledSearchFilter filter,
        List<RenderedFrameItem> outItems,
        int maxPullPerTick = DefaultMaxPullPerTick,
        string? channelAAlias = null,
        string? channelBAlias = null,
        bool allowSyncWrapReset = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(outItems);

        outItems.Clear();
        _scratch.Clear();

        var latest = store.LatestSequenceId;
        var count = store.Count;
        var oldest = store.OldestSequenceId;

        if (count == 0)
        {
            var wasCleared = _lastKnownStoreCount > 0;
            _lastKnownStoreCount = 0;
            _lastRenderedSequenceId = latest;
            return new FrameBatchTickResult(WasReset: wasCleared, 0, 0, 0, 0);
        }

        if (latest == _lastRenderedSequenceId && _lastKnownStoreCount > 0)
        {
            return default;
        }

        var wrappedOrFirst = _lastRenderedSequenceId > 0 && oldest > _lastRenderedSequenceId + 1;
        if (wrappedOrFirst)
        {
            if (!allowSyncWrapReset)
            {
                return new FrameBatchTickResult(WasReset: true, 0, 0, 0, 0);
            }

            return ProjectFullSnapshot(store, display, filter, outItems, latest, count, channelAAlias, channelBAlias);
        }

        _scratch.Clear();
        var pulled = store.CopySince(_lastRenderedSequenceId, _scratch, maxPullPerTick);
        if (pulled == 0)
        {
            return default;
        }

        // Catch a TOCTOU ring wrap between reading OldestSequenceId and CopySince.
        if (_lastRenderedSequenceId > 0 && _scratch[0].SequenceId > _lastRenderedSequenceId + 1)
        {
            _scratch.Clear();
            if (!allowSyncWrapReset)
            {
                return new FrameBatchTickResult(WasReset: true, 0, 0, 0, 0);
            }

            return ProjectFullSnapshot(store, display, filter, outItems, latest, store.Count, channelAAlias, channelBAlias);
        }

        var rawBytes = 0;
        var escapedBytes = 0;
        var controlBytes = 0;

        for (var i = 0; i < _scratch.Count; i++)
        {
            var frame = _scratch[i];
            var projected = FrameViewProjector.Project(
                in frame,
                display,
                filter,
                out var raw,
                out var escaped,
                out var ctrl,
                channelAAlias,
                channelBAlias);
            rawBytes += raw;
            escapedBytes += escaped;
            controlBytes += ctrl;
            if (projected is not null)
            {
                outItems.Add(projected);
            }
        }

        _lastRenderedSequenceId = _scratch[^1].SequenceId;
        _lastKnownStoreCount = count;

        return new FrameBatchTickResult(WasReset: false, outItems.Count, rawBytes, escapedBytes, controlBytes);
    }

    private FrameBatchTickResult ProjectFullSnapshot(
        IRawFrameStore store,
        DisplayOptions display,
        CompiledSearchFilter filter,
        List<RenderedFrameItem> outItems,
        long fallbackLatest,
        int storeCount,
        string? channelAAlias,
        string? channelBAlias)
    {
        var all = store.SnapshotAll();
        var rawTotal = 0;
        var escapedTotal = 0;
        var controlTotal = 0;

        for (var i = 0; i < all.Count; i++)
        {
            var frame = all[i];
            var projected = FrameViewProjector.Project(
                in frame,
                display,
                filter,
                out var raw,
                out var escaped,
                out var ctrl,
                channelAAlias,
                channelBAlias);
            rawTotal += raw;
            escapedTotal += escaped;
            controlTotal += ctrl;
            if (projected is not null)
            {
                outItems.Add(projected);
            }
        }

        _lastRenderedSequenceId = all.Count > 0 ? all[^1].SequenceId : fallbackLatest;
        _lastKnownStoreCount = all.Count > 0 ? all.Count : storeCount;
        return new FrameBatchTickResult(WasReset: true, outItems.Count, rawTotal, escapedTotal, controlTotal);
    }
}
