using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class FrameReadQueryEngineWaitTests
{
    private static Task<AgentResult<McpReadResult>> ReadAsync(
        FakeReadableSession session,
        McpReadRequest request,
        FrameReadQueryEngine? engine = null) =>
        (engine ?? new FrameReadQueryEngine()).ReadAsync(session, request);

    [Fact]
    public async Task WaitPattern_MatchesLiveRxFrame()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 10, static i => "idle");
        session.OnAttach = tap => tap.OnFrame(FrameReadTestData.TextFrame(11, FrameDirection.Rx, "OK"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 500,
            WaitPattern = "OK",
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.Matched);
        Assert.False(result.Value.TimedOut);
        Assert.Equal([11L], result.Value.Frames.Select(static f => f.Seq).ToArray());
        Assert.Equal(11, result.Value.NextSeq);
    }

    [Fact]
    public async Task WaitPattern_IgnoresTxFramesWhenDirectionIsRx()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 10, static i => "idle");
        session.OnAttach = tap => tap.OnFrame(FrameReadTestData.TextFrame(11, FrameDirection.Tx, "OK"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 80,
            WaitPattern = "OK",
        });

        Assert.True(result.Success);
        Assert.False(result.Value!.Matched);
        Assert.True(result.Value.TimedOut);
        Assert.Empty(result.Value.Frames);
    }

    [Fact]
    public async Task WaitPatternWithSettle_CollectsUntilIdle()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 10, static i => "idle");
        session.OnAttach = tap =>
        {
            tap.OnFrame(FrameReadTestData.TextFrame(11, FrameDirection.Rx, "OK"));
            tap.OnFrame(FrameReadTestData.TextFrame(12, FrameDirection.Rx, "more-1"));
            tap.OnFrame(FrameReadTestData.TextFrame(13, FrameDirection.Rx, "more-2"));
        };

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 500,
            WaitPattern = "OK",
            SettleIdleMs = 30,
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.Matched);
        Assert.False(result.Value.TimedOut);
        Assert.Equal([11L, 12L, 13L], result.Value.Frames.Select(static f => f.Seq).ToArray());
    }

    [Fact]
    public async Task SettleWithoutPattern_WaitsForFirstFrameThenSilence()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 10, static i => "idle");
        session.OnAttach = tap =>
        {
            tap.OnFrame(FrameReadTestData.TextFrame(11, FrameDirection.Rx, "first"));
            tap.OnFrame(FrameReadTestData.TextFrame(12, FrameDirection.Rx, "second"));
        };

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 500,
            SettleIdleMs = 30,
        });

        Assert.True(result.Success);
        Assert.False(result.Value!.Matched);
        Assert.False(result.Value.TimedOut);
        Assert.Equal([11L, 12L], result.Value.Frames.Select(static f => f.Seq).ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task WaitWithoutIncomingFrames_TimesOut(int settleIdleMs)
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 5, static i => "idle");

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 60,
            SettleIdleMs = settleIdleMs,
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.TimedOut);
        Assert.False(result.Value.Matched);
        Assert.Empty(result.Value.Frames);
    }

    [Fact]
    public async Task ForcedChannelFull_ReturnsWaitOverflow()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 5, static i => "idle");
        session.OnAttach = tap =>
        {
            for (var seq = 6L; seq <= 11L; seq++)
            {
                tap.OnFrame(FrameReadTestData.TextFrame(seq, FrameDirection.Rx, "x"));
            }
        };
        var engine = new FrameReadQueryEngine(new FrameReadQueryLimits { WaitChannelCapacity = 2 });

        var result = await ReadAsync(
            session,
            new McpReadRequest
            {
                Direction = McpReadDirection.Rx,
                WaitTimeoutMs = 200,
            },
            engine);

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.WaitOverflow, result.ErrorCode);
        Assert.Contains("4 frame(s) lost", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DataLossMarker_BeforeMatch_ReportsExactDroppedCount()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 5, static i => "idle");
        session.OnAttach = tap =>
            tap.OnFrame(FrameReadTestData.TextFrame(6, FrameDirection.Marker, "marker:data_loss:128"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 200,
        });

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.WaitOverflow, result.ErrorCode);
        Assert.Contains("1 frame(s) lost", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitMode_PreservesEvictedBefore()
    {
        var store = new RawFrameStore(maxFrames: 3);
        FrameReadTestData.SeedText(store, 5, static i => $"frame-{i}");
        var session = new FakeReadableSession(frames: store);

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 100,
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.EvictedBefore);
        Assert.False(result.Value.Cleared);
        Assert.Equal([3L, 4L, 5L], result.Value.Frames.Select(static f => f.Seq).ToArray());
        Assert.Equal(5, result.Value.NextSeq);
    }

    [Fact]
    public async Task WaitMode_PreservesCleared()
    {
        var store = new RawFrameStore();
        FrameReadTestData.SeedText(store, 5, static i => $"frame-{i}");
        store.Clear();
        var session = new FakeReadableSession(frames: store);

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 60,
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.Cleared);
        Assert.False(result.Value.EvictedBefore);
        Assert.True(result.Value.TimedOut);
        Assert.Empty(result.Value.Frames);
    }

    [Fact]
    public async Task DataLossMarker_AfterMatch_SetsOverflowed()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 5, static i => "idle");
        session.OnAttach = tap =>
        {
            tap.OnFrame(FrameReadTestData.TextFrame(6, FrameDirection.Rx, "OK"));
            tap.OnFrame(FrameReadTestData.TextFrame(7, FrameDirection.Marker, "marker:data_loss:128"));
        };

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 500,
            WaitPattern = "OK",
            SettleIdleMs = 30,
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.Matched);
        Assert.True(result.Value.Overflowed);
        Assert.Equal(1, result.Value.DroppedFrames);
    }

    [Fact]
    public async Task GapInjectionBetweenAttachAndSnapshot_IsDeduplicated()
    {
        var store = new RawFrameStore();
        var session = new FakeReadableSession(frames: store);
        FrameReadTestData.SeedText(store, 5, static i => $"frame-{i}");
        session.OnAttach = tap =>
        {
            store.Append(FrameReadTestData.TextFrame(6, FrameDirection.Rx, "six"));
            store.Append(FrameReadTestData.TextFrame(7, FrameDirection.Rx, "seven"));
            tap.OnFrame(FrameReadTestData.TextFrame(5, FrameDirection.Rx, "five"));
            tap.OnFrame(FrameReadTestData.TextFrame(6, FrameDirection.Rx, "six"));
            tap.OnFrame(FrameReadTestData.TextFrame(7, FrameDirection.Rx, "seven"));
        };

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 5,
            Direction = McpReadDirection.Rx,
            WaitTimeoutMs = 200,
            SettleIdleMs = 20,
        });

        Assert.True(result.Success);
        Assert.Equal([6L, 7L], result.Value!.Frames.Select(static f => f.Seq).ToArray());
        Assert.Equal(7, result.Value.NextSeq);
    }

    [Fact]
    public async Task TailHighWater_DoesNotSkipFramesAppendedDuringCopy()
    {
        var raw = new RawFrameStore();
        FrameReadTestData.SeedText(raw, 10, static i => $"frame-{i}");
        var hook = new CopyLatestHookStore(
            raw,
            () => raw.Append(FrameReadTestData.TextFrame(11, FrameDirection.Rx, "late")));
        var session = new FakeReadableSession(frames: hook);

        var tail = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.All,
            MaxFrames = 5,
            MaxBytes = 65_536,
        });

        Assert.True(tail.Success);
        Assert.Equal([6L, 7L, 8L, 9L, 10L], tail.Value!.Frames.Select(static f => f.Seq).ToArray());
        Assert.Equal(10, tail.Value.NextSeq);

        var followUp = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = tail.Value.NextSeq,
            Direction = McpReadDirection.All,
            MaxFrames = 10,
            MaxBytes = 65_536,
        });

        Assert.True(followUp.Success);
        Assert.Equal([11L], followUp.Value!.Frames.Select(static f => f.Seq).ToArray());
    }

    /// <summary>Delegating store that appends a frame once, right before the first CopyLatest.</summary>
    private sealed class CopyLatestHookStore(IRawFrameStore inner, Action onFirstCopyLatest) : IRawFrameStore
    {
        private int _injected;

        public int Count => inner.Count;

        public long TotalBytes => inner.TotalBytes;

        public long EvictedFrameCount => inner.EvictedFrameCount;

        public long LatestSequenceId => inner.LatestSequenceId;

        public long OldestSequenceId => inner.OldestSequenceId;

        public int MaxFrames => inner.MaxFrames;

        public long MaxTotalBytes => inner.MaxTotalBytes;

        public long ClearedThroughSequenceId => inner.ClearedThroughSequenceId;

        public void Append(in DataFrame frame) => inner.Append(in frame);

        public int CopySince(long afterSequenceId, List<DataFrame> destination, int maxCount = 2000) =>
            inner.CopySince(afterSequenceId, destination, maxCount);

        public int CopyLatest(List<DataFrame> destination, int maxCount)
        {
            if (Interlocked.Exchange(ref _injected, 1) == 0)
            {
                onFirstCopyLatest();
            }

            return inner.CopyLatest(destination, maxCount);
        }

        public IReadOnlyList<DataFrame> SnapshotAll() => inner.SnapshotAll();

        public void SetCapacity(int maxFrames, long? maxTotalBytes = null) =>
            inner.SetCapacity(maxFrames, maxTotalBytes);

        public void Clear() => inner.Clear();
    }
}
