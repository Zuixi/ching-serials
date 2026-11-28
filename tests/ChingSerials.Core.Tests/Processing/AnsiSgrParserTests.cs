using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class AnsiSgrParserTests
{
    [Fact]
    public void Parse_Parses16ColorCombinedCodesAndReset()
    {
        var input = "Plain \x1b[1;32mBoldGreen\x1b[41;97mBrightWhiteOnRed\x1b[0m Back\x1b[mEnd";

        var runs = AnsiSgrParser.Parse(input);

        Assert.Equal(5, runs.Count);
        Assert.Equal(new AnsiTextRun("Plain ", AnsiStandardColor.Default, AnsiStandardColor.Default, false, false, false), runs[0]);
        Assert.Equal(new AnsiTextRun("BoldGreen", AnsiStandardColor.Green, AnsiStandardColor.Default, true, false, false), runs[1]);
        Assert.Equal(new AnsiTextRun("BrightWhiteOnRed", AnsiStandardColor.BrightWhite, AnsiStandardColor.Red, true, false, false), runs[2]);
        Assert.Equal(new AnsiTextRun(" Back", AnsiStandardColor.Default, AnsiStandardColor.Default, false, false, false), runs[3]);
        Assert.Equal(new AnsiTextRun("End", AnsiStandardColor.Default, AnsiStandardColor.Default, false, false, false), runs[4]);
    }

    [Fact]
    public void Strip_RemovesSgrAndNonSgrCsiSequences()
    {
        var input = "\x1b[2J\x1b[1;1H\x1b[32mINFO\x1b[0m: Ready\x1b[K";

        var stripped = AnsiSgrParser.Strip(input);

        Assert.Equal("INFO: Ready", stripped);
    }

    [Fact]
    public void ParseAndStrip_HandleTruncatedOrMalformedEscapeWithoutCrashing()
    {
        var input = "Hello \x1b[32";

        var runs = AnsiSgrParser.Parse(input);
        var stripped = AnsiSgrParser.Strip(input);

        Assert.Single(runs);
        Assert.Equal(input, runs[0].Text);
        Assert.Equal(input, stripped);
    }

    [Fact]
    public void Parse_ColonSubparameters_IgnoreUnsupportedSgrWithoutResettingActiveStyle()
    {
        var input = "\x1b[1;32mGreen\x1b[38:2:255:0:0mStillGreen";

        var runs = AnsiSgrParser.Parse(input);

        Assert.Equal(2, runs.Count);
        Assert.Equal(new AnsiTextRun("Green", AnsiStandardColor.Green, AnsiStandardColor.Default, true, false, false), runs[0]);
        Assert.Equal(new AnsiTextRun("StillGreen", AnsiStandardColor.Green, AnsiStandardColor.Default, true, false, false), runs[1]);
    }
}
