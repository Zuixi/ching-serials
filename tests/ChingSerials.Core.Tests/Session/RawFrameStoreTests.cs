using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

public sealed class RawFrameStoreTests
{
    private static readonly DateTimeOffset _t0 = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Append_EnforcesMaxFramesCapacityAndTracksEvictions()
    {
        var store = new RawFrameStore(maxFrames: 4, maxTotalBytes: 1024);

        for (var i = 1; i <= 6; i++)
        {
            store.Append(new DataFrame(i, _t0.AddMilliseconds(i), FrameDirection.Rx, new byte[] { (byte)i }));
        }

        Assert.Equal(4, store.Count);
        Assert.Equal(4, store.TotalBytes);
        Assert.Equal(2, store.EvictedFrameCount);
        Assert.Equal(3, store.OldestSequenceId);
        Assert.Equal(6, store.LatestSequenceId);

        var all = store.SnapshotAll();
        Assert.Equal([3L, 4L, 5L, 6L], all.Select(static f => f.SequenceId).ToArray());
    }

    [Fact]
    public void Append_EnforcesMaxTotalBytesWhileAlwaysKeepingNewestFrame()
    {
        var store = new RawFrameStore(maxFrames: 100, maxTotalBytes: 10);

        store.Append(new DataFrame(1, _t0, FrameDirection.Rx, new byte[6]));
        store.Append(new DataFrame(2, _t0, FrameDirection.Rx, new byte[6]));

        Assert.Equal(1, store.Count);
        Assert.Equal(6, store.TotalBytes);
        Assert.Equal(2, store.OldestSequenceId);
        Assert.Equal(1, store.EvictedFrameCount);

        // Single frame larger than MaxTotalBytes is still kept.
        store.Append(new DataFrame(3, _t0, FrameDirection.Rx, new byte[25]));
        Assert.Equal(1, store.Count);
        Assert.Equal(25, store.TotalBytes);
        Assert.Equal(3, store.OldestSequenceId);
    }

    [Fact]
    public void CopySince_ReturnsExactDeltasAndRespectsMaxCount()
    {
        var store = new RawFrameStore(maxFrames: 10, maxTotalBytes: 1024);
        for (var i = 1; i <= 8; i++)
        {
            store.Append(new DataFrame(i, _t0, FrameDirection.Rx, new byte[] { (byte)i }));
        }

        var delta = new List<DataFrame>();
        var copied1 = store.CopySince(3, delta, maxCount: 3);
        Assert.Equal(3, copied1);
        Assert.Equal([4L, 5L, 6L], delta.Select(static f => f.SequenceId).ToArray());

        delta.Clear();
        var copied2 = store.CopySince(6, delta, maxCount: 10);
        Assert.Equal(2, copied2);
        Assert.Equal([7L, 8L], delta.Select(static f => f.SequenceId).ToArray());

        delta.Clear();
        Assert.Equal(0, store.CopySince(8, delta));
    }

    [Fact]
    public void Clear_EmptiesBufferButPreservesMonotonicLatestSequenceId()
    {
        var store = new RawFrameStore(maxFrames: 10, maxTotalBytes: 1024);
        store.Append(new DataFrame(1, _t0, FrameDirection.Rx, new byte[] { 1 }));
        store.Append(new DataFrame(2, _t0, FrameDirection.Rx, new byte[] { 2 }));

        store.Clear();

        Assert.Equal(0, store.Count);
        Assert.Equal(0, store.TotalBytes);
        Assert.Equal(0, store.OldestSequenceId);
        Assert.Equal(2, store.LatestSequenceId);

        store.Append(new DataFrame(3, _t0, FrameDirection.Rx, new byte[] { 3 }));
        Assert.Equal(1, store.Count);
        Assert.Equal(3, store.OldestSequenceId);
        Assert.Equal(3, store.LatestSequenceId);
    }

    [Fact]
    public async Task ConcurrentWriterAndReader_MaintainsMonotonicSequenceOrderWithoutExceptions()
    {
        var store = new RawFrameStore(maxFrames: 500, maxTotalBytes: 1024 * 1024);
        const int totalFrames = 15_000;

        var writerTask = Task.Run(() =>
        {
            for (var i = 1; i <= totalFrames; i++)
            {
                store.Append(new DataFrame(i, _t0, FrameDirection.Rx, new byte[16]));
            }
        });

        var readerTask = Task.Run(() =>
        {
            long lastSeq = 0;
            var batch = new List<DataFrame>(256);
            while (lastSeq < totalFrames)
            {
                batch.Clear();
                var count = store.CopySince(lastSeq, batch, maxCount: 256);
                for (var i = 0; i < count; i++)
                {
                    Assert.True(batch[i].SequenceId > lastSeq);
                    lastSeq = batch[i].SequenceId;
                }

                if (count == 0)
                {
                    Thread.Yield();
                }
            }
        });

        await Task.WhenAll(writerTask, readerTask);

        Assert.Equal(500, store.Count);
        Assert.Equal(totalFrames, store.LatestSequenceId);
        Assert.Equal(totalFrames - 500, store.EvictedFrameCount);
    }

