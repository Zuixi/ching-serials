using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class WireTimeEstimatorTests
{
    private static SerialConfig Config(
        int baudRate,
        int dataBits = 8,
        SerialParity parity = SerialParity.None,
        SerialStopBits stopBits = SerialStopBits.One) =>
        new(BaudRate: baudRate, DataBits: dataBits, Parity: parity, StopBits: stopBits);

    [Theory]
    [InlineData(8, SerialParity.None, SerialStopBits.One, 10.0)]
    [InlineData(7, SerialParity.Even, SerialStopBits.One, 10.0)]
    [InlineData(8, SerialParity.Odd, SerialStopBits.Two, 12.0)]
    [InlineData(8, SerialParity.None, SerialStopBits.OnePointFive, 10.5)]
    [InlineData(8, SerialParity.None, SerialStopBits.Two, 11.0)]
    public void BitsPerChar_AccountsForStartDataParityAndStopBits(
        int dataBits,
        SerialParity parity,
        SerialStopBits stopBits,
        double expected) =>
        Assert.Equal(expected, WireTimeEstimator.ComputeBitsPerChar(Config(115200, dataBits, parity, stopBits)));

    [Theory]
    [InlineData(100, 115200, SerialParity.None, SerialStopBits.One, 8.681)]
    [InlineData(1000, 9600, SerialParity.None, SerialStopBits.One, 1041.667)]
    [InlineData(1000, 921600, SerialParity.None, SerialStopBits.One, 10.851)]
    [InlineData(100, 9600, SerialParity.Even, SerialStopBits.Two, 125.0)]
    public void EstimateWireTimeMs_UsesConfiguredBaudAndFraming(
        int bytes,
        int baud,
        SerialParity parity,
        SerialStopBits stopBits,
        double expected) =>
        Assert.Equal(expected, WireTimeEstimator.EstimateWireTimeMs(bytes, Config(baud, parity: parity, stopBits: stopBits)), 3);

    [Fact]
    public void EstimateWireTimeMs_ZeroPayloadIsZero() =>
        Assert.Equal(0.0, WireTimeEstimator.EstimateWireTimeMs(0, Config(9600)));

    [Fact]
    public void EstimateWireTimeMs_InvalidBaudIsInfinite()
    {
        Assert.True(double.IsPositiveInfinity(WireTimeEstimator.EstimateWireTimeMs(10, Config(0))));
    }

    [Fact]
    public void IsPayloadTooSlow_ThresholdIsThirtySeconds()
    {
        var config = Config(9600);

        Assert.False(WireTimeEstimator.IsPayloadTooSlow(28_800, config));
        Assert.True(WireTimeEstimator.IsPayloadTooSlow(28_801, config));
        Assert.False(WireTimeEstimator.IsPayloadTooSlow(34_560, Config(115200)));
    }

    [Fact]
    public void ComputeWriteTimeoutMs_UsesMinimumForShortPayloads()
    {
        Assert.Equal(10_000, WireTimeEstimator.ComputeWriteTimeoutMs(100, Config(115200)));
        Assert.Equal(10_000, WireTimeEstimator.ComputeWriteTimeoutMs(5_000, Config(9600)));
    }

    [Fact]
    public void ComputeWriteTimeoutMs_ScalesForLongPayloads()
    {
        var timeout = WireTimeEstimator.ComputeWriteTimeoutMs(10_000, Config(9600));

        Assert.Equal(17_625, timeout);
    }

    [Fact]
    public void ComputeWriteTimeoutMs_InvalidBaudIsMaxValue() =>
        Assert.Equal(int.MaxValue, WireTimeEstimator.ComputeWriteTimeoutMs(10, Config(0)));

    [Fact]
    public void ExceedsExpectTotalBudget_UsesWriteEstimatePlusExpectTimeout()
    {
        var config = Config(9600);

        Assert.False(WireTimeEstimator.ExceedsExpectTotalBudget(24_000, config, 30_000));
        Assert.True(WireTimeEstimator.ExceedsExpectTotalBudget(24_001, config, 30_000));
        Assert.False(WireTimeEstimator.ExceedsExpectTotalBudget(100, config, 2_000));
    }

    [Fact]
    public void NegativePayload_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => WireTimeEstimator.EstimateWireTimeMs(-1, Config(9600)));
}
