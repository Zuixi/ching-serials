using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Targets;
using ChingSerials.Core;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Cli.Tests.Targets;

public sealed class ConfigMergerTests
{
    private const string Fingerprint = "usb:0403:6001:sn:ABC123";

    [Fact]
    public void Merge_NoFlagsNoProfile_UsesBuiltInDefaults()
    {
        var result = ConfigMerger.Merge(new ConnectOptions(), profile: null);

        Assert.True(result.IsValid);
        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.NotNull(result.Merged);
        var config = result.Merged!.SerialConfig;
        Assert.Equal(115200, config.BaudRate);
        Assert.Equal(8, config.DataBits);
        Assert.Equal(SerialParity.None, config.Parity);
        Assert.Equal(SerialStopBits.One, config.StopBits);
        Assert.Equal(SerialFlowControl.None, config.FlowControl);
        Assert.False(config.InitialDtr);
        Assert.False(config.InitialRts);
        Assert.Equal(TextEncodingKind.Utf8, result.Merged.Encoding);
    }

    [Fact]
    public void Merge_ProfileSuppliesSavedSettings()
    {
        var profile = CreateProfile(
            new SerialConfig(57600, 7, SerialParity.Even, SerialStopBits.Two, SerialFlowControl.XonXoff),
            TextEncodingKind.Gbk);

        var result = ConfigMerger.Merge(new ConnectOptions(), profile);

        Assert.True(result.IsValid);
        var config = result.Merged!.SerialConfig;
        Assert.Equal(57600, config.BaudRate);
        Assert.Equal(7, config.DataBits);
        Assert.Equal(SerialParity.Even, config.Parity);
        Assert.Equal(SerialStopBits.Two, config.StopBits);
        Assert.Equal(SerialFlowControl.XonXoff, config.FlowControl);
        Assert.Equal(TextEncodingKind.Gbk, result.Merged.Encoding);
    }

    [Fact]
    public void Merge_ExplicitFlagsOverrideProfile()
    {
        var profile = CreateProfile(
            new SerialConfig(57600, 7, SerialParity.Even, SerialStopBits.Two, SerialFlowControl.XonXoff),
            TextEncodingKind.Gbk);

        var options = new ConnectOptions
        {
            Baud = 115200,
            DataBits = 8,
            Parity = SerialParity.Odd,
            StopBits = SerialStopBits.One,
            FlowControl = SerialFlowControl.RtsCts,
            Encoding = TextEncodingKind.Ascii,
        };

        var result = ConfigMerger.Merge(options, profile);

        Assert.True(result.IsValid);
        var config = result.Merged!.SerialConfig;
        Assert.Equal(115200, config.BaudRate);
        Assert.Equal(8, config.DataBits);
        Assert.Equal(SerialParity.Odd, config.Parity);
        Assert.Equal(SerialStopBits.One, config.StopBits);
        Assert.Equal(SerialFlowControl.RtsCts, config.FlowControl);
        Assert.Equal(TextEncodingKind.Ascii, result.Merged.Encoding);
    }

    [Fact]
    public void Merge_C2_ProfileInitialLinesAreOverwrittenWithLowDefaults()
    {
        // C2: a profile that carries InitialDtr/InitialRts = true must still open with both lines low.
        var profile = CreateProfile(new SerialConfig(InitialDtr: true, InitialRts: true));

        var result = ConfigMerger.Merge(new ConnectOptions(), profile);

        Assert.True(result.IsValid);
        Assert.False(result.Merged!.SerialConfig.InitialDtr);
        Assert.False(result.Merged.SerialConfig.InitialRts);
    }

    [Fact]
    public void Merge_ExplicitDtrRts_AlwaysWin()
    {
        var profile = CreateProfile(new SerialConfig(InitialDtr: false, InitialRts: false));

        var result = ConfigMerger.Merge(new ConnectOptions { Dtr = true, Rts = true }, profile);

        Assert.True(result.IsValid);
        Assert.True(result.Merged!.SerialConfig.InitialDtr);
        Assert.True(result.Merged.SerialConfig.InitialRts);
    }

