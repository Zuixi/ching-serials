using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Storage;

public sealed class StoragePathsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));

    public StoragePathsTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void NonPortableMode_UsesLocalAppDataChingSerialsDirectory()
    {
        var appDir = Path.Combine(_tempRoot, "app");
        var localAppData = Path.Combine(_tempRoot, "localappdata");
        Directory.CreateDirectory(appDir);

        var paths = new StoragePaths(appDir, localAppData);

        Assert.False(paths.IsPortableMode);
        Assert.Equal(Path.Combine(localAppData, "ChingSerials"), paths.DataDirectory);
        Assert.Equal(Path.Combine(localAppData, "ChingSerials", "settings.json"), paths.SettingsFilePath);
        Assert.Equal(Path.Combine(localAppData, "ChingSerials", "device-profiles.json"), paths.DeviceProfilesFilePath);
        Assert.Equal(Path.Combine(localAppData, "ChingSerials", "quick-commands.json"), paths.QuickCommandsFilePath);
        Assert.Equal(Path.Combine(localAppData, "ChingSerials", "sequences.json"), paths.SequencesFilePath);
        Assert.Equal(Path.Combine(localAppData, "ChingSerials", "update-state.json"), paths.UpdateStateFilePath);
    }

    [Theory]
    [InlineData("portable.txt")]
    [InlineData("portable")]
    public void PortableMarkerPresent_UsesLocalDataSubdirectory(string markerFile)
    {
        var appDir = Path.Combine(_tempRoot, "app-" + markerFile);
        var localAppData = Path.Combine(_tempRoot, "localappdata");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, markerFile), string.Empty);

        var paths = new StoragePaths(appDir, localAppData);

        Assert.True(paths.IsPortableMode);
        Assert.Equal(Path.Combine(appDir, "data"), paths.DataDirectory);
        Assert.StartsWith(Path.Combine(appDir, "data"), paths.SettingsFilePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackagedStoreMode_ResolvesPhysicalLocalCachePathAndDisablesPortableMode()
    {
        var appDir = Path.Combine(_tempRoot, "winapps");
        var localAppData = Path.Combine(_tempRoot, "localappdata");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "portable.txt"), string.Empty);

        const string pfn = "Zuixi.ChingSerials_1234567890abc";
        var paths = new StoragePaths(appDir, localAppData, packageFamilyName: pfn);

        var expectedDataDir = Path.Combine(localAppData, "Packages", pfn, "LocalCache", "Local", "ChingSerials");
        Assert.False(paths.IsPortableMode);
        Assert.Equal(expectedDataDir, paths.DataDirectory);
        Assert.Equal(Path.Combine(expectedDataDir, "settings.json"), paths.SettingsFilePath);
        Assert.Equal(Path.Combine(expectedDataDir, "mcp.json"), paths.McpSettingsFilePath);

        var aliasPath = WindowsPackageIdentity.BuildUserAppExecutionAliasPath(
            WindowsPackageIdentity.McpExecutionAliasName,
            localAppData);
        Assert.Equal(
            Path.Combine(localAppData, "Microsoft", "WindowsApps", "ChingSerials.Mcp.exe"),
            aliasPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
