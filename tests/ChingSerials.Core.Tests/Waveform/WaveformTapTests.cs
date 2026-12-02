using System.Buffers.Binary;
using System.Text;
using ChingSerials.Core.Waveform;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChingSerials.Core.Tests.Waveform;

public sealed class WaveformTapTests
{
    private static readonly byte[] _justFloatTail = [0x00, 0x00, 0x80, 0x7F];

    [Fact]
    public async Task OnFrame_DisabledByDefault_AndIgnoresTxFrames()
    {
        await using var tap = new WaveformTap();
        Assert.False(tap.IsEnabled);

        var now = DateTimeOffset.UtcNow;
        tap.OnFrame(new DataFrame(1, now, FrameDirection.Rx, Encoding.UTF8.GetBytes("V=3.31V\n")));
        await tap.DrainAsync();
        Assert.Empty(tap.GetChannels());

        tap.IsEnabled = true;
        tap.OnFrame(new DataFrame(2, now, FrameDirection.Tx, Encoding.UTF8.GetBytes("V=9.99V\n")));
        await tap.DrainAsync();
        Assert.Empty(tap.GetChannels());
    }

    [Fact]
    public async Task Markers_ConnectedReconnectedAndDeviceRemoved_NeverSwallowFirstCleanFrame_WhileDataLossResyncs()
    {
        await using var tap = new WaveformTap();
        tap.Configure(new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat));
        tap.IsEnabled = true;

        var t0 = DateTimeOffset.UtcNow;
        var frameA = EncodeJustFloat(1.25f, 2.5f);
        var frameB = EncodeJustFloat(3.75f, 4.5f);
        var frameC = EncodeJustFloat(8.0f, 9.0f);

