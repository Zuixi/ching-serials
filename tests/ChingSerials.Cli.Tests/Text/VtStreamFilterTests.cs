using System.Buffers;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Text;
using ChingSerials.Cli.Tests.TestHelpers;
using Xunit;

namespace ChingSerials.Cli.Tests.Text;

public sealed class VtStreamFilterTests
{
    public static TheoryData<string, string> SafeCases => new()
    {
        { "hello", "hello" },
        { "\u001b[31mX\u001b[0m", "\u001b[31mX\u001b[0m" },
        { "\u001b[38:2::255:0:0mX", "\u001b[38:2::255:0:0mX" },
        { "\u001b[4:3mX", "\u001b[4:3mX" },
        { "\u001b[1;1HX", "\u001b[1;1HX" },
        { "\u001b[2SX\u001b[2TY", "\u001b[2SX\u001b[2TY" },
        { "\u001b[2JX", "\u001b[2JX" },
        { "\u001b[0JX", "\u001b[0JX" },
        { "\u001b[1JX", "\u001b[1JX" },
        { "\u001b[?25lX\u001b[?25h", "\u001b[?25lX\u001b[?25h" },
        { "\u001b[?7hX\u001b[?7l", "\u001b[?7hX\u001b[?7l" },
        { "\u001b[?7;25hX", "\u001b[?7;25hX" },
        { "\u001b[5nX", "\u001b[5nX" },
        { "\u001b[6nX", "\u001b[6nX" },
        { "\u001b7X\u001b8Y\u001bDZ\u001bEW\u001bMV", "\u001b7X\u001b8Y\u001bDZ\u001bEW\u001bMV" },
        { "\a\b\t\n\v\f\rABC", "\a\b\t\n\v\f\rABC" },
        { "中文😀", "中文😀" },
        { "\u001bcX", "X" },
        { "\u000eX\u000fY", "XY" },
        { "\u001bOPX", "X" },
        { "\u001bOAX", "X" },
        { "\u001b(0X", "X" },
        { "\u001b#8X", "X" },
        { "\u001b%GX", "X" },
        { "\u001b[!pX", "X" },
        { "\u001b[1$rX", "X" },
        { "\u001b[2qX", "X" },
        { "\u001b[3JX", "X" },
        { "\u001b[2;3JX", "X" },
        { "\u001b[cX", "X" },
        { "\u001b[>cX", "X" },
        { "\u001b[18tX", "X" },
        { "\u001b[?1049hX", "X" },
        { "\u001b[?47hX", "X" },
        { "\u001b[?1047hX", "X" },
        { "\u001b[?25;1049hX", "X" },
        { "\u001b[?2004hX", "X" },
        { "\u001b[?1000hX", "X" },
        { "\u001b[?1001hX", "X" },
        { "\u001b[?1002hX", "X" },
        { "\u001b[?1003hX", "X" },
        { "\u001b[?1004hX", "X" },
        { "\u001b[?1005hX", "X" },
        { "\u001b[?1006hX", "X" },
        { "\u001b[?1015hX", "X" },
        { "\u001b]0;title\u0007X", "X" },
        { "\u001b]8;;http://evil.example\u001b\\X", "X" },
        { "\u001b]52;c;SGVsbG8=\u0007X", "X" },
        { "\u001bPpayload\u001b\\X", "X" },
        { "\u001b_payload\u001b\\X", "X" },
        { "\u001b^payload\u001b\\X", "X" },
        { "\u001bXpayload\u001b\\X", "X" },
        { "\u0080\u0085\u0090\u009b\u009fX", "X" },
        { "A\u007fB", "AB" },
    };

    public static TheoryData<string, string> RawCases => new()
    {
        { "\u001b[?1049h\u001b]0;t\u0007\u000e\u001bOP\u007f\u0085X", "\u001b[?1049h\u001b]0;t\u0007\u000e\u001bOP\u007f\u0085X" },
        { "plain text", "plain text" },
        { "😀", "😀" },
        { "\uD83D", "\uD83D" },
    };

