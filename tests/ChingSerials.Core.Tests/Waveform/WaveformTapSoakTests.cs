using System.Text;
using ChingSerials.Core.Waveform;
using Xunit;

namespace ChingSerials.Core.Tests.Waveform;

public sealed class WaveformTapSoakTests
{
    [Fact]
    public async Task HundredThousandFrames_StayMemoryBoundedMonotonicAndExportCleanCsv()
    {
        const int TotalFrames = 100_000;
        const int Capacity = 2_000;

        // Large channel capacity so the soak validates parser/buffer throughput & ring wrapping with zero drops.
        await using var tap = new WaveformTap(channelCapacity: TotalFrames + 16);
        tap.SetCapacity(Capacity);
        tap.Configure(new WaveformParserOptions(Protocol: WaveformProtocolKind.KeyValueRegex));
        tap.IsEnabled = true;

        var start = DateTimeOffset.UtcNow;
        for (var i = 1; i <= TotalFrames; i++)
        {
            var payload = Encoding.UTF8.GetBytes($"CH{i % 10} SEQ={i} V=3.31V T=42.5C PAYLOAD=0123456789ABCDEF\n");
            tap.OnFrame(new DataFrame(i, start.AddTicks(i * 100), FrameDirection.Rx, payload));
        }

        await tap.DrainAsync();

        var channels = tap.GetChannels();
        Assert.Equal(3, channels.Count);
        Assert.Equal(["SEQ", "V", "T"], channels.Select(static c => c.Key));
        Assert.Equal(TotalFrames, tap.Status.TotalRowsParsed);

        var xs = new double[Capacity];
        var ys = new double[Capacity];

        for (var ch = 0; ch < channels.Count; ch++)
        {
            Assert.Equal(Capacity, channels[ch].BufferedCount);

            var count = tap.CopyOrderedWindow(ch, xs, ys, WaveformXAxisMode.TimeSeconds, out var latestSeq);
            Assert.Equal(Capacity, count);
            Assert.Equal(TotalFrames, latestSeq);

            for (var i = 1; i < count; i++)
            {
                Assert.True(xs[i] >= xs[i - 1], $"Channel {ch} non-monotonic at index {i}: {xs[i]} < {xs[i - 1]}");
            }
        }

        // Verify SEQ retained the newest 2,000 samples (98,001..100,000) across 50 ring wraps.
        _ = tap.CopyOrderedWindow(0, xs, ys, WaveformXAxisMode.TimeSeconds, out _);
        Assert.Equal(TotalFrames - Capacity + 1, ys[0]);
        Assert.Equal(TotalFrames, ys[Capacity - 1]);

        var tempCsv = Path.Combine(Path.GetTempPath(), $"ching-waveform-soak-{Guid.NewGuid():N}.csv");
        try
        {
            await tap.ExportCsvAsync(tempCsv);
            var lines = await File.ReadAllLinesAsync(tempCsv);

            Assert.Equal(Capacity + 1, lines.Length); // header + 2,000 samples
            Assert.Equal("SampleSequenceId,TimestampSeconds,SEQ,V,T", lines[0]);
            Assert.EndsWith($",{TotalFrames},3.31,42.5", lines[^1], StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempCsv))
            {
                File.Delete(tempCsv);
            }
        }
    }
}
