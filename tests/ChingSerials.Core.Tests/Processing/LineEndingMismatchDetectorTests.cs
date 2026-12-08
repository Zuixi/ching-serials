using System.Text;
using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class LineEndingMismatchDetectorTests
{
    private static DataFrame MakeFrame(long seq, FrameDirection direction, string text) =>
        new(seq, DateTimeOffset.UtcNow, direction, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Observe_DelimiterFramedShellDoublePromptAfterCrLfTx_Triggers()
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "ls\r\n")));
        Assert.True(detector.IsArmed);
        Assert.False(detector.Observe(MakeFrame(2, FrameDirection.Rx, "ls\r\r\n")));
        Assert.False(detector.Observe(MakeFrame(3, FrameDirection.Rx, "app  data  misc  power  system  vendor\r\n")));
        Assert.False(detector.Observe(MakeFrame(4, FrameDirection.Rx, "chipset  log  nfc  service  updater\r\n")));
        Assert.False(detector.Observe(MakeFrame(5, FrameDirection.Rx, "# \r\r\n")));
        Assert.True(detector.Observe(MakeFrame(6, FrameDirection.Rx, "# ")));
        Assert.False(detector.IsArmed);
    }

    [Fact]
    public void Observe_IdleTimeoutBundledChunkEndingWithDoublePrompt_Triggers()
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "ls\r\n")));
        Assert.True(detector.Observe(MakeFrame(
            2,
            FrameDirection.Rx,
            "chipset  log  nfc\r\nroot@dev:~# \r\r\nroot@dev:~# ")));
    }

    [Fact]
    public void Observe_BareCrLfWakeUpDoublePrompt_Triggers()
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "\r\n")));
        Assert.False(detector.Observe(MakeFrame(2, FrameDirection.Rx, "# \r\r\n")));
        Assert.True(detector.Observe(MakeFrame(3, FrameDirection.Rx, "# ")));
    }

    [Theory]
    [InlineData("ls\r")]
    [InlineData("ls\n")]
    [InlineData("ls")]
    [InlineData("cmd1\r\ncmd2\r\n")]
    public void Observe_NonSingleLineCrLfTx_StaysDisarmed(string txPayload)
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, txPayload)));
        Assert.False(detector.IsArmed);
        Assert.False(detector.Observe(MakeFrame(2, FrameDirection.Rx, "# \r\r\n")));
        Assert.False(detector.Observe(MakeFrame(3, FrameDirection.Rx, "# ")));
    }

    [Fact]
    public void Observe_AtModemResponsesAndRepeatedDelimitedLines_DoNotFalsePositive()
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "AT\r\n")));
        Assert.False(detector.Observe(MakeFrame(2, FrameDirection.Rx, "OK\r\n")));
        Assert.False(detector.Observe(MakeFrame(3, FrameDirection.Rx, "OK\r\n")));

        // Blank/whitespace-only trailing frames must never trigger.
        Assert.False(detector.Observe(MakeFrame(4, FrameDirection.Tx, "AT\r\n")));
        Assert.False(detector.Observe(MakeFrame(5, FrameDirection.Rx, "   \r\n")));
        Assert.False(detector.Observe(MakeFrame(6, FrameDirection.Rx, "   ")));

        // Oversized (> MaxPromptBytes) lines must never trigger.
        var longLine = new string('X', LineEndingMismatchDetector.MaxPromptBytes + 1);
        Assert.False(detector.Observe(MakeFrame(7, FrameDirection.Tx, "AT\r\n")));
        Assert.False(detector.Observe(MakeFrame(8, FrameDirection.Rx, longLine + "\r\n")));
        Assert.False(detector.Observe(MakeFrame(9, FrameDirection.Rx, longLine)));
    }

    [Fact]
    public void Observe_MarkerFrameResetsArmedState()
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "ls\r\n")));
        Assert.False(detector.Observe(MakeFrame(2, FrameDirection.Rx, "# \r\r\n")));
        Assert.False(detector.Observe(MakeFrame(3, FrameDirection.Marker, "marker:disconnected")));
        Assert.False(detector.IsArmed);
        Assert.False(detector.Observe(MakeFrame(4, FrameDirection.Rx, "# ")));
    }

    [Theory]
    [InlineData("# # ")]
    [InlineData("$ $ ")]
    [InlineData("=> => ")]
    [InlineData("root@dev:~# root@dev:~# ")]
    [InlineData("# \r# ")]
    public void Observe_BareCanonicalTtyDoubledPromptInSingleFrame_Triggers(string doubledPrompt)
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "ls\r\n")));
        Assert.True(detector.Observe(MakeFrame(2, FrameDirection.Rx, doubledPrompt)));
        Assert.False(detector.IsArmed);
    }

    [Theory]
    [InlineData("00")]
    [InlineData("AA")]
    [InlineData("OKOK")]
    [InlineData("abab")]
    [InlineData("12:12:")]
    [InlineData("OK\rOK")]
    [InlineData("OK\r\nOK")]
    public void Observe_RepeatedNonPromptDataBytes_DoNotFalsePositive(string payload)
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "AT\r\n")));
        Assert.False(detector.Observe(MakeFrame(2, FrameDirection.Rx, payload)));
    }

    [Fact]
    public void Observe_AtModemOkLineFollowedByTimeoutFlushedOk_DoesNotFalsePositive()
    {
        var detector = new LineEndingMismatchDetector();

        Assert.False(detector.Observe(MakeFrame(1, FrameDirection.Tx, "AT\r\n")));
        Assert.False(detector.Observe(MakeFrame(2, FrameDirection.Rx, "OK\r\n")));
        Assert.False(detector.Observe(MakeFrame(3, FrameDirection.Rx, "OK")));
    }
}
