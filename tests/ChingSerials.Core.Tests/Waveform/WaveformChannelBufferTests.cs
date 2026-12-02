using ChingSerials.Core.Waveform;
using Xunit;

namespace ChingSerials.Core.Tests.Waveform;

public sealed class WaveformChannelBufferTests
{
    [Fact]
    public void CopyOrderedWindow_LinearizesWrappedBufferInChronologicalOrder()
    {
        var buffer = new WaveformChannelBuffer(0, "SEQ", IWaveformEngine.MinCapacityPerChannel);

        // Push 2,500 samples into a 1,000-sample ring (wraps 2.5 times).
        for (var i = 1; i <= 2500; i++)
        {
            buffer.Append(i, i * 0.001, i * 10.0);
        }

        var xs = new double[1000];
        var ys = new double[1000];
        var count = buffer.CopyOrderedWindow(xs, ys, WaveformXAxisMode.TimeSeconds, out var latestSeq);

        Assert.Equal(1000, count);
        Assert.Equal(2500, latestSeq);
        Assert.Equal(1.501, xs[0], precision: 6);
        Assert.Equal(2.500, xs[999], precision: 6);
        Assert.Equal(15010.0, ys[0]);
        Assert.Equal(25000.0, ys[999]);

        for (var i = 1; i < count; i++)
        {
            Assert.True(xs[i] >= xs[i - 1], $"Non-monotonic timestamp at index {i}: {xs[i]} < {xs[i - 1]}");
        }

        // SampleIndex mode populates xs with SampleSequenceId.
        var idxCount = buffer.CopyOrderedWindow(xs, ys, WaveformXAxisMode.SampleIndex, out _);
        Assert.Equal(1000, idxCount);
        Assert.Equal(1501.0, xs[0]);
        Assert.Equal(2500.0, xs[999]);

        // Info min/max stays accurate after evicting previous minimums on a monotonic ramp.
        var info = buffer.GetInfo();
        Assert.Equal(15010.0, info.MinValue);
        Assert.Equal(25000.0, info.MaxValue);
        Assert.Equal(25000.0, info.LatestValue);
    }

    [Fact]
    public void CopyOrderedWindow_ShorterDestinationCopiesNewestSamples()
    {
        var buffer = new WaveformChannelBuffer(0, "V", IWaveformEngine.MinCapacityPerChannel);
        for (var i = 1; i <= 50; i++)
        {
            buffer.Append(i, i * 0.1, i);
        }

        var xs = new double[10];
        var ys = new double[10];
        var count = buffer.CopyOrderedWindow(xs, ys, WaveformXAxisMode.TimeSeconds, out var latestSeq);

        Assert.Equal(10, count);
        Assert.Equal(50, latestSeq);
        Assert.Equal(41.0, ys[0]);
        Assert.Equal(50.0, ys[9]);
    }

    [Fact]
    public void SetCapacity_ClampsAndPreservesNewestSamplesAcrossResize()
    {
        var buffer = new WaveformChannelBuffer(0, "T", 2000);
        for (var i = 1; i <= 1500; i++)
        {
            buffer.Append(i, i * 0.01, i);
        }

        buffer.SetCapacity(500); // Clamped to MinCapacityPerChannel (1,000)
        Assert.Equal(IWaveformEngine.MinCapacityPerChannel, buffer.Capacity);
        Assert.Equal(1000, buffer.Count);

        var snapshot = buffer.Snapshot();
        Assert.Equal(501, snapshot[0].SampleSequenceId);
        Assert.Equal(1500, snapshot[^1].SampleSequenceId);

        var info = buffer.GetInfo();
        Assert.Equal(501.0, info.MinValue);
        Assert.Equal(1500.0, info.MaxValue);
    }

    [Fact]
    public void Rename_TrimsAndFallsBackToKeyWhenBlank()
    {
        var buffer = new WaveformChannelBuffer(0, "CH0");
        buffer.Rename("  Motor RPM  ");
        Assert.Equal("Motor RPM", buffer.DisplayName);

        buffer.Rename("   ");
        Assert.Equal("CH0", buffer.DisplayName);
    }
}
