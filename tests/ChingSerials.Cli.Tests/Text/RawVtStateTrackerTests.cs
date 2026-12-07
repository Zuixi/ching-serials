using ChingSerials.Cli.Cli.Text;
using Xunit;

namespace ChingSerials.Cli.Tests.Text;

public sealed class RawVtStateTrackerTests
{
    [Fact]
    public void PlainTextWithoutEscape_LeavesAllFlagsUnset()
    {
        var tracker = new RawVtStateTracker();

        tracker.Observe("01-05 00:50:17.079 plain serial log line\r\n");

        Assert.Equal(RawAltScreenMode.None, tracker.AltScreen);
        Assert.False(tracker.SawScrollRegion);
        Assert.False(tracker.SawCursorStyle);
        Assert.False(tracker.DeviceBracketedPasteActive);
    }

    [Fact]
    public void TracksAltScreen1049_1047_47_IncludingCompoundPrivateParams()
    {
        var tracker = new RawVtStateTracker();

        tracker.Observe("\u001b[?25;1049h");
        Assert.Equal(RawAltScreenMode.Mode1049, tracker.AltScreen);

        tracker.Observe("\u001b[?1049l");
        Assert.Equal(RawAltScreenMode.None, tracker.AltScreen);

        tracker.Observe("\u001b[?1047h");
        Assert.Equal(RawAltScreenMode.Mode1047Or47, tracker.AltScreen);

        tracker.Observe("\u001b[?47l");
        Assert.Equal(RawAltScreenMode.None, tracker.AltScreen);

        tracker.Observe("\u001b[?47h");
        Assert.Equal(RawAltScreenMode.Mode1047Or47, tracker.AltScreen);
    }

    [Fact]
    public void TracksScrollRegionCursorStyleAndBracketedPasteAcrossOneCharSplits()
    {
        var tracker = new RawVtStateTracker();
        const string stream = "\u001b[?1049;2004h\u001b[1;24r\u001b[2 qhello";

        foreach (var ch in stream)
        {
            tracker.Observe([ch]);
        }

        Assert.Equal(RawAltScreenMode.Mode1049, tracker.AltScreen);
        Assert.True(tracker.SawScrollRegion);
        Assert.True(tracker.SawCursorStyle);
        Assert.True(tracker.DeviceBracketedPasteActive);

        foreach (var ch in "\u001b[?2004l")
        {
            tracker.Observe([ch]);
        }

        Assert.False(tracker.DeviceBracketedPasteActive);
    }

    [Fact]
    public void FullResetRisAndSoftResetDecstr_ClearTrackedModes()
    {
        var tracker = new RawVtStateTracker();
        tracker.Observe("\u001b[?1049;2004h\u001b[1;24r\u001b[2 q");

        // DECSTR clears scroll margins without exiting alt screen.
        tracker.Observe("\u001b[!p");
        Assert.False(tracker.SawScrollRegion);
        Assert.Equal(RawAltScreenMode.Mode1049, tracker.AltScreen);

        // RIS clears all tracked terminal state.
        tracker.Observe("\u001b[1;10r\u001bc");
        Assert.Equal(RawAltScreenMode.None, tracker.AltScreen);
        Assert.False(tracker.SawScrollRegion);
        Assert.False(tracker.SawCursorStyle);
        Assert.False(tracker.DeviceBracketedPasteActive);
    }

    [Fact]
    public void RejectsNonMatchingRAndQSequences()
    {
        var tracker = new RawVtStateTracker();

        tracker.Observe("\u001b[?1;5r\u001b[1$r\u001b[2q\u001b[?2 q");

        Assert.False(tracker.SawScrollRegion);
        Assert.False(tracker.SawCursorStyle);
    }

    [Fact]
    public void IgnoresEscapeLikeTextInsideOscAndDcsStrings()
    {
        var tracker = new RawVtStateTracker();

        tracker.Observe("\u001b]0;title \u001b[?1049h\u001b[1;5r\a\u001bP\u001b[?2004h\u001b[2 q\u001b\\OK");

        Assert.Equal(RawAltScreenMode.None, tracker.AltScreen);
        Assert.False(tracker.SawScrollRegion);
        Assert.False(tracker.SawCursorStyle);
        Assert.False(tracker.DeviceBracketedPasteActive);
    }

    [Fact]
    public void ResetParser_ClearsInFlightEscapeWithoutClearingStickyFlags()
    {
        var tracker = new RawVtStateTracker();
        tracker.Observe("\u001b[?1049h\u001b[1;10r\u001b[?100");
        tracker.ResetParser();

        // Resuming after drop cleanly parses the next sequence while preserving earlier dirty state.
        tracker.Observe("plain\u001b[2 q");

        Assert.Equal(RawAltScreenMode.Mode1049, tracker.AltScreen);
        Assert.True(tracker.SawScrollRegion);
        Assert.True(tracker.SawCursorStyle);
    }
}
