using ChingSerials.Core.Updates;
using Xunit;

namespace ChingSerials.Core.Tests.Updates;

public sealed class SemanticVersionTests
{
    [Theory]
    [InlineData("2.3.0", 2, 3, 0, null)]
    [InlineData("v2.3.0", 2, 3, 0, null)]
    [InlineData("V0.0.5+abc1234", 0, 0, 5, null)]
    [InlineData("2.3.0-rc.1", 2, 3, 0, "rc.1")]
    [InlineData("v2.3.0-alpha.1+build.42", 2, 3, 0, "alpha.1")]
    public void TryParse_ValidSemVer_Succeeds(string raw, int major, int minor, int patch, string? pre)
    {
        Assert.True(SemanticVersion.TryParse(raw, out var version));
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(pre, version.PreRelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2.3")]
    [InlineData("2.3.0.0")]
    [InlineData("01.2.3")]
    [InlineData("2.03.0")]
    [InlineData("2.3.0-rc.01")]
    [InlineData("2.3.0-")]
    [InlineData("2.3.0+")]
    [InlineData("2.3.0-alpha..1")]
    [InlineData("2.3.0-alpha_1")]
    public void TryParse_InvalidSemVer_ReturnsFalse(string? raw) =>
        Assert.False(SemanticVersion.TryParse(raw, out _));

    [Fact]
    public void CompareTo_FollowsSemVerPrecedenceAndHandlesHugeNumericIdentifiers()
    {
        var ordered = new[]
        {
            "0.0.5",
            "2.3.0-1",
            "2.3.0-2",
            "2.3.0-10",
            "2.3.0-99999999999999999999999999999",
            "2.3.0-alpha",
            "2.3.0-alpha.1",
            "2.3.0-alpha.beta",
            "2.3.0-beta",
            "2.3.0-rc.2",
            "2.3.0-rc.10",
            "2.3.0",
            "2.3.1",
            "2.4.0-alpha.1",
        };

        var parsed = ordered.Select(static s =>
        {
            Assert.True(SemanticVersion.TryParse(s, out var v));
            return v;
        }).ToArray();

        for (var i = 0; i < parsed.Length - 1; i++)
        {
            Assert.True(parsed[i] < parsed[i + 1], $"Expected {parsed[i]} < {parsed[i + 1]}");
            Assert.True(parsed[i + 1] > parsed[i], $"Expected {parsed[i + 1]} > {parsed[i]}");
        }

        Assert.True(SemanticVersion.TryParse("2.3.0+sha1", out var withBuildA));
        Assert.True(SemanticVersion.TryParse("2.3.0+sha2", out var withBuildB));
        Assert.Equal(0, withBuildA.CompareTo(withBuildB));
    }

    [Fact]
    public void TryParseAssemblyVersion_FallsBackToFourPartVersionsCleanly()
    {
        Assert.True(SemanticVersion.TryParseAssemblyVersion("2.3.0-rc.1+deadbeef", new Version(2, 3, 0, 0), out var fromInfo));
        Assert.Equal(new SemanticVersion(2, 3, 0, "rc.1"), fromInfo);

        Assert.True(SemanticVersion.TryParseAssemblyVersion("2.3.0.0+sha", null, out var fromFourPartInfo));
        Assert.Equal(new SemanticVersion(2, 3, 0), fromFourPartInfo);

        Assert.True(SemanticVersion.TryParseAssemblyVersion(null, new Version(0, 0, 5, 0), out var fromAssembly));
        Assert.Equal(new SemanticVersion(0, 0, 5), fromAssembly);

        Assert.False(SemanticVersion.TryParseAssemblyVersion(null, null, out _));
    }
}
