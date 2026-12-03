using System.Text;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class FrameReadQueryEngineTests
{
    private static Task<AgentResult<McpReadResult>> ReadAsync(
        FakeReadableSession session,
        McpReadRequest request,
        FrameReadQueryEngine? engine = null) =>
        (engine ?? new FrameReadQueryEngine()).ReadAsync(session, request);

    [Fact]
    public async Task TailMode_ReturnsNewestFramesAscendingAndSnapshotsHighWater()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 5_000, static i => $"frame-{i}");

        var result = await ReadAsync(session, new McpReadRequest
        {
            Direction = McpReadDirection.All,
            MaxFrames = 10,
            MaxBytes = 65_536,
        });

        Assert.True(result.Success);
        var value = result.Value!;
        Assert.Equal(
            Enumerable.Range(4_991, 10).Select(static i => (long)i),
            value.Frames.Select(static f => f.Seq));
        Assert.All(value.Frames, static f => Assert.StartsWith("frame-", f.Text, StringComparison.Ordinal));
        Assert.Equal(5_000, value.NextSeq);
        Assert.Equal(5_000, value.ScannedThroughSeq);
        Assert.Equal(McpReadResult.DeviceUntrustedSource, value.Source);
        Assert.Equal("auto", value.Framing.Mode);
        Assert.False(value.Cleared);
        Assert.False(value.Matched);
        Assert.False(value.TimedOut);
    }

    [Fact]
    public async Task ForwardScan_FromSinceSeq_ReturnsAscendingWindow()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 5_000, static i => $"frame-{i}");

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 4_500,
            Direction = McpReadDirection.All,
            MaxFrames = 100,
            MaxBytes = 65_536,
        });

        Assert.True(result.Success);
        var value = result.Value!;
        Assert.Equal(100, value.Frames.Count);
        Assert.Equal(4_501, value.Frames[0].Seq);
        Assert.Equal(4_600, value.Frames[^1].Seq);
        Assert.Equal(4_600, value.NextSeq);
        Assert.True(value.Truncated);
        Assert.False(value.EvictedBefore);
    }

    [Fact]
    public async Task ForwardScan_AppliesFiltersBeforeCaps()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(
            session.Frames,
            5_000,
            static i => i % 100 == 0 ? "MATCH" : "other");
        var engine = new FrameReadQueryEngine(new FrameReadQueryLimits { MaxScannedFrames = 5_000 });

        var result = await ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.All,
                MaxFrames = 10,
                MaxBytes = 65_536,
                FilterRegex = "^MATCH$",
            },
            engine);

        Assert.True(result.Success);
        Assert.Equal(
            Enumerable.Range(1, 10).Select(static i => (long)(i * 100)),
            result.Value!.Frames.Select(static f => f.Seq));
    }

    [Fact]
    public async Task FilteredSearch_ReachesFramesNearTheEndOfTheBuffer()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(
            session.Frames,
            5_000,
            static i => i == 4_900 ? "MATCH" : "other");
        var engine = new FrameReadQueryEngine(new FrameReadQueryLimits { MaxScannedFrames = 5_000 });

        var result = await ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.All,
                MaxFrames = 10,
                MaxBytes = 65_536,
                FilterRegex = "^MATCH$",
            },
            engine);

        Assert.True(result.Success);
        Assert.Equal([4_900L], result.Value!.Frames.Select(static f => f.Seq).ToArray());
        Assert.Equal(5_000, result.Value.NextSeq);
        Assert.False(result.Value.Truncated);
    }

    [Fact]
    public async Task Paging_RoundTrip_CoversWholeHistoryWithoutSkipsOrRepeats()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 5_000, static i => "x");
        var engine = new FrameReadQueryEngine();
        var collected = new List<long>();
        var cursor = 0L;

        for (var guard = 0; guard < 10_000; guard++)
        {
            var result = await ReadAsync(
                session,
                new McpReadRequest
                {
                    SinceSeq = cursor,
                    Direction = McpReadDirection.All,
                    MaxFrames = 37,
                    MaxBytes = 65_536,
                },
                engine);

            Assert.True(result.Success, result.Message);
            var value = result.Value!;
            collected.AddRange(value.Frames.Select(static f => f.Seq));
            Assert.True(value.NextSeq >= cursor, "next_seq must be monotonic.");
            if (value.Frames.Count == 0 && value.NextSeq == cursor)
            {
                break;
            }

            cursor = value.NextSeq;
            if (cursor >= 5_000)
            {
                break;
            }
        }

        Assert.Equal(Enumerable.Range(1, 5_000).Select(static i => (long)i), collected);
    }

    [Fact]
    public async Task MaxBytesBelowFirstFrame_TruncatesConsumesAndAdvancesCursor()
    {
        var session = new FakeReadableSession();
        session.Frames.Append(FrameReadTestData.TextFrame(1, FrameDirection.Rx, new string('A', 1_000)));
        session.Frames.Append(FrameReadTestData.TextFrame(2, FrameDirection.Rx, "B"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            MaxFrames = 100,
            MaxBytes = 256,
        });

        Assert.True(result.Success);
        var value = result.Value!;
        Assert.Single(value.Frames);
        Assert.Equal(1, value.Frames[0].Seq);
        Assert.Equal(256, value.Frames[0].Text!.Length);
        Assert.True(value.PayloadTruncated);
        Assert.Equal(1, value.NextSeq);

        var next = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = value.NextSeq,
            Direction = McpReadDirection.All,
            MaxFrames = 100,
            MaxBytes = 65_536,
        });

        Assert.True(next.Success);
        Assert.Equal(2, next.Value!.Frames[0].Seq);
    }

    [Fact]
    public async Task Utf8Truncation_RespectsCharacterBoundaries()
    {
        var session = new FakeReadableSession();
        var payload = Encoding.UTF8.GetBytes("a" + new string('é', 200));
        session.Frames.Append(FrameReadTestData.BinaryFrame(1, FrameDirection.Rx, payload));

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            MaxFrames = 10,
            MaxBytes = 256,
        });

        Assert.True(result.Success);
        var text = result.Value!.Frames[0].Text!;
        Assert.True(result.Value.PayloadTruncated);
        Assert.Equal("a" + new string('é', 127), text);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 256);
    }

    [Fact]
    public async Task Clear_SetsClearedFlagAndContinuesFromNewFrames()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 10, static i => "x");
        session.Frames.Clear();
        session.Frames.Append(FrameReadTestData.TextFrame(11, FrameDirection.Rx, "after"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 5,
            Direction = McpReadDirection.All,
            MaxFrames = 100,
            MaxBytes = 65_536,
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.Cleared);
        Assert.False(result.Value.EvictedBefore);
        Assert.Equal([11L], result.Value.Frames.Select(static f => f.Seq).ToArray());
    }

    [Fact]
    public async Task Eviction_SetsEvictedBefore()
    {
        var store = new RawFrameStore(maxFrames: 3);
        var session = new FakeReadableSession(frames: store);
        FrameReadTestData.SeedText(store, 10, static i => "x");

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 1,
            Direction = McpReadDirection.All,
            MaxFrames = 100,
            MaxBytes = 65_536,
        });

        Assert.True(result.Success);
        Assert.True(result.Value!.EvictedBefore);
        Assert.Equal([8L, 9L, 10L], result.Value.Frames.Select(static f => f.Seq).ToArray());
    }

    [Theory]
    [InlineData(McpReadDirection.Rx, new long[] { 1 })]
    [InlineData(McpReadDirection.Tx, new long[] { 2 })]
    [InlineData(McpReadDirection.Marker, new long[] { 3 })]
    [InlineData(McpReadDirection.All, new long[] { 1, 2, 3 })]
    public async Task Direction_FiltersReturnedFrames(McpReadDirection direction, long[] expected)
    {
        var session = new FakeReadableSession();
        session.Frames.Append(FrameReadTestData.TextFrame(1, FrameDirection.Rx, "rx"));
        session.Frames.Append(FrameReadTestData.TextFrame(2, FrameDirection.Tx, "tx"));
        session.Frames.Append(FrameReadTestData.TextFrame(3, FrameDirection.Marker, "marker"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = direction,
            MaxFrames = 100,
            MaxBytes = 65_536,
        });

        Assert.True(result.Success);
        Assert.Equal(expected, result.Value!.Frames.Select(static f => f.Seq).ToArray());
    }

    [Theory]
    [InlineData(McpReadChannel.A, new long[] { 1 }, new[] { "a" })]
    [InlineData(McpReadChannel.B, new long[] { 2 }, new[] { "b" })]
    [InlineData(McpReadChannel.Both, new long[] { 1, 2, 3 }, new[] { "a", "b", null })]
    public async Task BusMonitorChannel_FiltersReturnedFrames(
        McpReadChannel channel,
        long[] expected,
        string?[] expectedChannels)
    {
        var session = new FakeReadableSession(McpTabKind.BusMonitor);
        session.Frames.Append(FrameReadTestData.TextFrame(1, FrameDirection.Rx, "a", BusChannelIds.ChannelA));
        session.Frames.Append(FrameReadTestData.TextFrame(2, FrameDirection.Rx, "b", BusChannelIds.ChannelB));
        session.Frames.Append(FrameReadTestData.TextFrame(3, FrameDirection.Rx, "default"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            Channel = channel,
            MaxFrames = 100,
            MaxBytes = 65_536,
        });

        Assert.True(result.Success);
        Assert.Equal(expected, result.Value!.Frames.Select(static f => f.Seq).ToArray());
        Assert.Equal(expectedChannels, result.Value.Frames.Select(static f => f.Channel).ToArray());
    }

    [Fact]
    public async Task SerialTab_RejectsExplicitChannelFilter()
    {
        var session = new FakeReadableSession();

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Channel = McpReadChannel.A,
        });

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, result.ErrorCode);
    }

    [Fact]
    public async Task Origin_IsEmittedOnlyForTxAndMcpMarkers()
    {
        var session = new FakeReadableSession();
        session.Frames.Append(FrameReadTestData.TextFrame(1, FrameDirection.Tx, "a", origin: FrameOrigin.User));
        session.Frames.Append(FrameReadTestData.TextFrame(2, FrameDirection.Tx, "b", origin: FrameOrigin.Automation));
        session.Frames.Append(FrameReadTestData.TextFrame(3, FrameDirection.Tx, "c", origin: FrameOrigin.Mcp));
        session.Frames.Append(FrameReadTestData.TextFrame(4, FrameDirection.Rx, "d", origin: FrameOrigin.Mcp));
        session.Frames.Append(FrameReadTestData.TextFrame(5, FrameDirection.Marker, "e", origin: FrameOrigin.Mcp));
        session.Frames.Append(FrameReadTestData.TextFrame(6, FrameDirection.Marker, "f", origin: FrameOrigin.User));
        session.Frames.Append(FrameReadTestData.TextFrame(7, FrameDirection.Marker, "g"));

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            MaxFrames = 100,
            MaxBytes = 65_536,
        });

        Assert.True(result.Success);
        Assert.Equal(
            new string?[] { "user", "automation", "mcp", null, "mcp", null, null },
            result.Value!.Frames.Select(static f => f.Origin).ToArray());
    }

    [Fact]
    public async Task StripAnsi_RemovesSgrAndControlCharactersButKeepsWhitespace()
    {
        var session = new FakeReadableSession();
        const string raw = "\u001b[31mred\u001b[0m\u0001\tok\r\n";
        session.Frames.Append(FrameReadTestData.TextFrame(1, FrameDirection.Rx, raw));

        var stripped = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            StripAnsi = true,
        });

        var kept = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            StripAnsi = false,
        });

        Assert.Equal("red\tok\r\n", stripped.Value!.Frames[0].Text);
        Assert.Equal(raw, kept.Value!.Frames[0].Text);
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("wait")]
    public async Task InvalidRegex_IsRejected(string field)
    {
        var session = new FakeReadableSession();
        var request = field == "filter"
            ? new McpReadRequest { SinceSeq = 0, FilterRegex = "[" }
            : new McpReadRequest { SinceSeq = 0, WaitTimeoutMs = 100, WaitPattern = "[" };

        var result = await ReadAsync(session, request);

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.InvalidRegex, result.ErrorCode);
    }

    [Fact]
    public async Task OverlongRegex_IsRejected()
    {
        var session = new FakeReadableSession();
        var pattern = new string('a', 513);

        var filterResult = await ReadAsync(session, new McpReadRequest { SinceSeq = 0, FilterRegex = pattern });
        var waitResult = await ReadAsync(
            session,
            new McpReadRequest { SinceSeq = 0, WaitTimeoutMs = 100, WaitPattern = pattern });

        Assert.Equal(McpErrorCodes.InvalidRegex, filterResult.ErrorCode);
        Assert.Equal(McpErrorCodes.InvalidRegex, waitResult.ErrorCode);
    }

    [Fact]
    public async Task ScanBudget_FrameCount_ReturnsPartialPageThenFailsWhenEmpty()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 10, static i => "x");
        var engine = new FrameReadQueryEngine(new FrameReadQueryLimits { MaxScannedFrames = 3 });

        var partial = await ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.All,
                MaxFrames = 100,
                MaxBytes = 65_536,
            },
            engine);

        Assert.True(partial.Success);
        Assert.True(partial.Value!.ScanBudgetExceeded);
        Assert.True(partial.Value.Truncated);
        Assert.Equal(3, partial.Value.Frames.Count);
        Assert.Equal(3, partial.Value.NextSeq);

        var empty = await ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.All,
                FilterRegex = "^zzz$",
            },
            engine);

        Assert.False(empty.Success);
        Assert.Equal(McpErrorCodes.ScanBudgetExceeded, empty.ErrorCode);
    }

    [Fact]
    public async Task ScanBudget_RegexCpu_ReturnsPartialPageThenFailsWhenEmpty()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 10, static i => "x");
        var engine = new FrameReadQueryEngine(
            new FrameReadQueryLimits { MaxScannedFrames = 100, MaxRegexCpuMilliseconds = 25 },
            static () => new FakeRegexCpuMeter(10));

        var partial = await ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.All,
                MaxFrames = 100,
                MaxBytes = 65_536,
                FilterRegex = "^x$",
            },
            engine);

        Assert.True(partial.Success);
        Assert.True(partial.Value!.ScanBudgetExceeded);
        Assert.Equal(3, partial.Value.Frames.Count);
        Assert.Equal(3, partial.Value.NextSeq);

        var empty = await ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.All,
                FilterRegex = "^zzz$",
            },
            engine);

        Assert.False(empty.Success);
        Assert.Equal(McpErrorCodes.ScanBudgetExceeded, empty.ErrorCode);
    }

    [Fact]
    public async Task BaudMismatchHint_IsSetForGarbledTextAndNotForCleanAscii()
    {
        var garbled = new FakeReadableSession();
        garbled.Frames.Append(FrameReadTestData.BinaryFrame(
            1,
            FrameDirection.Rx,
            [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x0B, 0x0C, 0x0E, 0x0F, 0x10, 0x11, 0x12, 0x13]));

        var garbledResult = await ReadAsync(garbled, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            MaxFrames = 10,
            MaxBytes = 65_536,
        });

        var clean = new FakeReadableSession();
        clean.Frames.Append(FrameReadTestData.TextFrame(1, FrameDirection.Rx, "hello world"));
        var cleanResult = await ReadAsync(clean, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            MaxFrames = 10,
            MaxBytes = 65_536,
        });

        Assert.NotNull(garbledResult.Value!.Diagnostics.BaudMismatchHint);
        Assert.Null(cleanResult.Value!.Diagnostics.BaudMismatchHint);
    }

    [Fact]
    public async Task HexFormats_PopulateTheSelectedRepresentation()
    {
        var session = new FakeReadableSession();
        session.Frames.Append(FrameReadTestData.BinaryFrame(1, FrameDirection.Rx, [0x00, 0x01, 0x41]));

        var hex = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            Format = ReceiveViewMode.Hex,
        });
        var hexAscii = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            Direction = McpReadDirection.All,
            Format = ReceiveViewMode.HexAscii,
        });

        Assert.Equal("00 01 41", hex.Value!.Frames[0].Hex);
        Assert.Null(hex.Value.Frames[0].Text);
        Assert.Contains("00 01 41", hexAscii.Value!.Frames[0].HexAscii, StringComparison.Ordinal);
        Assert.Null(hexAscii.Value.Frames[0].Hex);
    }

    [Fact]
    public async Task Framing_ReflectsSessionOptions()
    {
        var session = new FakeReadableSession
        {
            FramingOptions = new FramingOptions(FramingMode.Delimiter, 20, 100, (byte)'\r'),
        };

        var result = await ReadAsync(session, new McpReadRequest { Direction = McpReadDirection.All });

        Assert.True(result.Success);
        Assert.Equal("delimiter", result.Value!.Framing.Mode);
        Assert.Equal("\\r", result.Value.Framing.Delimiter);
    }

    [Theory]
    [InlineData(0, 16_384, 0)]
    [InlineData(1_001, 16_384, 0)]
    [InlineData(100, 255, 0)]
    [InlineData(100, 65_537, 0)]
    [InlineData(100, 16_384, 30_001)]
    public async Task OutOfRangeArguments_AreRejected(int maxFrames, int maxBytes, int waitTimeoutMs)
    {
        var session = new FakeReadableSession();

        var result = await ReadAsync(session, new McpReadRequest
        {
            SinceSeq = 0,
            MaxFrames = maxFrames,
            MaxBytes = maxBytes,
            WaitTimeoutMs = waitTimeoutMs,
        });

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, result.ErrorCode);
    }
}