    [Fact]
    public void TrafficCounterTap_CountsRxTxTotalsAndRollingRateAndIgnoresMarkers()
    {
        var tap = new TrafficCounterTap();

        tap.OnFrame(new DataFrame(1, _t0, FrameDirection.Rx, new byte[100]));
        tap.OnFrame(new DataFrame(2, _t0, FrameDirection.Tx, new byte[40]));
        tap.OnFrame(new DataFrame(3, _t0, FrameDirection.Marker, new byte[20]));

        var snapshot = tap.GetSnapshot();
        Assert.Equal(100, snapshot.RxBytes);
        Assert.Equal(40, snapshot.TxBytes);
        Assert.Equal(1, snapshot.RxFrames);
        Assert.Equal(1, snapshot.TxFrames);
        Assert.True(snapshot.RxBytesPerSecond >= 100);
        Assert.True(snapshot.TxBytesPerSecond >= 40);

        tap.Reset();
        var afterReset = tap.GetSnapshot();
        Assert.Equal(0, afterReset.RxBytes);
        Assert.Equal(0, afterReset.TxBytes);
        Assert.Equal(0, afterReset.RxFrames);
        Assert.Equal(0, afterReset.TxFrames);
    }

    [Fact]
    public void Append_OutOfOrderSequenceId_ThrowsArgumentOutOfRangeException()
    {
        var store = new RawFrameStore(maxFrames: 10, maxTotalBytes: 1024);
        store.Append(new DataFrame(5, _t0, FrameDirection.Rx, new byte[] { 1 }));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            store.Append(new DataFrame(4, _t0, FrameDirection.Rx, new byte[] { 2 })));
    }

    [Fact]
    public void SetCapacity_ExpandAndShrink_PreservesNewestFramesAndTracksEvictions()
    {
        var store = new RawFrameStore(maxFrames: 4, maxTotalBytes: 1024);
        for (var i = 1; i <= 5; i++)
        {
            store.Append(new DataFrame(i, _t0.AddMilliseconds(i), FrameDirection.Rx, new byte[] { (byte)i, 0 }));
        }

        // Wrapped ring currently holds [2, 3, 4, 5], EvictedFrameCount = 1.
        Assert.Equal([2L, 3L, 4L, 5L], store.SnapshotAll().Select(static f => f.SequenceId).ToArray());

        // Expand capacity: preserves order & all items, updates MaxFrames.
        store.SetCapacity(maxFrames: 8, maxTotalBytes: 2048);
        Assert.Equal(8, store.MaxFrames);
        Assert.Equal(2048, store.MaxTotalBytes);
        Assert.Equal(4, store.Count);
        Assert.Equal(1, store.EvictedFrameCount);
        Assert.Equal([2L, 3L, 4L, 5L], store.SnapshotAll().Select(static f => f.SequenceId).ToArray());

        store.Append(new DataFrame(6, _t0.AddMilliseconds(6), FrameDirection.Rx, new byte[] { 6, 0 }));
        Assert.Equal([2L, 3L, 4L, 5L, 6L], store.SnapshotAll().Select(static f => f.SequenceId).ToArray());

        // Shrink capacity: retains newest 3 frames [4, 5, 6] and increments eviction count by 2.
        store.SetCapacity(maxFrames: 3, maxTotalBytes: 1024);
        Assert.Equal(3, store.MaxFrames);
        Assert.Equal(3, store.Count);
        Assert.Equal(6, store.TotalBytes);
        Assert.Equal(3, store.EvictedFrameCount);
        Assert.Equal(4, store.OldestSequenceId);
        Assert.Equal(6, store.LatestSequenceId);
        Assert.Equal([4L, 5L, 6L], store.SnapshotAll().Select(static f => f.SequenceId).ToArray());

        // Shrink byte budget below total bytes: keeps at least the newest single frame.
        store.SetCapacity(maxFrames: 3, maxTotalBytes: 1);
        Assert.Equal(1, store.Count);
        Assert.Equal(2, store.TotalBytes);
        Assert.Equal(5, store.EvictedFrameCount);
        Assert.Equal(6, store.OldestSequenceId);
        Assert.Equal([6L], store.SnapshotAll().Select(static f => f.SequenceId).ToArray());
    }

    [Fact]
    public void SetCapacity_AutoScalesByteBudgetAndRejectsNonPositiveArguments()
    {
        var store = new RawFrameStore(maxFrames: 10, maxTotalBytes: 1024);

        store.SetCapacity(maxFrames: 50_000);
        Assert.Equal(50_000, store.MaxFrames);
        Assert.Equal(80_000_000L, store.MaxTotalBytes);

        store.SetCapacity(maxFrames: 100_000);
        Assert.Equal(100_000, store.MaxFrames);
        Assert.Equal(128L * 1024 * 1024, store.MaxTotalBytes);

        Assert.Throws<ArgumentOutOfRangeException>(() => store.SetCapacity(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SetCapacity(10, 0));
    }

    [Fact]
    public void TrafficCounterTap_WithCustomTimeProvider_ComputesRollingWindowFromStartTimestamp()
    {
        var clock = new SteppingTimeProvider(initialTimestamp: 500_000);
        var tap = new TrafficCounterTap(clock);

        tap.OnFrame(new DataFrame(1, _t0, FrameDirection.Rx, new byte[128]));
        Assert.Equal(128, tap.GetSnapshot().RxBytesPerSecond);

        // Advance 600 ms (still inside 1-second rolling window).
        clock.AdvanceMilliseconds(600);
        tap.OnFrame(new DataFrame(2, _t0, FrameDirection.Rx, new byte[64]));
        Assert.Equal(192, tap.GetSnapshot().RxBytesPerSecond);

        // Advance another 500 ms (1100 ms total -> first bucket expired, second bucket remains).
        clock.AdvanceMilliseconds(500);
        Assert.Equal(64, tap.GetSnapshot().RxBytesPerSecond);

        // Advance past full window -> rate drops to zero while totals remain intact.
        clock.AdvanceMilliseconds(1200);
        var finalSnapshot = tap.GetSnapshot();
        Assert.Equal(0, finalSnapshot.RxBytesPerSecond);
        Assert.Equal(192, finalSnapshot.RxBytes);
        Assert.Equal(2, finalSnapshot.RxFrames);
    }

    [Fact]
    public void CopyLatest_ReturnsNewestFramesInAscendingSequenceOrder()
    {
        var store = new RawFrameStore(maxFrames: 32, maxTotalBytes: 4096);
        for (var i = 1; i <= 10; i++)
        {
            store.Append(new DataFrame(i, _t0.AddMilliseconds(i), FrameDirection.Rx, new byte[] { (byte)i }));
        }

        var destination = new List<DataFrame>();
        var copied = store.CopyLatest(destination, 3);

        Assert.Equal(3, copied);
        Assert.Equal([8L, 9L, 10L], destination.Select(static f => f.SequenceId).ToArray());

        var all = new List<DataFrame>();
        Assert.Equal(10, store.CopyLatest(all, 100));
        Assert.Equal(Enumerable.Range(1, 10).Select(static i => (long)i).ToArray(), all.Select(static f => f.SequenceId).ToArray());

        Assert.Throws<ArgumentOutOfRangeException>(() => store.CopyLatest(new List<DataFrame>(), 0));
    }

    [Fact]
    public void ClearedThroughSequenceId_TracksTheLatestSequenceAtEachClear()
    {
        var store = new RawFrameStore();

        Assert.Equal(0, store.ClearedThroughSequenceId);

        for (var i = 1; i <= 5; i++)
        {
            store.Append(new DataFrame(i, _t0.AddMilliseconds(i), FrameDirection.Rx, new byte[] { (byte)i }));
        }

        store.Clear();
        Assert.Equal(5, store.ClearedThroughSequenceId);
        Assert.Equal(5, store.LatestSequenceId);

        store.Append(new DataFrame(6, _t0.AddMilliseconds(6), FrameDirection.Rx, new byte[] { 6 }));
        Assert.Equal(5, store.ClearedThroughSequenceId);

        store.Clear();
        Assert.Equal(6, store.ClearedThroughSequenceId);
    }

    [Fact]
    public void NullFrameStore_CopyLatestAndClearedThrough_AreNeutral()
    {
        var store = NullFrameStore.Instance;
        var destination = new List<DataFrame>();

        Assert.Equal(0, store.CopyLatest(destination, 10));
        Assert.Empty(destination);
        Assert.Equal(0, store.ClearedThroughSequenceId);
    }

    private sealed class SteppingTimeProvider(long initialTimestamp) : TimeProvider
    {
        private long _timestamp = initialTimestamp;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => _timestamp;

        public void AdvanceMilliseconds(long ms) => _timestamp += ms;
    }
}
