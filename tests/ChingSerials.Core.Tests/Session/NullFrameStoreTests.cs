using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

public sealed class NullFrameStoreTests
{
    [Fact]
    public void Instance_IsSharedSingleton()
    {
        Assert.Same(NullFrameStore.Instance, NullFrameStore.Instance);
    }

    [Fact]
    public void AppendAndQueries_RetainNothingWhileSatisfyingInvariants()
    {
        var store = NullFrameStore.Instance;
        var frame = new DataFrame(42, DateTimeOffset.UtcNow, FrameDirection.Rx, new byte[] { 0x01, 0x02 }, BusChannelIds.ChannelA);

        store.Append(in frame);

        Assert.Equal(0, store.Count);
        Assert.Equal(0, store.TotalBytes);
        Assert.Equal(0, store.EvictedFrameCount);
        Assert.Equal(0, store.LatestSequenceId);
        Assert.Equal(0, store.OldestSequenceId);
        Assert.Equal(0, store.MaxFrames);
        Assert.Equal(0, store.MaxTotalBytes);

        var destination = new List<DataFrame>();
        Assert.Equal(0, store.CopySince(0, destination));
        Assert.Empty(destination);
        Assert.Empty(store.SnapshotAll());

        store.Clear();
        store.SetCapacity(1_000, 1024);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void InvalidArguments_AreRejected()
    {
        var store = NullFrameStore.Instance;

        Assert.Throws<ArgumentNullException>(() => store.CopySince(0, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.CopySince(0, [], maxCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SetCapacity(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SetCapacity(10, 0));
    }
}