    public static TheoryData<string, string> BlockedCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var row in SafeCases)
            {
                if ((string)row[1] == "X")
                {
                    data.Add((string)row[0], (string)row[1]);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(SafeCases))]
    public void Safe_MatchesExpectedAtWholeChunk(string input, string expected)
    {
        Assert.Equal(expected, new VtStreamFilter(VtPolicy.Safe).Process(input));
    }

    [Theory]
    [MemberData(nameof(SafeCases))]
    public void Safe_MatchesExpectedSplitAtEveryCodeUnitBoundary(string input, string expected)
    {
        for (var split = 0; split <= input.Length; split++)
        {
            var filter = new VtStreamFilter(VtPolicy.Safe);
            var writer = new ArrayBufferWriter<char>();
            filter.Write(input.AsSpan(0, split), writer);
            filter.Write(input.AsSpan(split), writer);

            Assert.Equal(expected, new string(writer.WrittenSpan));
        }
    }

    [Theory]
    [MemberData(nameof(SafeCases))]
    public void Safe_MatchesExpectedOneCodeUnitAtATime(string input, string expected)
    {
        Assert.Equal(expected, ProcessChunked(VtPolicy.Safe, input, 1));
    }

    [Theory]
    [MemberData(nameof(RawCases))]
    public void Raw_PassesEverythingUnchangedAcrossChunkBoundaries(string input, string expected)
    {
        Assert.Equal(expected, new VtStreamFilter(VtPolicy.Raw).Process(input));
        Assert.Equal(expected, ProcessChunked(VtPolicy.Raw, input, 1));
        for (var split = 0; split <= input.Length; split++)
        {
            var filter = new VtStreamFilter(VtPolicy.Raw);
            var writer = new ArrayBufferWriter<char>();
            filter.Write(input.AsSpan(0, split), writer);
            filter.Write(input.AsSpan(split), writer);
            Assert.Equal(expected, new string(writer.WrittenSpan));
        }
    }

    [Fact]
    public void Strip_DropsSequencesAndDisallowedControls()
    {
        Assert.Equal("hello", new VtStreamFilter(VtPolicy.Strip).Process("hello"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Strip).Process("\u001b[31mX\u001b[0m"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Strip).Process("\u001b7X"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Strip).Process("\u001b]0;t\u0007X"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Strip).Process("\u001bOPX"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Strip).Process("\u000eX\u000f"));
        Assert.Equal("AB", new VtStreamFilter(VtPolicy.Strip).Process("A\u007fB"));
        Assert.Equal("\b\t\n\r", new VtStreamFilter(VtPolicy.Strip).Process("\a\b\t\n\v\f\r"));
        Assert.Equal("中文X", new VtStreamFilter(VtPolicy.Strip).Process("中\u0085文X"));
    }

    [Fact]
    public void Strip_DropsEveryC1Control()
    {
        for (var code = 0x80; code <= 0x9F; code++)
        {
            var input = ((char)code).ToString() + "X";
            Assert.Equal("X", new VtStreamFilter(VtPolicy.Strip).Process(input));
        }
    }

    [Theory]
    [MemberData(nameof(BlockedCases))]
    public void Strip_DropsEveryBlockedSequenceClass(string input, string expected)
    {
        _ = expected;
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Strip).Process(input));
        Assert.Equal("X", ProcessChunked(VtPolicy.Strip, input, 1));
    }

    [Theory]
    [MemberData(nameof(BlockedCases))]
    public void Raw_PassesEveryBlockedSequenceClassUnchanged(string input, string expected)
    {
        _ = expected;
        Assert.Equal(input, new VtStreamFilter(VtPolicy.Raw).Process(input));
        Assert.Equal(input, ProcessChunked(VtPolicy.Raw, input, 1));
    }

    [Fact]
    public void Safe_DropsEveryC1ControlButRawPassesIt()
    {
        for (var code = 0x80; code <= 0x9F; code++)
        {
            var input = ((char)code).ToString() + "X";
            Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process(input));
            Assert.Equal(input, new VtStreamFilter(VtPolicy.Raw).Process(input));
        }
    }

    [Theory]
    [InlineData("\u001bOP")]
    [InlineData("\u001bOA")]
    public void Safe_Ss3SequenceSplitAtEveryBoundaryNeverLeaksItsFinalByte(string sequence)
    {
        for (var split = 0; split <= sequence.Length; split++)
        {
            var filter = new VtStreamFilter(VtPolicy.Safe);
            var writer = new ArrayBufferWriter<char>();
            filter.Write(sequence.AsSpan(0, split), writer);
            filter.Write(sequence.AsSpan(split), writer);
            filter.Write("X", writer);

            Assert.Equal("X", new string(writer.WrittenSpan));
        }
    }

    [Fact]
    public void Safe_CsiQueryTokenBucketAllowsBurstAndRefillsAtSustainedRate()
    {
        var time = new FakeTimeProvider();
        var drops = 0;
        var filter = new VtStreamFilter(VtPolicy.Safe, time, _ => drops++);
        var writer = new ArrayBufferWriter<char>();

        for (var index = 0; index < 16; index++)
        {
            filter.Write("\u001b[6n", writer);
        }

        Assert.Equal(16 * 4, writer.WrittenSpan.Length);
        Assert.Equal(0, drops);

        filter.Write("\u001b[6n", writer);
        Assert.Equal(16 * 4, writer.WrittenSpan.Length);
        Assert.Equal(1, drops);
        Assert.Equal(1, filter.RateLimitedDropCount);

        time.Advance(TimeSpan.FromMilliseconds(100));
        for (var index = 0; index < 3; index++)
        {
            filter.Write("\u001b[5n", writer);
        }

        Assert.Equal(19 * 4, writer.WrittenSpan.Length);
        Assert.Equal(1, drops);

        filter.Write("\u001b[5n", writer);
        Assert.Equal(2, drops);
        Assert.Equal(2, filter.RateLimitedDropCount);

        time.Advance(TimeSpan.FromSeconds(1));
        for (var index = 0; index < 16; index++)
        {
            filter.Write("\u001b[6n", writer);
        }

        Assert.Equal(35 * 4, writer.WrittenSpan.Length);
        Assert.Equal(2, drops);

        filter.Write("\u001b[6n", writer);
        Assert.Equal(3, drops);
    }

    [Fact]
    public void Safe_AllowsCsiBodyAtCapAndDrainsOnOverflowWithoutPrintingDigits()
    {
        var atCap = "\u001b[" + new string('1', VtStreamFilter.CsiBufferCap) + "mX";
        Assert.Equal(atCap, new VtStreamFilter(VtPolicy.Safe).Process(atCap));

        var overCap = "\u001b[" + new string('1', VtStreamFilter.CsiBufferCap + 1) + "mX";
        var output = new VtStreamFilter(VtPolicy.Safe).Process(overCap);
        Assert.Equal("X", output);
        Assert.DoesNotContain('1', output);
    }

    [Fact]
    public void Safe_UnterminatedDroppedStringRecoversAtCap()
    {
        var input = "\u001b]" + new string('X', VtStreamFilter.DroppedStringCap) + "OK";
        Assert.Equal("OK", new VtStreamFilter(VtPolicy.Safe).Process(input));
        Assert.Equal("OK", ProcessChunked(VtPolicy.Safe, input, 1));
    }

    [Fact]
    public void Safe_TerminatedDroppedStringNeverReachesTheCap()
    {
        var input = "\u001b]" + new string('X', VtStreamFilter.DroppedStringCap - 1) + "\aOK";
        Assert.Equal("OK", new VtStreamFilter(VtPolicy.Safe).Process(input));
    }

    [Fact]
    public void Safe_HandlesEcma48AbortAndCancelRecovery()
    {
        Assert.Equal("\u001b7X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b\u001b7X"));
        Assert.Equal("\u001b7X", new VtStreamFilter(VtPolicy.Safe).Process("\u001bO\u001b7X"));
        Assert.Equal("\u001b7X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b(\u001b7X"));
        Assert.Equal("\u001b[2JX", new VtStreamFilter(VtPolicy.Safe).Process("\u001b[1\u001b[2JX"));
        Assert.Equal(
            "\u001b[2JX",
            new VtStreamFilter(VtPolicy.Safe).Process(
                "\u001b[" + new string('1', VtStreamFilter.CsiBufferCap + 40) + "\u001b[2JX"));
        Assert.Equal("\aX", new VtStreamFilter(VtPolicy.Safe).Process("\u001b\aX"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b[1\u0018X"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b[1\u001aX"));
        Assert.Equal("\aX", new VtStreamFilter(VtPolicy.Safe).Process("\u001b[1\aX"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b[1\u0085X"));
        Assert.Equal("中X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b[1中X"));
        Assert.Equal("\aX", new VtStreamFilter(VtPolicy.Safe).Process("\u001bO\aX"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001bO\u0085X"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b(\u0085X"));
        Assert.Equal(
            "X",
            new VtStreamFilter(VtPolicy.Safe).Process(
                "\u001b[" + new string('1', VtStreamFilter.CsiBufferCap + 40) + "\u0085X"));
    }

    [Fact]
    public void Safe_DroppedStringTerminatorsAreHandledCorrectly()
    {
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b]0;t\u001b\\X"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b]0;t\u009cX"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b]0;t\u0007X"));
        Assert.Equal(string.Empty, new VtStreamFilter(VtPolicy.Safe).Process("\u001bPpayload\u0007X"));
        Assert.Equal("Y", new VtStreamFilter(VtPolicy.Safe).Process("\u001bPpayload\u0007X\u001b\\Y"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b]0;t\u0018X"));
        Assert.Equal("X", new VtStreamFilter(VtPolicy.Safe).Process("\u001b]0;t\u001aX"));
    }

    [Fact]
    public void Safe_StringDropEsc_HandlesBelC1StAndCapsRepeatedEscapes()
    {
        Assert.Equal("OK", new VtStreamFilter(VtPolicy.Safe).Process("\u001b]0;a\u001b\u0007OK"));
        Assert.Equal("OK", new VtStreamFilter(VtPolicy.Safe).Process("\u001bPa\u001b\u009cOK"));
        Assert.Equal(
            "OK",
            new VtStreamFilter(VtPolicy.Safe).Process("\u001b]" + new string('\u001b', VtStreamFilter.DroppedStringCap) + "OK"));
        Assert.Equal(
            "OK",
            new VtStreamFilter(VtPolicy.Safe).Process("\u001b]" + new string('X', VtStreamFilter.DroppedStringCap - 1) + "\u001bOK"));
        Assert.Equal(
            "OK",
            new VtStreamFilter(VtPolicy.Safe).Process("\u001b]" + new string('X', VtStreamFilter.DroppedStringCap - 1) + "\u001b\\OK"));
    }

    [Fact]
    public void Safe_CarriesHighSurrogateAcrossChunks()
    {
        var filter = new VtStreamFilter(VtPolicy.Safe);
        var writer = new ArrayBufferWriter<char>();

        filter.Write("A\uD83D", writer);
        Assert.Equal("A", new string(writer.WrittenSpan));

        filter.Write("\uDE00B", writer);
        Assert.Equal("A😀B", new string(writer.WrittenSpan));
    }

    [Fact]
    public void Safe_ReplacesLoneHighSurrogateWhenNextChunkDoesNotStartWithLowSurrogate()
    {
        var filter = new VtStreamFilter(VtPolicy.Safe);
        var writer = new ArrayBufferWriter<char>();

        filter.Write("A\uD83D", writer);
        filter.Write("B", writer);

        Assert.Equal("A�B", new string(writer.WrittenSpan));
    }

    [Fact]
    public void Safe_ReplacesUnpairedLowSurrogate()
    {
        Assert.Equal("A�B", new VtStreamFilter(VtPolicy.Safe).Process("A\uDE00B"));
    }

    [Fact]
    public void Reset_ReturnsToGroundAndClearsSurrogateCarry()
    {
        var filter = new VtStreamFilter(VtPolicy.Safe);
        var writer = new ArrayBufferWriter<char>();

        filter.Write("\u001b]0;unterminated", writer);
        filter.Write("A\uD83D", writer);
        filter.Reset();
        filter.Write("X", writer);

        Assert.Equal("X", new string(writer.WrittenSpan));
    }

    [Fact]
    public void Safe_TracksSawScrollRegionOnlyWhenAllowedCsiRIsEmittedAndKeepsItAcrossReset()
    {
        var filter = new VtStreamFilter(VtPolicy.Safe);
        Assert.False(filter.SawScrollRegion);

        _ = filter.Process("hello \u001b[32mgreen\u001b[0m\u001b[2;1H");
        Assert.False(filter.SawScrollRegion);

        // Rejected private and intermediate-byte 'r' sequences must not mark scroll regions dirty.
        _ = filter.Process("\u001b[?1;5r\u001b[1$r");
        Assert.False(filter.SawScrollRegion);

        _ = filter.Process("\u001b[1;5r");
        Assert.True(filter.SawScrollRegion);

        // Parser recovery after an RX drop must not clear the sticky host-terminal dirty flag.
        filter.Reset();
        Assert.True(filter.SawScrollRegion);
    }

    [Fact]
    public void Strip_NeverMarksSawScrollRegion()
    {
        var filter = new VtStreamFilter(VtPolicy.Strip);
        _ = filter.Process("\u001b[1;5rhello");

        Assert.False(filter.SawScrollRegion);
    }

    private static string ProcessChunked(VtPolicy policy, string input, int chunkSize)
    {
        var filter = new VtStreamFilter(policy);
        var writer = new ArrayBufferWriter<char>();
        for (var index = 0; index < input.Length; index += chunkSize)
        {
            filter.Write(input.AsSpan(index, Math.Min(chunkSize, input.Length - index)), writer);
        }

        return new string(writer.WrittenSpan);
    }
}
