using ChingSerials.Cli.Cli.Args;
using Xunit;

namespace ChingSerials.Cli.Tests.Args;

public sealed class KeySpecTests
{
    [Theory]
    [InlineData("ctrl+a", 0x01)]
    [InlineData("ctrl+b", 0x02)]
    [InlineData("ctrl+c", 0x03)]
    [InlineData("ctrl+h", 0x08)]
    [InlineData("ctrl+i", 0x09)]
    [InlineData("ctrl+j", 0x0A)]
    [InlineData("ctrl+m", 0x0D)]
    [InlineData("ctrl+z", 0x1A)]
    [InlineData("ctrl+[", 0x1B)]
    [InlineData(@"ctrl+\", 0x1C)]
    [InlineData("ctrl+]", 0x1D)]
    [InlineData("ctrl+^", 0x1E)]
    [InlineData("ctrl+_", 0x1F)]
    [InlineData("CTRL+A", 0x01)]
    [InlineData("Ctrl+Z", 0x1A)]
    [InlineData("CTRL+]", 0x1D)]
    public void TryParse_AcceptsCtrlGrammar_CaseInsensitive(string text, int expectedValue)
    {
        Assert.True(KeySpec.TryParse(text, out var keySpec));
        Assert.Equal((byte)expectedValue, keySpec.Value);
    }

    [Theory]
    [InlineData("0x01", 0x01)]
    [InlineData("0x1d", 0x1D)]
    [InlineData("0X1E", 0x1E)]
    [InlineData("0x1F", 0x1F)]
    public void TryParse_AcceptsHexControlByte_CaseInsensitive(string text, int expectedValue)
    {
        Assert.True(KeySpec.TryParse(text, out var keySpec));
        Assert.Equal((byte)expectedValue, keySpec.Value);
    }

    [Theory]
    [InlineData("ctrl+@")]
    [InlineData("0x00")]
    [InlineData("0x20")]
    [InlineData("0xff")]
    [InlineData("0x1")]
    [InlineData("ctrl+")]
    [InlineData("ctrl+shift+a")]
    [InlineData("ctrl+1")]
    [InlineData("a")]
    [InlineData("none")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TryParse_RejectsInvalidGrammarOrRange(string? text)
    {
        Assert.False(KeySpec.TryParse(text, out _));
    }

    [Theory]
    [InlineData(0x03)]
    [InlineData(0x08)]
    [InlineData(0x09)]
    [InlineData(0x0A)]
    [InlineData(0x0D)]
    [InlineData(0x1B)]
    [InlineData(0x7F)]
    public void IsForbidden_TrueForDeviceReservedKeys(int value)
    {
        Assert.True(new KeySpec((byte)value).IsForbidden);
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x02)]
    [InlineData(0x04)]
    [InlineData(0x1D)]
    [InlineData(0x1E)]
    [InlineData(0x1F)]
    public void IsForbidden_FalseForUsableKeys(int value)
    {
        Assert.False(new KeySpec((byte)value).IsForbidden);
    }

    [Fact]
    public void TryParse_StillParsesForbiddenKey_SoCallerCanReportIt()
    {
        // Parsing and semantic rejection are deliberately separate: ctrl+c is a valid control byte
        // but can never be an escape/command key, and the parser must say so precisely.
        Assert.True(KeySpec.TryParse("ctrl+c", out var escape));
        Assert.Equal(0x03, escape.Value);
        Assert.True(escape.IsForbidden);
    }

    [Theory]
    [InlineData(0x01, "Ctrl+A")]
    [InlineData(0x1A, "Ctrl+Z")]
    [InlineData(0x1B, "Ctrl+[")]
    [InlineData(0x1C, @"Ctrl+\")]
    [InlineData(0x1D, "Ctrl+]")]
    [InlineData(0x1E, "Ctrl+^")]
    [InlineData(0x1F, "Ctrl+_")]
    public void DisplayName_MatchesBannerVocabulary(int value, string expected)
    {
        Assert.Equal(expected, new KeySpec((byte)value).DisplayName);
    }

    [Fact]
    public void Defaults_AreCtrlBracketAndCtrlCaret()
    {
        Assert.Equal(0x1D, KeySpec.DefaultEscape.Value);
        Assert.Equal("Ctrl+]", KeySpec.DefaultEscape.DisplayName);
        Assert.Equal(0x1E, KeySpec.DefaultCommandKey.Value);
        Assert.Equal("Ctrl+^", KeySpec.DefaultCommandKey.DisplayName);
    }
}