        // Clean connect marker followed immediately by first valid JustFloat frame: MUST NOT be swallowed!
        tap.OnFrame(new DataFrame(1, t0, FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:connected:COM5")));
        tap.OnFrame(new DataFrame(2, t0.AddMilliseconds(10), FrameDirection.Rx, frameA));
        await tap.DrainAsync();

        var ch0 = tap.SnapshotChannel(0);
        Assert.Single(ch0);
        Assert.Equal(1.25, ch0[0].Value, precision: 5);
        Assert.Equal(0, tap.Status.ResyncCount);

        // Unplug mid-frame -> device_removed resets partial bytes cleanly; reconnected + valid frameB must parse cleanly!
        tap.OnFrame(new DataFrame(3, t0.AddMilliseconds(20), FrameDirection.Rx, frameA.AsMemory()[..5]));
        tap.OnFrame(new DataFrame(4, t0.AddMilliseconds(25), FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:device_removed:COM5")));
        tap.OnFrame(new DataFrame(5, t0.AddMilliseconds(30), FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:reconnected:COM9")));
        tap.OnFrame(new DataFrame(6, t0.AddMilliseconds(40), FrameDirection.Rx, frameB));
        await tap.DrainAsync();

        ch0 = tap.SnapshotChannel(0);
        Assert.Equal(2, ch0.Count);
        Assert.Equal(3.75, ch0[1].Value, precision: 5);
        Assert.Equal(0, tap.Status.ResyncCount);

        // Mid-stream marker:data_loss -> MUST arm discontinuity resync, discard torn post-gap fragment, and parse frameC!
        tap.OnFrame(new DataFrame(7, t0.AddMilliseconds(50), FrameDirection.Rx, frameB.AsMemory()[..5]));
        tap.OnFrame(new DataFrame(8, t0.AddMilliseconds(55), FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:data_loss:64")));
        tap.OnFrame(new DataFrame(9, t0.AddMilliseconds(60), FrameDirection.Rx, EncodeJustFloat(999.0f).Concat(frameC).ToArray()));
        await tap.DrainAsync();

        ch0 = tap.SnapshotChannel(0);
        Assert.Equal(3, ch0.Count);
        Assert.Equal(8.0, ch0[2].Value, precision: 5);
        Assert.Equal(1, tap.Status.ResyncCount);
    }

    [Fact]
    public async Task CoalescedJustFloatBurst_InterpolatesStrictlyAscendingTimestamps()
    {
        await using var tap = new WaveformTap();
        tap.Configure(new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat));
        tap.IsEnabled = true;

        var t0 = DateTimeOffset.UtcNow;
        tap.OnFrame(new DataFrame(1, t0, FrameDirection.Rx, EncodeJustFloat(0.0f)));

        // Coalesce 20 JustFloat frames inside a single DataFrame arriving 20 ms later.
        var burst = new List<byte>();
        for (var i = 1; i <= 20; i++)
        {
            burst.AddRange(EncodeJustFloat(i));
        }

        tap.OnFrame(new DataFrame(2, t0.AddMilliseconds(20), FrameDirection.Rx, burst.ToArray()));
        await tap.DrainAsync();

        var xs = new double[32];
        var ys = new double[32];
        var count = tap.CopyOrderedWindow(0, xs, ys, WaveformXAxisMode.TimeSeconds, out _);

        Assert.Equal(21, count);
        for (var i = 1; i < count; i++)
        {
            Assert.True(xs[i] > xs[i - 1], $"Expected strictly ascending interpolated timestamp at {i}: {xs[i]} <= {xs[i - 1]}");
        }

        Assert.Equal(0.020, xs[20], precision: 6);
    }

    [Fact]
    public async Task CoalescedBurstAfterLongIdleGap_ClampsInterpolationSpanNearArrival()
    {
        await using var tap = new WaveformTap();
        tap.Configure(new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat));
        tap.IsEnabled = true;

        var t0 = DateTimeOffset.UtcNow;
        tap.OnFrame(new DataFrame(1, t0, FrameDirection.Rx, EncodeJustFloat(0.0f)));

        var burst = new List<byte>();
        for (var i = 1; i <= 20; i++)
        {
            burst.AddRange(EncodeJustFloat(i));
        }

        // 30-second silence before a coalesced burst must stay clustered within 250 ms of arrival.
        tap.OnFrame(new DataFrame(2, t0.AddSeconds(30), FrameDirection.Rx, burst.ToArray()));
        await tap.DrainAsync();

        var xs = new double[32];
        var ys = new double[32];
        var count = tap.CopyOrderedWindow(0, xs, ys, WaveformXAxisMode.TimeSeconds, out _);

        Assert.Equal(21, count);
        Assert.Equal(0.0, xs[0], precision: 6);
        Assert.True(xs[1] >= 29.75, $"Expected burst start >= 29.75s, got {xs[1]}");
        Assert.Equal(30.0, xs[20], precision: 6);
        for (var i = 1; i < count; i++)
        {
            Assert.True(xs[i] > xs[i - 1], $"Non-ascending timestamp at {i}: {xs[i]} <= {xs[i - 1]}");
        }
    }

    [Fact]
    public async Task IsEnabled_MidStreamToggle_ResyncsStalePartialBytesWithoutSwallowingInitialCleanFrame()
    {
        await using var tap = new WaveformTap();
        tap.Configure(new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat));
        tap.IsEnabled = true;

        var t0 = DateTimeOffset.UtcNow;
        var frame1 = EncodeJustFloat(1.0f, 2.0f);
        var frame2 = EncodeJustFloat(7.0f, 8.0f);

        // Initial false -> true must NOT swallow the first clean frame.
        tap.OnFrame(new DataFrame(1, t0, FrameDirection.Rx, frame1));
        tap.OnFrame(new DataFrame(2, t0.AddMilliseconds(10), FrameDirection.Rx, frame1.AsMemory()[..5]));
        await tap.DrainAsync();
        Assert.Single(tap.SnapshotChannel(0));

        // Disable mid-stream (simulates Alt+W -> LogOnly -> Split) with torn bytes arriving on re-enable.
        tap.IsEnabled = false;
        tap.OnFrame(new DataFrame(3, t0.AddMilliseconds(20), FrameDirection.Rx, EncodeJustFloat(555.0f)));
        tap.IsEnabled = true;

        var postResume = EncodeJustFloat(999.0f).Concat(frame2).ToArray();
        tap.OnFrame(new DataFrame(4, t0.AddMilliseconds(30), FrameDirection.Rx, postResume));
        await tap.DrainAsync();

        var snapshot = tap.SnapshotChannel(0);
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(1.0, snapshot[0].Value, precision: 5);
        Assert.Equal(7.0, snapshot[1].Value, precision: 5);
        Assert.Equal(1, tap.Status.ResyncCount);
    }

    [Fact]
    public async Task SourceChannelFilter_AndDropOldestBackpressure_TrackDropsAndResync()
    {
        await using var tap = new WaveformTap(channelCapacity: 4);
        tap.Configure(new WaveformParserOptions(
            Protocol: WaveformProtocolKind.CsvFireWater,
            SourceChannelFilter: BusChannelIds.ChannelB));
        tap.IsEnabled = true;

        var t0 = DateTimeOffset.UtcNow;

        // Channel A frames must be filtered out completely.
        for (var i = 0; i < 20; i++)
        {
            tap.OnFrame(new DataFrame(i + 1, t0.AddMilliseconds(i), FrameDirection.Rx, Encoding.UTF8.GetBytes("999.0\n"), BusChannelIds.ChannelA));
        }

        await tap.DrainAsync();
        Assert.Empty(tap.GetChannels());

        // Flood Channel B rapidly into capacity=2 DropOldest queue to guarantee drops, then finish with clean frame.
        await using var dropTap = new WaveformTap(channelCapacity: 2);
        dropTap.Configure(new WaveformParserOptions(
            Protocol: WaveformProtocolKind.JustFloat,
            SourceChannelFilter: BusChannelIds.ChannelB));
        dropTap.IsEnabled = true;

        var validFrame = EncodeJustFloat(1.0f, 2.0f);
        var finalFrame = EncodeJustFloat(7.5f, 8.5f);

        for (var i = 1; i <= 2000; i++)
        {
            dropTap.OnFrame(new DataFrame(100 + i, t0.AddMilliseconds(i), FrameDirection.Rx, validFrame, BusChannelIds.ChannelB));
        }

        await dropTap.DrainAsync();
        dropTap.OnFrame(new DataFrame(9999, t0.AddSeconds(5), FrameDirection.Rx, finalFrame, BusChannelIds.ChannelB));
        await dropTap.DrainAsync();

        Assert.True(dropTap.Status.DroppedFramesCount > 0);
        Assert.True(dropTap.Status.ResyncCount > 0);
        var lastSnapshot = dropTap.SnapshotChannel(0);
        Assert.Equal(7.5, lastSnapshot[^1].Value, precision: 5);
    }

    [Fact]
    public async Task RenameChannel_MaxChannelsCap_OutOfRangeCopy_AndWideCsvExport()
    {
        await using var tap = new WaveformTap();
        tap.IsEnabled = true;

        var t0 = DateTimeOffset.UtcNow;
        tap.OnFrame(new DataFrame(1, t0, FrameDirection.Rx, Encoding.UTF8.GetBytes("V=3.31V T=42.5C\n")));
        tap.OnFrame(new DataFrame(2, t0.AddMilliseconds(50), FrameDirection.Rx, Encoding.UTF8.GetBytes("T=43.0C\n")));

        // Emit 20 distinct keys -> total channels must stay capped at MaxChannels (16).
        var manyKeys = string.Join(' ', Enumerable.Range(0, 20).Select(static i => $"K{i}={i}")) + "\n";
        tap.OnFrame(new DataFrame(3, t0.AddMilliseconds(100), FrameDirection.Rx, Encoding.UTF8.GetBytes(manyKeys)));
        await tap.DrainAsync();

        Assert.Equal(IWaveformEngine.MaxChannels, tap.GetChannels().Count);

        // Out-of-range CopyOrderedWindow & RenameChannel fail safely without throwing.
        var xs = new double[8];
        var ys = new double[8];
        Assert.Equal(0, tap.CopyOrderedWindow(99, xs, ys, out var seq));
        Assert.Equal(0, seq);
        Assert.False(tap.RenameChannel(99, "Invalid"));

        // Rename Channel 0 with comma + quote to verify RFC 4180 CSV escaping.
        Assert.True(tap.RenameChannel(0, "Bus \"V\", Main"));
        Assert.Equal("Bus \"V\", Main", tap.GetChannels()[0].DisplayName);

        var tempCsv = Path.Combine(Path.GetTempPath(), $"ching-waveform-{Guid.NewGuid():N}.csv");
        try
        {
            await tap.ExportCsvAsync(tempCsv);
            var lines = await File.ReadAllLinesAsync(tempCsv);

            Assert.True(lines.Length >= 4); // header + 3 rows
            Assert.StartsWith("SampleSequenceId,TimestampSeconds,\"Bus \"\"V\"\", Main\",T,", lines[0], StringComparison.Ordinal);

            // Row 1 has both V and T; Row 2 is sparse (V empty, T=43).
            var row1Cols = lines[1].Split(',');
            var row2Cols = lines[2].Split(',');
            Assert.Equal("3.31", row1Cols[2]);
            Assert.Equal("42.5", row1Cols[3]);
            Assert.Equal(string.Empty, row2Cols[2]);
            Assert.Equal("43", row2Cols[3]);
        }
        finally
        {
            if (File.Exists(tempCsv))
            {
                File.Delete(tempCsv);
            }
        }
    }

    [Fact]
    public async Task Configure_InvalidRegex_UpdatesStatusImmediately_AndConcurrentControlOperationsAreSafe()
    {
        await using var tap = new WaveformTap();
        tap.IsEnabled = true;

        tap.Configure(new WaveformParserOptions(
            Protocol: WaveformProtocolKind.KeyValueRegex,
            CustomRegexPattern: "(?<V>[bad"));
        Assert.False(string.IsNullOrWhiteSpace(tap.Status.LastParserError));

        // Reset to valid default config and hammer Configure / SetCapacity / Clear concurrently with OnFrame.
        tap.Configure(new WaveformParserOptions(Protocol: WaveformProtocolKind.KeyValueRegex));
        Assert.Null(tap.Status.LastParserError);

        var t0 = DateTimeOffset.UtcNow;
        var producer = Task.Run(() =>
        {
            var payload = Encoding.UTF8.GetBytes("V=3.31V T=42.5C\n");
            for (var i = 1; i <= 5000; i++)
            {
                tap.OnFrame(new DataFrame(i, t0.AddMilliseconds(i), FrameDirection.Rx, payload));
            }
        });

        var controller = Task.Run(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                tap.SetCapacity(i % 2 == 0 ? 1500 : 2500);
                if (i % 10 == 0)
                {
                    tap.Clear();
                }

                tap.Configure(new WaveformParserOptions(
                    Protocol: i % 3 == 0 ? WaveformProtocolKind.CsvFireWater : WaveformProtocolKind.KeyValueRegex));
            }
        });

        await Task.WhenAll(producer, controller);
        await tap.DrainAsync();

        // After concurrent Clear/Configure stress, every surviving channel must remain strictly monotonic.
        var channels = tap.GetChannels();
        var xs = new double[2500];
        var ys = new double[2500];
        for (var ch = 0; ch < channels.Count; ch++)
        {
            var count = tap.CopyOrderedWindow(ch, xs, ys, WaveformXAxisMode.TimeSeconds, out _);
            for (var i = 1; i < count; i++)
            {
                Assert.True(xs[i] >= xs[i - 1], $"Channel {ch} non-monotonic after concurrent Clear at {i}: {xs[i]} < {xs[i - 1]}");
            }
        }

        // Switching to invalid regex mid-traffic must preserve LastParserError without stale-epoch clobber.
        tap.Configure(new WaveformParserOptions(
            Protocol: WaveformProtocolKind.KeyValueRegex,
            CustomRegexPattern: "(?<V>[still-bad"));
        tap.OnFrame(new DataFrame(99999, t0.AddSeconds(10), FrameDirection.Rx, Encoding.UTF8.GetBytes("V=1.0\n")));
        await tap.DrainAsync();
        Assert.False(string.IsNullOrWhiteSpace(tap.Status.LastParserError));
    }

    [Fact]
    public async Task AddWaveformCore_RegistersTransientIWaveformEngine()
    {
        var services = new ServiceCollection();
        services.AddWaveformCore();

        await using var provider = services.BuildServiceProvider();
        var first = provider.GetRequiredService<IWaveformEngine>();
        var second = provider.GetRequiredService<IWaveformEngine>();

        Assert.IsType<WaveformTap>(first);
        Assert.NotSame(first, second);
    }

    private static byte[] EncodeJustFloat(params float[] values)
    {
        var bytes = new byte[(values.Length * sizeof(float)) + _justFloatTail.Length];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float), sizeof(float)), values[i]);
        }

        Buffer.BlockCopy(_justFloatTail, 0, bytes, values.Length * sizeof(float), _justFloatTail.Length);
        return bytes;
    }
}
