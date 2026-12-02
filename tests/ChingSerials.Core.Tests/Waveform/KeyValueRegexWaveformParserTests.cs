using System.Text;
using ChingSerials.Core.Waveform;
using Xunit;

namespace ChingSerials.Core.Tests.Waveform;

public sealed class KeyValueRegexWaveformParserTests
{
    [Fact]
    public void Feed_ParsesDemoTelemetryAnsiAndSiUnits_WhileRejectingHexRadixAndAlphanumericTokens()
    {
        var parser = new KeyValueRegexWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.KeyValueRegex);
        var rows = new List<Dictionary<string, double>>();

        var line =
            "\x1b[32m[OK]\x1b[0m CH1 \x1b[36mSEQ=42\x1b[0m \x1b[33mV=3.31V\x1b[0m T=42.5C "
            + "TI=42C I=5A CAP=100F GAIN=12dB RPM=1500rpm IM=-120mA F=100Hz "
            + "TD=25.5°C UA=50μA R=10kΩ ACC=9.8m/s² SCI=1.5e-3V "
            + "PAYLOAD=0123456789ABCDEF CRC=9876AB REG=0xFF FLAG=0xCAFE NEG=-0x1A BITS=0b1010 "
            + "ID=123A45 HASH=001122AA33 MODE=AUTO\n";

        parser.Feed(
            Encoding.UTF8.GetBytes(line),
            1.0,
            options,
            (vals, _) => rows.Add(vals.ToArray().ToDictionary(static v => v.ChannelKey, static v => v.Value)));

        Assert.Single(rows);
        var row = rows[0];

        Assert.Equal(42.0, row["SEQ"]);
        Assert.Equal(3.31, row["V"]);
        Assert.Equal(42.5, row["T"]);
        Assert.Equal(42.0, row["TI"]);
        Assert.Equal(5.0, row["I"]);
        Assert.Equal(100.0, row["CAP"]);
        Assert.Equal(12.0, row["GAIN"]);
        Assert.Equal(1500.0, row["RPM"]);
        Assert.Equal(-120.0, row["IM"]);
        Assert.Equal(100.0, row["F"]);
        Assert.Equal(25.5, row["TD"]);
        Assert.Equal(50.0, row["UA"]);
        Assert.Equal(10.0, row["R"]);
        Assert.Equal(9.8, row["ACC"]);
        Assert.Equal(0.0015, row["SCI"], precision: 10);

        // Must reject hex literals, radix prefixes (0x/0b), digit-after-letter tokens, and plain strings.
        Assert.False(row.ContainsKey("PAYLOAD"));
        Assert.False(row.ContainsKey("CRC"));
        Assert.False(row.ContainsKey("REG"));
        Assert.False(row.ContainsKey("FLAG"));
        Assert.False(row.ContainsKey("NEG"));
        Assert.False(row.ContainsKey("BITS"));
        Assert.False(row.ContainsKey("ID"));
        Assert.False(row.ContainsKey("HASH"));
        Assert.False(row.ContainsKey("MODE"));
    }

    [Fact]
    public void Feed_CustomNamedGroupRegex_ExtractsMultipleNamedMatchesAndStripsAnsi()
    {
        var parser = new KeyValueRegexWaveformParser();
        var options = new WaveformParserOptions(
            Protocol: WaveformProtocolKind.KeyValueRegex,
            CustomRegexPattern: @"volt\[(?<V>-?\d+(?:\.\d+)?)\].*?temp\[(?<T>-?\d+(?:\.\d+)?)\]");
        var rows = new List<Dictionary<string, double>>();

        var line = "\x1b[32mvolt[3.32] ok temp[41.8]\x1b[0m\n";
        parser.Feed(
            Encoding.UTF8.GetBytes(line),
            1.0,
            options,
            (vals, _) => rows.Add(vals.ToArray().ToDictionary(static v => v.ChannelKey, static v => v.Value)));

        Assert.Single(rows);
        Assert.Equal(3.32, rows[0]["V"]);
        Assert.Equal(41.8, rows[0]["T"]);
        Assert.Null(parser.LastError);
    }

    [Fact]
    public void Feed_InvalidCustomRegex_FailsClosedAndExposesLastError()
    {
        var parser = new KeyValueRegexWaveformParser();
        var options = new WaveformParserOptions(
            Protocol: WaveformProtocolKind.KeyValueRegex,
            CustomRegexPattern: "(?<V>[unclosed");
        var rows = new List<ParsedChannelValue[]>();

        parser.Feed(Encoding.UTF8.GetBytes("V=3.31\n"), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Empty(rows);
        Assert.False(string.IsNullOrWhiteSpace(parser.LastError));
        Assert.False(KeyValueRegexWaveformParser.ValidateCustomPattern(options.CustomRegexPattern, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Feed_CatastrophicBacktrackingCustomRegex_TimesOutAndFailsClosed()
    {
        var parser = new KeyValueRegexWaveformParser();
        var options = new WaveformParserOptions(
            Protocol: WaveformProtocolKind.KeyValueRegex,
            CustomRegexPattern: @"^(?<V>(a+)+b)\d+$");
        var rows = new List<ParsedChannelValue[]>();

        var evilLine = new string('a', 40) + "!\n";
        parser.Feed(Encoding.UTF8.GetBytes(evilLine), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Empty(rows);
    }

    [Fact]
    public void Feed_OverflowingScientificNotation_CountsAsRejectedNonFinite()
    {
        var parser = new KeyValueRegexWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.KeyValueRegex);
        var rows = new List<ParsedChannelValue[]>();

        parser.Feed(Encoding.UTF8.GetBytes("V=1e500V T=25.0C\n"), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Single(rows[0]);
        Assert.Equal("T", rows[0][0].ChannelKey);
        Assert.Equal(1, parser.RejectedNonFiniteCount);
    }
}
