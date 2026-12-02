using System.Text;
using ChingSerials.Core.Waveform;
using Xunit;

namespace ChingSerials.Core.Tests.Waveform;

public sealed class CsvFireWaterWaveformParserTests
{
    [Fact]
    public void Feed_ParsesPlainCommaAndWhitespaceLines()
    {
        var parser = new CsvFireWaterWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.CsvFireWater);
        var rows = new List<ParsedChannelValue[]>();

        var bytes = Encoding.UTF8.GetBytes("1.25, -2.5, 3.75\r\n10.0\t20.5  30.25\n");
        parser.Feed(bytes, 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Equal(2, rows.Count);
        Assert.Equal(["CH0", "CH1", "CH2"], rows[0].Select(static v => v.ChannelKey));
        Assert.Equal([1.25, -2.5, 3.75], rows[0].Select(static v => v.Value));
        Assert.Equal([10.0, 20.5, 30.25], rows[1].Select(static v => v.Value));
        Assert.Equal(0, parser.RejectedNonFiniteCount);
    }

    [Fact]
    public void Feed_SupportsFireWaterPrefixFilterCaseInsensitivelyAndStripsAnsi()
    {
        var parser = new CsvFireWaterWaveformParser();
        var options = new WaveformParserOptions(
            Protocol: WaveformProtocolKind.CsvFireWater,
            CsvPrefixFilter: "pid");
        var rows = new List<ParsedChannelValue[]>();

        var payload = Encoding.UTF8.GetBytes(
            "debug: 99, 100\n"
            + "1.0, 2.0\n"
            + "\x1b[32mPID: 3.14, 2.71\x1b[0m\n");
        parser.Feed(payload, 2.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([3.14, 2.71], rows[0].Select(static v => v.Value));
    }

    [Fact]
    public void Feed_AssemblesCrossChunkLinesAndRejectsNonFiniteRows()
    {
        var parser = new CsvFireWaterWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.CsvFireWater);
        var rows = new List<ParsedChannelValue[]>();

        parser.Feed(Encoding.UTF8.GetBytes("1.5, 2."), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));
        Assert.Empty(rows);

        parser.Feed(Encoding.UTF8.GetBytes("5\nNaN, 3.0\n4.0, Infinity\n5.0, 6.0\n"), 2.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Equal(2, rows.Count);
        Assert.Equal([1.5, 2.5], rows[0].Select(static v => v.Value));
        Assert.Equal([5.0, 6.0], rows[1].Select(static v => v.Value));
        Assert.Equal(2, parser.RejectedNonFiniteCount);
    }

    [Fact]
    public void OnStreamDiscontinuity_DiscardsPartialAndNextHalfLine_WhereasResetPreservesNextLine()
    {
        var parser = new CsvFireWaterWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.CsvFireWater);
        var rows = new List<ParsedChannelValue[]>();

        // Mid-stream discontinuity: drop partial "12." AND trailing half "34, 56\n", then parse "7.0, 8.0\n".
        parser.Feed(Encoding.UTF8.GetBytes("12."), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));
        parser.OnStreamDiscontinuity();
        parser.Feed(Encoding.UTF8.GetBytes("34, 56\n7.0, 8.0\n"), 2.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([7.0, 8.0], rows[0].Select(static v => v.Value));
        Assert.Equal(1, parser.ResyncCount);

        // Clean Reset(): drops partial "99." only, does NOT swallow first valid line "1.0, 2.0\n".
        parser.Feed(Encoding.UTF8.GetBytes("99."), 3.0, options, (vals, _) => rows.Add(vals.ToArray()));
        parser.Reset();
        parser.Feed(Encoding.UTF8.GetBytes("1.0, 2.0\n"), 4.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Equal(2, rows.Count);
        Assert.Equal([1.0, 2.0], rows[1].Select(static v => v.Value));
        Assert.Equal(1, parser.ResyncCount);
    }

    [Fact]
    public void Feed_MultiChunkOverlongLine_CountsSingleResyncAndRecovers()
    {
        var parser = new CsvFireWaterWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.CsvFireWater);
        var rows = new List<ParsedChannelValue[]>();

        var chunk1 = Encoding.UTF8.GetBytes(new string('9', 3000));
        var chunk2 = Encoding.UTF8.GetBytes(new string('9', 2000));
        var chunk3 = Encoding.UTF8.GetBytes("123\n4.5, 6.5\n");

        parser.Feed(chunk1, 1.0, options, (vals, _) => rows.Add(vals.ToArray()));
        parser.Feed(chunk2, 2.0, options, (vals, _) => rows.Add(vals.ToArray()));
        parser.Feed(chunk3, 3.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([4.5, 6.5], rows[0].Select(static v => v.Value));
        Assert.Equal(1, parser.ResyncCount);
    }
}
