using System.Runtime.CompilerServices;
using Xunit;

namespace ChingSerials.Core.Tests;

public sealed class ContractsTests
{
    [Fact]
    public void SerialConfig_DefaultValues_MatchSafeMcuDefaults()
    {
        var config = new SerialConfig();

        Assert.Equal(115200, config.BaudRate);
        Assert.Equal(8, config.DataBits);
        Assert.Equal(SerialParity.None, config.Parity);
        Assert.Equal(SerialStopBits.One, config.StopBits);
        Assert.Equal(SerialFlowControl.None, config.FlowControl);
        Assert.False(config.InitialDtr);
        Assert.False(config.InitialRts);
    }

    [Fact]
    public void SerialConfig_RecordEquality_WorksForDirtyChecking()
    {
        var first = new SerialConfig(BaudRate: 921600, InitialDtr: true);
        var second = new SerialConfig(BaudRate: 921600, InitialDtr: true);
        var third = first with { InitialRts = true };

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, third);
    }

    [Fact]
    public void SerialConfig_AcceptsNonStandardBaudRates()
    {
        var esp8266 = new SerialConfig(BaudRate: 74880);
        var highSpeed = new SerialConfig(BaudRate: 1500000);

        Assert.Equal(74880, esp8266.BaudRate);
        Assert.Equal(1500000, highSpeed.BaudRate);
    }

    [Fact]
    public void FramingOptions_DefaultValues_MatchSmartFramingSpec()
    {
        var options = new FramingOptions();

        Assert.Equal(FramingMode.Auto, options.Mode);
        Assert.Equal(20, options.IdleTimeoutMs);
        Assert.Equal(100, options.TextFallbackTimeoutMs);
        Assert.Equal((byte)'\n', options.DelimiterByte);
        Assert.Equal(4096, options.MaxFrameBytes);
    }

    [Fact]
    public void SendRequest_DefaultValues_AndEquality()
    {
        var req1 = new SendRequest("AT", PayloadFormat.Text);
        var req2 = new SendRequest("AT", PayloadFormat.Text, TextEncodingKind.Utf8, LineEndingKind.None, null);
        var req3 = req1 with { LineEnding = LineEndingKind.CrLf, ChecksumProviderId = "crc16-modbus" };

        Assert.Equal(req1, req2);
        Assert.NotEqual(req1, req3);
        Assert.Equal(TextEncodingKind.Utf8, req1.Encoding);
        Assert.Equal(LineEndingKind.None, req1.LineEnding);
        Assert.Null(req1.ChecksumProviderId);
    }

    [Fact]
    public void DataFrame_AndStructRecords_SupportValueEquality()
    {
        var timestamp = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        ReadOnlyMemory<byte> payload = new byte[] { 0x01, 0x02 };

        var frame1 = new DataFrame(1, timestamp, FrameDirection.Rx, payload);
        var frame2 = new DataFrame(1, timestamp, FrameDirection.Rx, payload);
        var frameChannelA = frame1 with { ChannelId = BusChannelIds.ChannelA };
        var marker = new DataFrame(2, timestamp, FrameDirection.Marker, ReadOnlyMemory<byte>.Empty);

        Assert.Equal(BusChannelIds.Default, frame1.ChannelId);
        Assert.Equal(frame1, frame2);
        Assert.NotEqual(frame1, frameChannelA);
        Assert.NotEqual(frame1, marker);
        Assert.True(marker.Payload.IsEmpty);
        // Adding byte ChannelId fits inside existing x64 struct alignment padding (<= 48 bytes).
        Assert.True(Unsafe.SizeOf<DataFrame>() <= 48, $"Unexpected DataFrame size: {Unsafe.SizeOf<DataFrame>()} bytes.");

        var pins1 = new PinSignals(true, false, true, false, false, false);
        var pins2 = new PinSignals(true, false, true, false, false, false);
        Assert.Equal(pins1, pins2);

        var traffic1 = new TrafficSnapshot(100, 50, 2, 1, 100.5, 50.25);
        var traffic2 = new TrafficSnapshot(100, 50, 2, 1, 100.5, 50.25);
        Assert.Equal(traffic1, traffic2);
    }

    [Fact]
    public void Enums_HaveExpectedUnderlyingValues()
    {
        Assert.Equal((byte)0, (byte)FrameDirection.Rx);
        Assert.Equal((byte)1, (byte)FrameDirection.Tx);
        Assert.Equal((byte)2, (byte)FrameDirection.Marker);
        Assert.Equal((byte)0, (byte)SerialErrorKind.None);
        Assert.Equal((byte)0, (byte)SessionState.Disconnected);
        Assert.Equal((byte)0, (byte)FramingMode.Auto);
    }
}
