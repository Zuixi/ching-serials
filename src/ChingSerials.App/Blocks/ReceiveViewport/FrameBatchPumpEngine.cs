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

    public void ResetCursor(long sequenceId, int storeCount)
    {
        _lastRenderedSequenceId = sequenceId;
        _lastKnownStoreCount = storeCount;
    }

    public FrameBatchTickResult PullDelta(
        IRawFrameStore store,
        DisplayOptions display,
        CompiledSearchFilter filter,
        List<RenderedFrameItem> outItems,
        int maxPullPerTick = DefaultMaxPullPerTick,
        string? channelAAlias = null,
        string? channelBAlias = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(outItems);

        outItems.Clear();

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

            _lastRenderedSequenceId = all.Count > 0 ? all[^1].SequenceId : latest;
            _lastKnownStoreCount = count;
            return new FrameBatchTickResult(WasReset: true, outItems.Count, rawTotal, escapedTotal, controlTotal);
        }

        _scratch.Clear();
        var pulled = store.CopySince(_lastRenderedSequenceId, _scratch, maxPullPerTick);
        if (pulled == 0)
        {
            return default;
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
}
