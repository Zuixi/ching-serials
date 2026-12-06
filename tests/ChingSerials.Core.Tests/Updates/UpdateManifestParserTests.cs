using System.Text;
using ChingSerials.Core.Updates;
using Xunit;

namespace ChingSerials.Core.Tests.Updates;

public sealed class UpdateManifestParserTests
{
    [Fact]
    public void TryParse_ValidManifestWithBom_ParsesBothChannelsAndSelectsCorrectCandidate()
    {
        var bytes = UpdateTestFixtures.BuildManifestJson(
            stableVersion: "2.3.0",
            preReleaseVersion: "2.4.0-rc.1",
            includeBom: true);

        Assert.True(UpdateManifestParser.TryParse(bytes, 512L * 1024 * 1024, out var manifest, out var err));
        Assert.Null(err);
        Assert.NotNull(manifest);
        Assert.Equal(1, manifest.SchemaVersion);
        Assert.NotNull(manifest.Stable);
        Assert.NotNull(manifest.PreRelease);

        Assert.Equal(new SemanticVersion(2, 3, 0), manifest.SelectCandidate(includePreReleases: false)!.Version);
        Assert.Equal(new SemanticVersion(2, 4, 0, "rc.1"), manifest.SelectCandidate(includePreReleases: true)!.Version);
    }

    [Fact]
    public void TryParse_RejectsUnsupportedSchemaInvalidHashUntrustedUrlAndOversizedArtifact()
    {
        var badSchema = UpdateTestFixtures.BuildManifestJson(schemaVersion: 2);
        Assert.False(UpdateManifestParser.TryParse(badSchema, 10_000, out _, out _));

        var badHash = UpdateTestFixtures.BuildManifestJson(stableSha: "not-a-sha");
        Assert.False(UpdateManifestParser.TryParse(badHash, 10_000, out _, out _));

        var oversized = UpdateTestFixtures.BuildManifestJson(stableSize: 20_000);
        Assert.False(UpdateManifestParser.TryParse(oversized, 10_000, out _, out _));

        var untrustedHostJson = Encoding.UTF8.GetString(UpdateTestFixtures.BuildManifestJson())
            .Replace("https://github.com/Zuixi/ching-serials/releases/download/", "https://evil.example/download/", StringComparison.Ordinal);
        Assert.False(UpdateManifestParser.TryParse(Encoding.UTF8.GetBytes(untrustedHostJson), 10_000, out _, out _));

        var badFileNameJson = Encoding.UTF8.GetString(UpdateTestFixtures.BuildManifestJson())
            .Replace("ChingSerials-2.3.0-win-x64-setup.exe", "CON.exe", StringComparison.Ordinal);
        Assert.False(UpdateManifestParser.TryParse(Encoding.UTF8.GetBytes(badFileNameJson), 10_000, out _, out _));
    }

    [Fact]
    public void TryParse_ClampsVeryLongNotesOnUtf8Boundary()
    {
        var longNotes = new string('A', 20_000);
        var bytes = UpdateTestFixtures.BuildManifestJson(notes: longNotes);

        Assert.True(UpdateManifestParser.TryParse(bytes, 10_000, out var manifest, out _));
        Assert.NotNull(manifest?.Stable);
        Assert.True(Encoding.UTF8.GetByteCount(manifest.Stable.ReleaseNotes) <= UpdateManifestParser.MaxReleaseNotesUtf8Bytes);
        Assert.EndsWith("...", manifest.Stable.ReleaseNotes, StringComparison.Ordinal);
    }
}
