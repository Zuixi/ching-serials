using System.Text;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class AutoReplyMatcherTests
{
    private static AutoReplyRule Rule(
        string pattern,
        AutoReplyMatchMode mode = AutoReplyMatchMode.Contains,
        bool caseSensitive = false,
        string reply = "OK",
        PayloadFormat replyFormat = PayloadFormat.Text,
        TextEncodingKind matchEncoding = TextEncodingKind.Utf8) =>
        new(
            "id",
            "Rule",
            pattern,
            mode,
            caseSensitive,
            MatchEncoding: matchEncoding,
            ReplyPayload: reply,
            ReplyFormat: replyFormat);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Theory]
    [InlineData("OK", "OK", true)]
    [InlineData("ok", "OK", true)] // case-insensitive default
    [InlineData("nope", "OK", false)]
    public void Contains_MatchesExpected(string pattern, string payload, bool expected)
    {
        Assert.Equal(expected, AutoReplyMatcher.Matches(Rule(pattern), Utf8(payload)));
    }

    [Fact]
    public void CaseSensitive_ContainsRespectsOrdinalCase()
    {
        Assert.False(AutoReplyMatcher.Matches(Rule("ok", caseSensitive: true), Utf8("OK")));
        Assert.True(AutoReplyMatcher.Matches(Rule("OK", caseSensitive: true), Utf8("OK")));
    }

    [Theory]
    [InlineData("PING", "PING", true)]
    [InlineData("PING", "PING\r\n", false)]
    public void Equals_MatchesWholeDecodedText(string pattern, string payload, bool expected)
    {
        Assert.Equal(expected, AutoReplyMatcher.Matches(Rule(pattern, AutoReplyMatchMode.Equals), Utf8(payload)));
    }

    [Fact]
    public void StartsWith_MatchesPrefix()
    {
        Assert.True(AutoReplyMatcher.Matches(Rule("AT+", AutoReplyMatchMode.StartsWith), Utf8("AT+CSQ")));
        Assert.False(AutoReplyMatcher.Matches(Rule("AT+", AutoReplyMatchMode.StartsWith), Utf8("AT")));
    }

    [Theory]
    [InlineData("^OK$", "OK", true)]
    [InlineData("^OK$", "OKAY", false)]
    [InlineData("(?<![0-9])42", "x42", true)]
    public void Regex_MatchesEvaluatedPattern(string pattern, string payload, bool expected)
    {
        Assert.Equal(expected, AutoReplyMatcher.Matches(Rule(pattern, AutoReplyMatchMode.Regex), Utf8(payload)));
    }

    [Fact]
    public void Regex_InvalidPattern_FailsClosed()
    {
        Assert.False(AutoReplyMatcher.Matches(Rule("(", AutoReplyMatchMode.Regex), Utf8("anything")));
    }

    [Fact]
    public void HexPrefix_MatchesRawLeadingBytes()
    {
        var rule = Rule("AA 55", AutoReplyMatchMode.HexPrefix);
        Assert.True(AutoReplyMatcher.Matches(rule, [0xAA, 0x55, 0x01]));
        Assert.False(AutoReplyMatcher.Matches(rule, [0x01, 0xAA, 0x55]));
        Assert.False(AutoReplyMatcher.Matches(Rule("---", AutoReplyMatchMode.HexPrefix), [0xAA, 0x55]));
    }

    [Fact]
    public void GbkAndAsciiEncoding_DecodesAndMatchesCorrectly()
    {
        EncodingRegistry.EnsureRegistered();
        var gbkBytes = EncodingRegistry.GetEncoding(TextEncodingKind.Gbk).GetBytes("设备就绪");
        var gbkRule = Rule("就绪", AutoReplyMatchMode.Contains, matchEncoding: TextEncodingKind.Gbk);
        Assert.True(AutoReplyMatcher.Matches(gbkRule, gbkBytes));

        var asciiRule = Rule("READY", AutoReplyMatchMode.Equals, matchEncoding: TextEncodingKind.Ascii);
        Assert.True(AutoReplyMatcher.Matches(asciiRule, Encoding.ASCII.GetBytes("READY")));
    }

    [Fact]
    public void EmptyPatternOrPayload_NeverMatches()
    {
        Assert.False(AutoReplyMatcher.Matches(Rule(string.Empty), Utf8("OK")));
        Assert.False(AutoReplyMatcher.Matches(Rule("OK"), []));
    }

    [Fact]
    public void ToSendRequest_HexReplyForcesNoLineEnding_WhileTextAndMixedPreserveIt()
    {
        var hex = new AutoReplyRule("id", "R", "P", ReplyPayload: "AA BB", ReplyFormat: PayloadFormat.Hex, ReplyLineEnding: LineEndingKind.CrLf);
        Assert.Equal(LineEndingKind.None, hex.ToSendRequest().LineEnding);

        var text = new AutoReplyRule("id", "R", "P", ReplyPayload: "OK", ReplyFormat: PayloadFormat.Text, ReplyLineEnding: LineEndingKind.CrLf);
        Assert.Equal(LineEndingKind.CrLf, text.ToSendRequest().LineEnding);

        var mixed = new AutoReplyRule("id", "R", "P", ReplyPayload: @"AT\x0D", ReplyFormat: PayloadFormat.Mixed, ReplyLineEnding: LineEndingKind.Lf);
        Assert.Equal(LineEndingKind.Lf, mixed.ToSendRequest().LineEnding);
    }

    [Fact]
    public void Validate_AcceptsWellFormedRulesIncludingMixedAndChecksum()
    {
        var registry = new ChecksumRegistry();
        var textRule = Rule("PING", AutoReplyMatchMode.Contains, reply: "PONG") with
        {
            ReplyChecksumProviderId = "crc16-modbus",
        };
        Assert.True(AutoReplyMatcher.Validate(textRule, registry).IsValid);
        Assert.True(AutoReplyMatcher.IsValid(textRule, out var error));
        Assert.Null(error);

        var mixedRule = Rule("PING", AutoReplyMatchMode.Contains, reply: @"OK\x0D\n", replyFormat: PayloadFormat.Mixed);
        Assert.True(AutoReplyMatcher.Validate(mixedRule, registry).IsValid);
    }

    [Theory]
    [InlineData("", AutoReplyMatchMode.Contains, "OK", PayloadFormat.Text, "AutoReply_ErrorPatternRequired", null)]
    [InlineData("---", AutoReplyMatchMode.HexPrefix, "OK", PayloadFormat.Text, "AutoReply_ErrorPatternRequired", null)]
    [InlineData("(", AutoReplyMatchMode.Regex, "OK", PayloadFormat.Text, "AutoReply_ErrorInvalidRegex", null)]
    [InlineData("AA ZZ", AutoReplyMatchMode.HexPrefix, "OK", PayloadFormat.Text, "Error_HexInvalidChar", 4)]
    [InlineData("AA B", AutoReplyMatchMode.HexPrefix, "OK", PayloadFormat.Text, "Error_HexOddLength", 4)]
    [InlineData("PING", AutoReplyMatchMode.Contains, "", PayloadFormat.Text, "AutoReply_ErrorReplyRequired", null)]
    [InlineData("PING", AutoReplyMatchMode.Contains, "   ", PayloadFormat.Hex, "AutoReply_ErrorReplyRequired", null)]
    [InlineData("PING", AutoReplyMatchMode.Contains, "---", PayloadFormat.Hex, "AutoReply_ErrorReplyRequired", null)]
    [InlineData("PING", AutoReplyMatchMode.Contains, "01 ZZ", PayloadFormat.Hex, "Error_HexInvalidChar", 4)]
    [InlineData("PING", AutoReplyMatchMode.Contains, "01 2", PayloadFormat.Hex, "Error_HexOddLength", 4)]
    [InlineData("PING", AutoReplyMatchMode.Contains, "", PayloadFormat.Mixed, "AutoReply_ErrorReplyRequired", null)]
    [InlineData("PING", AutoReplyMatchMode.Contains, @"OK\q", PayloadFormat.Mixed, "Error_MixedInvalidEscape", 4)]
    [InlineData("PING", AutoReplyMatchMode.Contains, @"OK\xG1", PayloadFormat.Mixed, "Error_MixedInvalidHexEscape", 5)]
    public void Validate_RejectsMalformedRuleWithExactPosition(
        string pattern,
        AutoReplyMatchMode mode,
        string reply,
        PayloadFormat replyFormat,
        string expectedKey,
        int? expectedPos)
    {
        var rule = Rule(pattern, mode, reply: reply, replyFormat: replyFormat);
        var result = AutoReplyMatcher.Validate(rule);

        Assert.False(result.IsValid);
        Assert.Equal(expectedKey, result.ErrorKey);
        Assert.Equal(expectedPos, result.ErrorPosition);
    }

    [Fact]
    public void Validate_RejectsOutOfRangeTimingAndUnknownChecksum()
    {
        var registry = new ChecksumRegistry();
        var baseRule = Rule("PING", reply: "PONG");

        Assert.Equal("AutoReply_ErrorDelayRange", AutoReplyMatcher.Validate(baseRule with { DelayMs = -1 }).ErrorKey);
        Assert.Equal("AutoReply_ErrorDelayRange", AutoReplyMatcher.Validate(baseRule with { DelayMs = AutoReplyMatcher.MaxDelayMs + 1 }).ErrorKey);
        Assert.Equal("AutoReply_ErrorCooldownRange", AutoReplyMatcher.Validate(baseRule with { CooldownMs = -1 }).ErrorKey);
        Assert.Equal("AutoReply_ErrorCooldownRange", AutoReplyMatcher.Validate(baseRule with { CooldownMs = AutoReplyMatcher.MaxCooldownMs + 1 }).ErrorKey);
        Assert.Equal("AutoReply_ErrorMaxFiresRange", AutoReplyMatcher.Validate(baseRule with { MaxFires = 0 }).ErrorKey);
        Assert.Equal("AutoReply_ErrorMaxFiresRange", AutoReplyMatcher.Validate(baseRule with { MaxFires = -3 }).ErrorKey);
        Assert.Equal("AutoReply_ErrorGeneric", AutoReplyMatcher.Validate(baseRule with { ReplyChecksumProviderId = "does-not-exist" }, registry).ErrorKey);
    }

    [Fact]
    public void CompiledRuleAndDecodeCache_MatchIdenticallyAcrossRules()
    {
        var rules = new[]
        {
            Rule("AT+", AutoReplyMatchMode.StartsWith),
            Rule(@"CSQ=\d+", AutoReplyMatchMode.Regex),
            Rule("41 54 2B", AutoReplyMatchMode.HexPrefix),
        };
        var compiled = rules.Select(CompiledAutoReplyRule.Compile).ToArray();
        var payload = Utf8("AT+CSQ=28");

        var cache = new FrameDecodeCache();
        for (var i = 0; i < compiled.Length; i++)
        {
            Assert.Equal(
                AutoReplyMatcher.Matches(rules[i], payload),
                compiled[i].Matches(payload, ref cache));
        }
    }

    [Fact]
    public void EvaluateDryRun_ReturnsEnabledMatchesWithExactWireBytesAndChecksum()
    {
        var registry = new ChecksumRegistry();
        var rules = new[]
        {
            new AutoReplyRule(
                "r-1",
                "ModbusAck",
                "01 03",
                AutoReplyMatchMode.HexPrefix,
                ReplyPayload: "01 03 00 00",
                ReplyFormat: PayloadFormat.Hex,
                ReplyChecksumProviderId: "crc16-modbus"),
            new AutoReplyRule(
                "r-disabled",
                "DisabledRule",
                "01 03",
                AutoReplyMatchMode.HexPrefix,
                ReplyPayload: "FF",
                ReplyFormat: PayloadFormat.Hex,
                IsEnabled: false),
            new AutoReplyRule(
                "r-no-match",
                "Ping",
                "PING",
                AutoReplyMatchMode.Contains,
                ReplyPayload: "PONG"),
        };

        var matches = AutoReplyMatcher.EvaluateDryRun(rules, [0x01, 0x03, 0x00, 0x01], registry);
        var match = Assert.Single(matches);
        Assert.Equal("r-1", match.Rule.Id);
        Assert.Equal(2, match.ChecksumBytes.Length);
        Assert.Equal(6, match.ReplyBytes.Length);
        Assert.Equal([0x01, 0x03, 0x00, 0x00], match.ReplyBytes[..4]);
        Assert.Equal(match.ChecksumBytes, match.ReplyBytes[4..]);
    }
}