    [Fact]
    public void Merge_NoProfile_IgnoresSavedProfile()
    {
        var profile = CreateProfile(new SerialConfig(9600, 7, SerialParity.Mark, SerialStopBits.Two));

        var result = ConfigMerger.Merge(new ConnectOptions { NoProfile = true }, profile);

        Assert.True(result.IsValid);
        var config = result.Merged!.SerialConfig;
        Assert.Equal(115200, config.BaudRate);
        Assert.Equal(8, config.DataBits);
        Assert.Equal(SerialParity.None, config.Parity);
        Assert.Equal(TextEncodingKind.Utf8, result.Merged.Encoding);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(0)]
    [InlineData(5000000)]
    public void Merge_ProfileWithOutOfRangeBaud_IsInvalidConfig(int baud)
    {
        var profile = CreateProfile(new SerialConfig(BaudRate: baud));

        var result = ConfigMerger.Merge(new ConnectOptions(), profile);

        Assert.False(result.IsValid);
        Assert.Equal(ExitCode.InvalidConfig, result.ExitCode);
        Assert.Contains("baud rate", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(9)]
    public void Merge_ProfileWithOutOfRangeDataBits_IsInvalidConfig(int dataBits)
    {
        var result = ConfigMerger.Merge(new ConnectOptions(), CreateProfile(new SerialConfig(DataBits: dataBits)));

        Assert.False(result.IsValid);
        Assert.Equal(ExitCode.InvalidConfig, result.ExitCode);
        Assert.Contains("data bits", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_ProfileWithUndefinedParity_IsInvalidConfig()
    {
        var result = ConfigMerger.Merge(
            new ConnectOptions(),
            CreateProfile(new SerialConfig(Parity: (SerialParity)99)));

        Assert.False(result.IsValid);
        Assert.Equal(ExitCode.InvalidConfig, result.ExitCode);
    }

    [Fact]
    public void Merge_ProfileWithUndefinedStopBits_IsInvalidConfig()
    {
        var result = ConfigMerger.Merge(
            new ConnectOptions(),
            CreateProfile(new SerialConfig(StopBits: (SerialStopBits)99)));

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Merge_ProfileWithUndefinedFlowControl_IsInvalidConfig()
    {
        var result = ConfigMerger.Merge(
            new ConnectOptions(),
            CreateProfile(new SerialConfig(FlowControl: (SerialFlowControl)99)));

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Merge_ProfileWithUndefinedEncoding_IsInvalidConfig()
    {
        var result = ConfigMerger.Merge(
            new ConnectOptions(),
            CreateProfile(new SerialConfig(), (TextEncodingKind)99));

        Assert.False(result.IsValid);
        Assert.Contains("encoding", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SerialFlowControl.RtsCts)]
    [InlineData(SerialFlowControl.RtsCtsXonXoff)]
    public void Merge_ProfileHardwareFlowWithExplicitRts_IsInvalidConfig(SerialFlowControl flowControl)
    {
        var profile = CreateProfile(new SerialConfig(FlowControl: flowControl));

        var result = ConfigMerger.Merge(new ConnectOptions { Rts = true }, profile);

        Assert.False(result.IsValid);
        Assert.Equal(ExitCode.InvalidConfig, result.ExitCode);
        Assert.Contains("hardware flow control", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_ExplicitOutOfRangeFlag_IsInvalidConfig()
    {
        var result = ConfigMerger.Merge(new ConnectOptions { Baud = 10 }, profile: null);

        Assert.False(result.IsValid);
        Assert.Equal(ExitCode.InvalidConfig, result.ExitCode);
    }

    private static DeviceProfile CreateProfile(SerialConfig serialConfig, TextEncodingKind encoding = TextEncodingKind.Utf8) =>
        new(
            DeviceFingerprint: Fingerprint,
            LastPortName: "COM5",
            LastFriendlyName: "USB Serial Port (COM5)",
            SerialConfig: serialConfig,
            Encoding: encoding,
            LastUsedUtc: new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
}
