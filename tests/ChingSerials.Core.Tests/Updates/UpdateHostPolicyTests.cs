using ChingSerials.Core.Updates;
using Xunit;

namespace ChingSerials.Core.Tests.Updates;

public sealed class UpdateHostPolicyTests
{
    [Fact]
    public void ManifestUri_OnlyAllowsExactHttpsGitHubPagesPath()
    {
        Assert.True(UpdateHostPolicy.IsAllowedManifestUri(UpdateHostPolicy.ManifestUri));
        Assert.True(UpdateHostPolicy.IsAllowedManifestUri(new Uri("https://ZUIXI.github.io/ching-serials/updates/latest.json")));

        Assert.False(UpdateHostPolicy.IsAllowedManifestUri(new Uri("http://zuixi.github.io/ching-serials/updates/latest.json")));
        Assert.False(UpdateHostPolicy.IsAllowedManifestUri(new Uri("https://zuixi.github.io:8443/ching-serials/updates/latest.json")));
        Assert.False(UpdateHostPolicy.IsAllowedManifestUri(new Uri("https://user@zuixi.github.io/ching-serials/updates/latest.json")));
        Assert.False(UpdateHostPolicy.IsAllowedManifestUri(new Uri("https://zuixi.github.io/other/latest.json")));
        Assert.False(UpdateHostPolicy.IsAllowedManifestUri(new Uri("https://zuixi.github.io.evil.com/ching-serials/updates/latest.json")));
        Assert.False(UpdateHostPolicy.IsAllowedManifestUri(new Uri("https://127.0.0.1/ching-serials/updates/latest.json")));
    }

    [Fact]
    public void ArtifactUris_EnforceInitialPathAndRedirectAllowList()
    {
        Assert.True(UpdateHostPolicy.IsAllowedInitialArtifactUri(
            new Uri("https://github.com/Zuixi/ching-serials/releases/download/v2.3.0/ChingSerials-2.3.0-win-x64-setup.exe")));
        Assert.False(UpdateHostPolicy.IsAllowedInitialArtifactUri(
            new Uri("https://github.com/other/repo/releases/download/v2.3.0/setup.exe")));
        Assert.False(UpdateHostPolicy.IsAllowedInitialArtifactUri(
            new Uri("https://objects.githubusercontent.com/some/path")));

        Assert.True(UpdateHostPolicy.IsAllowedRedirectArtifactUri(new Uri("https://github.com/anything")));
        Assert.True(UpdateHostPolicy.IsAllowedRedirectArtifactUri(new Uri("https://objects.githubusercontent.com/blob/123")));
        Assert.True(UpdateHostPolicy.IsAllowedRedirectArtifactUri(new Uri("https://release-assets.githubusercontent.com/blob/123")));
        Assert.True(UpdateHostPolicy.IsAllowedRedirectArtifactUri(new Uri("https://github-releases.githubusercontent.com/blob/123")));

        Assert.False(UpdateHostPolicy.IsAllowedRedirectArtifactUri(new Uri("http://objects.githubusercontent.com/blob/123")));
        Assert.False(UpdateHostPolicy.IsAllowedRedirectArtifactUri(new Uri("https://github.com.evil.com/blob/123")));
        Assert.False(UpdateHostPolicy.IsAllowedRedirectArtifactUri(new Uri("https://185.199.108.153/blob/123")));
    }

    [Fact]
    public void ReleasePageUri_ComparesRepoPathCaseInsensitively()
    {
        Assert.True(UpdateHostPolicy.IsAllowedReleasePageUri(new Uri("https://github.com/zuixi/ching-serials/releases/tag/v2.3.0")));
        Assert.True(UpdateHostPolicy.IsAllowedReleasePageUri(UpdateHostPolicy.RepositoryPageUri));
        Assert.False(UpdateHostPolicy.IsAllowedReleasePageUri(new Uri("https://github.com/Zuixi/other-repo")));
        Assert.False(UpdateHostPolicy.IsAllowedReleasePageUri(new Uri("http://github.com/Zuixi/ching-serials/releases")));
    }

    [Theory]
    [InlineData("ChingSerials-2.3.0-win-x64-setup.exe", ".exe", true)]
    [InlineData("ChingSerials-2.3.0-win-x64-setup.EXE", ".exe", true)]
    [InlineData("ChingSerials-2.3.0-win-x64-portable.zip", ".zip", true)]
    [InlineData("CON.exe", ".exe", false)]
    [InlineData("nul.zip", ".zip", false)]
    [InlineData("COM1.foo.exe", ".exe", false)]
    [InlineData("..\\evil.exe", ".exe", false)]
    [InlineData("dir/evil.exe", ".exe", false)]
    [InlineData("evil:stream.exe", ".exe", false)]
    [InlineData("evil.exe ", ".exe", false)]
    [InlineData("evil.exe.", ".exe", false)]
    [InlineData("evil\u202Eexe.exe", ".exe", false)]
    [InlineData(".exe", ".exe", false)]
    public void IsSafeArtifactFileName_RejectsDangerousNames(string fileName, string ext, bool expected) =>
        Assert.Equal(expected, UpdateHostPolicy.IsSafeArtifactFileName(fileName, ext));

    [Theory]
    [InlineData("\"abc123\"", true)]
    [InlineData("W/\"abc123\"", true)]
    [InlineData("abc123", false)]
    [InlineData("W/abc", false)]
    [InlineData("\"with space\"", false)]
    [InlineData("\"bad\nnewline\"", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidETag_ValidatesRfc9110Grammar(string? etag, bool expected) =>
        Assert.Equal(expected, UpdateHostPolicy.IsValidETag(etag));
}
