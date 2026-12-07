using ChingSerials.Core.Storage;
using ChingSerials.Core.Updates;
using Xunit;

namespace ChingSerials.Core.Tests.Updates;

public sealed class UpdateStateAndEnvironmentTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsUpdateEnvTests", Guid.NewGuid().ToString("N"));

    public UpdateStateAndEnvironmentTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task UpdateStateStore_PersistsSanitizesFutureClockAndNeverFiresAppSettingsChanged()
    {
        var paths = new StoragePaths(_tempRoot, _tempRoot);
        var jsonStore = new AtomicJsonStore();
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeUpdateTimeProvider(now);

        using var settingsStore = new AppSettingsStore(paths, jsonStore);
        var appSettingsChangedCount = 0;
        settingsStore.Changed += (_, _) => appSettingsChangedCount++;

        using var stateStore = new UpdateStateStore(paths, jsonStore, clock);
        await stateStore.LoadAsync();
        Assert.Null(stateStore.Current.LastUpdateCheckUtc);
        Assert.Null(stateStore.Current.SkippedUpdateVersion);

        await stateStore.UpdateAsync(s => s with
        {
            LastUpdateCheckUtc = now,
            SkippedUpdateVersion = "v2.3.0+build",
        });

        Assert.Equal(now, stateStore.Current.LastUpdateCheckUtc);
        Assert.Equal("2.3.0", stateStore.Current.SkippedUpdateVersion);
        Assert.Equal(0, appSettingsChangedCount);

        // Future timestamp (> now + 1 day) is clamped to null on load/update.
        await stateStore.UpdateAsync(s => s with
        {
            LastUpdateCheckUtc = new DateTimeOffset(9999, 1, 1, 0, 0, 0, TimeSpan.Zero),
            SkippedUpdateVersion = "not-semver",
        });

        Assert.Null(stateStore.Current.LastUpdateCheckUtc);
        Assert.Null(stateStore.Current.SkippedUpdateVersion);
    }

    [Fact]
    public void InstallationFlavorDetector_CoversPortableRegistryMatchCopiedInstallAndUninstallerFallback()
    {
        var installDir = Path.Combine(_tempRoot, "Ching Serials");
        var copiedDir = Path.Combine(_tempRoot, "Ching Serials Copy");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(copiedDir);

        // Portable mode always wins.
        var matchingDetector = new InstallationFlavorDetector(
            () => [installDir + Path.DirectorySeparatorChar],
            _ => true);
        Assert.Equal(InstallationFlavor.Portable, matchingDetector.Detect(installDir, isPortableMode: true));

        // Exact registry match -> Installed.
        Assert.Equal(InstallationFlavor.Installed, matchingDetector.Detect(installDir, isPortableMode: false));

        // Copied install folder has unins000.exe, but registry points elsewhere -> Portable!
        Assert.Equal(InstallationFlavor.Portable, matchingDetector.Detect(copiedDir, isPortableMode: false));

        // No registry entry + unins*.exe present -> Installed fallback.
        var uninsFallbackDetector = new InstallationFlavorDetector(() => [], _ => true);
        Assert.Equal(InstallationFlavor.Installed, uninsFallbackDetector.Detect(installDir, isPortableMode: false));

        // Extracted ZIP without portable.txt, no registry entry, no unins*.exe -> Portable.
        var extractedZipDetector = new InstallationFlavorDetector(() => [], _ => false);
        Assert.Equal(InstallationFlavor.Portable, extractedZipDetector.Detect(copiedDir, isPortableMode: false));

        // MSIX / Microsoft Store package identity always wins over Portable or Inno registry entries.
        var storeDetector = new InstallationFlavorDetector(
            () => true,
            () => [installDir],
            _ => true);
        Assert.Equal(InstallationFlavor.Store, storeDetector.Detect(installDir, isPortableMode: false));
        Assert.Equal(InstallationFlavor.Store, storeDetector.Detect(installDir, isPortableMode: true));
    }

    [Fact]
    public void UpdateHostPolicy_BuildStoreUpdatesUri_HandlesValidProductIdAndFallback()
    {
        Assert.Equal(
            UpdateHostPolicy.StoreDownloadsAndUpdatesUri,
            UpdateHostPolicy.BuildStoreUpdatesUri(null));
        Assert.Equal(
            UpdateHostPolicy.StoreDownloadsAndUpdatesUri,
            UpdateHostPolicy.BuildStoreUpdatesUri("invalid/id?inject=1"));
        Assert.Equal(
            new Uri("ms-windows-store://pdp/?productid=9NBLGGH4NNS1"),
            UpdateHostPolicy.BuildStoreUpdatesUri("9NBLGGH4NNS1"));
    }

    [Fact]
    public void SiblingProcessInspector_EnforcesDirectoryBoundaryExcludesSelfAndTracksAccessDenied()
    {
        var installDir = Path.Combine(_tempRoot, "ChingSerials");
        var similarDir = Path.Combine(_tempRoot, "ChingSerials2");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(similarDir);

        var inspector = new SiblingProcessInspector(() =>
        [
            new SiblingProcessInspector.ProcessCandidate(100, "ChingSerials.App", Path.Combine(installDir, "ChingSerials.App.exe")),
            new SiblingProcessInspector.ProcessCandidate(200, "ChingSerials.Mcp", Path.Combine(installDir, "ChingSerials.Mcp.exe")),
            new SiblingProcessInspector.ProcessCandidate(300, "cserial", Path.Combine(similarDir, "cserial.exe")),
            new SiblingProcessInspector.ProcessCandidate(400, "ChingSerials.App", null, AccessDenied: true),
            new SiblingProcessInspector.ProcessCandidate(500, "cserial", null, AccessDenied: false),
        ]);

        var result = inspector.FindRunningInDirectory(installDir, currentProcessId: 100);

        Assert.Single(result.RunningSiblings);
        Assert.Equal(200, result.RunningSiblings[0].ProcessId);
        Assert.Equal("ChingSerials.Mcp", result.RunningSiblings[0].ProcessName);
        Assert.Equal(1, result.UninspectableProcessCount);
    }

    [Fact]
    public void UpdatePathHelper_DirectoryContainmentPreventsSiblingPrefixFalseMatch()
    {
        var dirA = Path.Combine(_tempRoot, "App");
        var dirB = Path.Combine(_tempRoot, "App2");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        Assert.True(UpdatePathHelper.IsFileUnderDirectory(Path.Combine(dirA, "cserial.exe"), dirA));
        Assert.False(UpdatePathHelper.IsFileUnderDirectory(Path.Combine(dirB, "cserial.exe"), dirA));
        Assert.True(UpdatePathHelper.IsUncPath(@"\\server\share\updates"));
        Assert.False(UpdatePathHelper.IsUncPath(dirA));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
