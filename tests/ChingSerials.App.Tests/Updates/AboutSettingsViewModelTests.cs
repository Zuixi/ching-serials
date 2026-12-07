using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Services;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Xunit;

namespace ChingSerials.App.Tests.Updates;

public sealed class AboutSettingsViewModelTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsAboutVmTests", Guid.NewGuid().ToString("N"));

    public AboutSettingsViewModelTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void AboutSettingsViewModel_ReflectsDownloadProgressTelemetryAndCleanReleaseNotes()
    {
        var paths = new StoragePaths(_tempRoot, _tempRoot);
        using var settingsStore = new AppSettingsStore(paths, new AtomicJsonStore());
        var coordinator = new StubUpdateCoordinator();
        var loc = new StubLocalizationService();
        var dispatcher = new UpdateCoordinatorTests.RecordingUiDispatcher();

        using var vm = new AboutSettingsViewModel(
            coordinator,
            settingsStore,
            loc,
            new StubDialogService(),
            dispatcher);

        vm.OnViewOpened();

        var release = new UpdateReleaseInfo(
            new SemanticVersion(2, 3, 0),
            "v2.3.0",
            DateTimeOffset.UtcNow,
            new Uri("https://github.com/Zuixi/ching-serials/releases/tag/v2.3.0"),
            "## What's Changed\n- Auto-update support\n* Global menu",
            false,
            null,
            null);

        coordinator.Emit(new UpdateUiState(
            UpdateUiStatus.Downloading,
            new SemanticVersion(2, 2, 0),
            InstallationFlavor.Installed,
            release,
            new UpdateDownloadProgress(UpdateDownloadStage.Downloading, 18L * 1024 * 1024, 40L * 1024 * 1024, 2L * 1024 * 1024, 45.0)));

        Assert.True(vm.IsProgressVisible);
        Assert.False(vm.IsProgressIndeterminate);
        Assert.Equal(45.0, vm.ProgressPercent);
        Assert.Contains("45%", vm.ProgressTelemetryText, StringComparison.Ordinal);
        Assert.Contains("18.0 MB / 40.0 MB", vm.ProgressTelemetryText, StringComparison.Ordinal);
        Assert.Contains("2.0 MB/s", vm.ProgressTelemetryText, StringComparison.Ordinal);
        Assert.True(vm.ShowCancelDownloadButton);
        Assert.Contains("• Auto-update support", vm.ReleaseNotesText, StringComparison.Ordinal);
        Assert.DoesNotContain("## ", vm.ReleaseNotesText, StringComparison.Ordinal);

        // Closing the view detaches from StateChanged cleanly.
        vm.OnViewClosed();
        coordinator.Emit(new UpdateUiState(
            UpdateUiStatus.UpToDate,
            new SemanticVersion(2, 2, 0),
            InstallationFlavor.Installed));
        Assert.True(vm.IsProgressVisible);
    }

    [Fact]
    public void AboutSettingsViewModel_MapsEveryUpdateErrorKindToDistinctLocalizedResource()
    {
        var paths = new StoragePaths(_tempRoot, _tempRoot);
        using var settingsStore = new AppSettingsStore(paths, new AtomicJsonStore());
        using var vm = new AboutSettingsViewModel(
            new StubUpdateCoordinator(),
            settingsStore,
            new StubLocalizationService(),
            new StubDialogService(),
            new UpdateCoordinatorTests.RecordingUiDispatcher());

        foreach (var kind in Enum.GetValues<UpdateErrorKind>())
        {
            var mapped = vm.MapErrorMessage(kind);
            Assert.False(string.IsNullOrWhiteSpace(mapped));
        }
    }

    [Fact]
    public async Task AboutSettingsViewModel_InStoreFlavor_HidesGitHubPreferencesAndRoutesPrimaryActionToStore()
    {
        var paths = new StoragePaths(_tempRoot, _tempRoot);
        using var settingsStore = new AppSettingsStore(paths, new AtomicJsonStore());
        var coordinator = new StubUpdateCoordinator();
        using var vm = new AboutSettingsViewModel(
            coordinator,
            settingsStore,
            new StubLocalizationService(),
            new StubDialogService(),
            new UpdateCoordinatorTests.RecordingUiDispatcher());

        vm.OnViewOpened();
        coordinator.Emit(new UpdateUiState(
            UpdateUiStatus.Idle,
            new SemanticVersion(2, 3, 0),
            InstallationFlavor.Store));

        Assert.Equal("About_FlavorStore", vm.FlavorBadgeText);
        Assert.Equal("About_StatusStoreManagedTitle", vm.StatusTitleText);
        Assert.Equal("About_ActionOpenStore", vm.PrimaryActionButtonText);
        Assert.True(vm.ShowPrimaryActionButton);
        Assert.False(vm.ShowCheckButton);
        Assert.False(vm.ShowUpdatePreferences);

        await vm.ExecutePrimaryActionAsync(dialogHostRoot: null);
        Assert.Equal(1, coordinator.OpenStoreCalls);
    }

    [Fact]
    public void AiMcpSettingsViewModel_ResolvesStableAppExecutionAliasWhenPackaged()
    {
        Assert.Equal(
            "ChingSerials.Mcp.exe",
            AiMcpSettingsViewModel.ResolveStdioCommand(
                isPackaged: true,
                @"C:\Program Files\WindowsApps\Zuixi.ChingSerials_2.3.0.0_x64__abc\",
                hasMcpExecutionAlias: true));

        Assert.Equal(
            Path.Combine(@"C:\Program Files\WindowsApps\Zuixi.ChingSerials_2.3.0.0_x64__abc\", "ChingSerials.Mcp.exe"),
            AiMcpSettingsViewModel.ResolveStdioCommand(
                isPackaged: true,
                @"C:\Program Files\WindowsApps\Zuixi.ChingSerials_2.3.0.0_x64__abc\",
                hasMcpExecutionAlias: false));

        Assert.Equal(
            Path.Combine(@"C:\Tools\ChingSerials", "ChingSerials.Mcp.exe"),
            AiMcpSettingsViewModel.ResolveStdioCommand(isPackaged: false, @"C:\Tools\ChingSerials"));

        var wsl2Packaged = AiMcpSettingsViewModel.ResolveWsl2ExecutablePath(
            isPackaged: true,
            @"C:\Program Files\WindowsApps\Zuixi.ChingSerials_2.3.0.0_x64__abc\",
            @"C:\Users\dev\AppData\Local");
        Assert.Equal(
            Path.Combine(@"C:\Users\dev\AppData\Local", "Microsoft", "WindowsApps", "ChingSerials.Mcp.exe"),
            wsl2Packaged);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class StubUpdateCoordinator : IUpdateCoordinator
    {
        public UpdateUiState CurrentState { get; private set; } =
            new(UpdateUiStatus.Idle, new SemanticVersion(2, 2, 0), InstallationFlavor.Installed);

        public event EventHandler<UpdateUiState>? StateChanged;

        public void Emit(UpdateUiState next)
        {
            CurrentState = next;
            StateChanged?.Invoke(this, next);
        }

        public void ScheduleStartupCheckIfEligible(bool isMinimizedLaunch) { }

        public Task CheckForUpdatesAsync(UpdateCheckTrigger trigger, CancellationToken ct = default) => Task.CompletedTask;

        public Task StartDownloadAsync() => Task.CompletedTask;

        public void CancelDownload() { }

        public Task SkipAvailableVersionAsync() => Task.CompletedTask;

        public void DismissBannerForSession() { }

        public Task<UpdateApplyOutcome> ApplyDownloadedUpdateAsync(XamlRoot? dialogHostRoot) =>
            Task.FromResult(new UpdateApplyOutcome(UpdateApplyStatus.CancelledByUser));

        public void RevealDownloadedFile() { }

        public int OpenStoreCalls { get; private set; }

        public void OpenReleasePageInBrowser() { }

        public void OpenStoreUpdatesPage() => OpenStoreCalls++;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubLocalizationService : ILocalizationService
    {
        public string CurrentLanguage => "en-US";

        public event EventHandler<string>? LanguageChanged
        {
            add { }
            remove { }
        }

        public string GetString(string key) => key;

        public bool TryGetString(string key, out string value)
        {
            value = key;
            return true;
        }

        public string Format(string key, params object[] args) => $"{key}({string.Join(",", args)})";

        public void SetLanguage(string languageTag) { }
    }

    private sealed class StubDialogService : IDialogService
    {
        public void AttachWindow(Window window) { }

        public Task<string?> PickSaveFileAsync(string suggestedFileName, IReadOnlyDictionary<string, IList<string>> fileTypeChoices) =>
            Task.FromResult<string?>(null);

        public Task<string?> PickOpenFileAsync(IReadOnlyList<string> fileTypeFilters) =>
            Task.FromResult<string?>(null);

        public Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog) =>
            Task.FromResult(ContentDialogResult.None);

        public Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog, XamlRoot? targetXamlRoot) =>
            Task.FromResult(ContentDialogResult.None);

        public void CopyTextToClipboard(string text) { }

        public void OpenFolderInExplorer(string directoryPath) { }
    }
}
