using System.Collections.Concurrent;
using System.ComponentModel;
using ChingSerials.App.Services;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Xunit;

namespace ChingSerials.App.Tests.Updates;

public sealed class UpdateCoordinatorTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsAppUpdateTests", Guid.NewGuid().ToString("N"));

    public UpdateCoordinatorTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task ProgressCoalescing_QueuesAtMostOneLowPriorityCallbackAndZeroNormalPriorityProgressPosts()
    {
        var dispatcher = new RecordingUiDispatcher { AutoDrainLowPriority = false };
        var fakeService = new FakeUpdateService
        {
            NextCheckResult = AvailableCheckResult("2.3.0"),
            DownloadBehavior = (artifact, dest, progress, _) =>
            {
                for (var i = 1; i <= 100; i++)
                {
                    progress?.Report(new UpdateDownloadProgress(
                        UpdateDownloadStage.Downloading,
                        i * 1000L,
                        100_000L,
                        500_000,
                        i));
                }

                // While low-priority queue is paused, all 100 reports must coalesce into 1 single low-priority callback!
                Assert.Equal(1, dispatcher.LowPriorityQueueCount);
                Assert.Equal(1, dispatcher.TotalLowPriorityEnqueues);

                // Drain that single low-priority callback -> receives the latest (100%) snapshot!
                dispatcher.DrainLowPriority();

                return Task.FromResult(new UpdateDownloadResult(true, false, dest, artifact.Sha256));
            },
        };

        await using var harness = CreateHarness(fakeService, dispatcher, InstallationFlavor.Installed);

        var observedPercents = new List<double>();
        harness.Coordinator.StateChanged += (_, st) =>
        {
            if (st.Status == UpdateUiStatus.Downloading && st.DownloadProgress?.Percent is { } pct)
            {
                observedPercents.Add(pct);
            }
        };

        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);
        var normalEnqueuesBeforeDownload = dispatcher.NormalPriorityEnqueues;

        await harness.Coordinator.StartDownloadAsync();

        // Only 2 normal-priority state transitions during download (Downloading start + ReadyToApply finish);
        // the 100 progress ticks NEVER used Normal priority!
        Assert.Equal(2, dispatcher.NormalPriorityEnqueues - normalEnqueuesBeforeDownload);
        Assert.Single(observedPercents);
        Assert.Equal(100.0, observedPercents[0]);
        Assert.Equal(UpdateUiStatus.ReadyToApply, harness.Coordinator.CurrentState.Status);
    }

    [Fact]
    public async Task ProgressCoalescing_ResetsScheduledFlagWhenLowPriorityEnqueueFails()
    {
        var dispatcher = new RecordingUiDispatcher { RejectLowPriority = true };
        var fakeService = new FakeUpdateService
        {
            NextCheckResult = AvailableCheckResult("2.3.0"),
            DownloadBehavior = (artifact, dest, progress, _) =>
            {
                // First burst rejected while queue is uninitialized/busy.
                progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Downloading, 10, 100, 10, 10));
                Assert.Equal(0, dispatcher.LowPriorityQueueCount);

                // Now queue accepts again -> scheduled flag MUST have been reset, so next report succeeds.
                dispatcher.RejectLowPriority = false;
                dispatcher.AutoDrainLowPriority = true;
                progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Downloading, 75, 100, 10, 75));

                return Task.FromResult(new UpdateDownloadResult(true, false, dest, artifact.Sha256));
            },
        };

        await using var harness = CreateHarness(fakeService, dispatcher, InstallationFlavor.Installed);
        double? lastProgressSeen = null;
        harness.Coordinator.StateChanged += (_, st) =>
        {
            if (st.Status == UpdateUiStatus.Downloading)
            {
                lastProgressSeen = st.DownloadProgress?.Percent;
            }
        };

        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);
        await harness.Coordinator.StartDownloadAsync();

        Assert.Equal(75.0, lastProgressSeen);
    }

    [Fact]
    public async Task StartupAndManualCheck_RespectMinimizedFlagFailureSilenceAndLastCheckedTimestamp()
    {
        var dispatcher = new RecordingUiDispatcher();
        var fakeService = new FakeUpdateService
        {
            NextCheckResult = new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                new SemanticVersion(2, 2, 0),
                ErrorKind: UpdateErrorKind.Network,
                ErrorDetail: "offline"),
        };

        // Minimized launch skips automatic check completely.
        await using (var minimizedHarness = CreateHarness(fakeService, dispatcher, InstallationFlavor.Portable))
        {
            minimizedHarness.Coordinator.ScheduleStartupCheckIfEligible(isMinimizedLaunch: true);
            await Task.Delay(50);
            Assert.Equal(0, fakeService.CheckCalls);
        }

        // Offline automatic check stays silent and does NOT write LastUpdateCheckUtc.
        await using var harness = CreateHarness(fakeService, dispatcher, InstallationFlavor.Portable);
        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Automatic);
        Assert.Equal(1, fakeService.CheckCalls);
        Assert.Equal(UpdateUiStatus.Idle, harness.Coordinator.CurrentState.Status);
        Assert.Null(harness.StateStore.Current.LastUpdateCheckUtc);

        // Successful manual check updates LastUpdateCheckUtc and surfaces update.
        fakeService.NextCheckResult = AvailableCheckResult("2.3.0");
        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);
        Assert.Equal(UpdateUiStatus.UpdateAvailable, harness.Coordinator.CurrentState.Status);
        Assert.NotNull(harness.StateStore.Current.LastUpdateCheckUtc);
    }

    [Fact]
    public async Task DismissBannerForSessionAndSkipVersion_BehaveDistinctlyAndSurviveSubscriberDetach()
    {
        var dispatcher = new RecordingUiDispatcher();
        var fakeService = new FakeUpdateService
        {
            NextCheckResult = AvailableCheckResult("2.3.0"),
            DownloadBehavior = (artifact, dest, _, _) =>
                Task.FromResult(new UpdateDownloadResult(true, false, dest, artifact.Sha256)),
        };

        await using var harness = CreateHarness(fakeService, dispatcher, InstallationFlavor.Portable);
        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);

        Assert.True(harness.Coordinator.CurrentState.IsBannerVisible);
        Assert.True(harness.Coordinator.CurrentState.HasActiveIndicator);

        // Session dismiss hides banner even after ReadyToApply, while keeping title-bar dot active.
        harness.Coordinator.DismissBannerForSession();
        Assert.False(harness.Coordinator.CurrentState.IsBannerVisible);
        Assert.True(harness.Coordinator.CurrentState.HasActiveIndicator);

        // Simulate SettingsWindow detaching/closing mid-download: download still finishes cleanly.
        EventHandler<UpdateUiState> tempHandler = (_, _) => { };
        harness.Coordinator.StateChanged += tempHandler;
        harness.Coordinator.StateChanged -= tempHandler;

        await harness.Coordinator.StartDownloadAsync();
        Assert.Equal(UpdateUiStatus.ReadyToApply, harness.Coordinator.CurrentState.Status);
        Assert.False(harness.Coordinator.CurrentState.IsBannerVisible);
        Assert.True(harness.Coordinator.CurrentState.HasActiveIndicator);

        // Skipping persists SkippedUpdateVersion and clears both banner and indicator.
        await harness.Coordinator.SkipAvailableVersionAsync();
        Assert.Equal("2.3.0", harness.StateStore.Current.SkippedUpdateVersion);
        Assert.False(harness.Coordinator.CurrentState.IsBannerVisible);
        Assert.False(harness.Coordinator.CurrentState.HasActiveIndicator);
    }

    [Fact]
    public async Task ApplyDownloadedUpdateAsync_EnforcesVerifyConfirmSiblingsUacCancelAndCleanLaunch()
    {
        var dispatcher = new RecordingUiDispatcher();
        var installerPath = Path.Combine(_tempRoot, "cache", "ChingSerials-2.3.0-win-x64-setup.exe");
        var fakeService = new FakeUpdateService
        {
            NextCheckResult = AvailableCheckResult("2.3.0"),
            DownloadBehavior = (artifact, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllText(dest, "fake-setup");
                return Task.FromResult(new UpdateDownloadResult(true, false, dest, artifact.Sha256));
            },
            VerifyResult = false,
        };

        var applyHost = new FakeUpdateApplyHost();
        var siblings = new FakeSiblingInspector();
        string? launchedPath = null;
        string? launchedArgs = null;
        Func<string, string, bool> launcher = (path, args) =>
        {
            launchedPath = path;
            launchedArgs = args;
            return true;
        };

        await using var harness = CreateHarness(
            fakeService,
            dispatcher,
            InstallationFlavor.Installed,
            applyHost,
            siblings,
            (p, a) => launcher(p, a));

        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);
        await harness.Coordinator.StartDownloadAsync();
        Assert.Equal(UpdateUiStatus.ReadyToApply, harness.Coordinator.CurrentState.Status);

        // 1. Failed off-thread re-verification -> VerificationFailed, no confirm/exit.
        var verifyFail = await harness.Coordinator.ApplyDownloadedUpdateAsync(dialogHostRoot: null);
        Assert.Equal(UpdateApplyStatus.VerificationFailed, verifyFail.Status);
        Assert.Equal(0, applyHost.ConfirmCalls);

        // Re-download cleanly and enable verify pass.
        fakeService.VerifyResult = true;
        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);
        await harness.Coordinator.StartDownloadAsync();

        // 2. User cancels close confirmation -> CancelledByUser, stays ReadyToApply.
        applyHost.ConfirmReturnValue = false;
        var cancelled = await harness.Coordinator.ApplyDownloadedUpdateAsync(dialogHostRoot: null);
        Assert.Equal(UpdateApplyStatus.CancelledByUser, cancelled.Status);
        Assert.Equal(UpdateUiStatus.ReadyToApply, harness.Coordinator.CurrentState.Status);
        Assert.Equal(0, applyHost.ExitCalls);

        // 3. Sibling processes running -> BlockedBySiblingProcesses, no force-kill, no exit.
        applyHost.ConfirmReturnValue = true;
        siblings.NextResult = new SiblingProcessScanResult(
            (SiblingProcessInfo[])[new SiblingProcessInfo(4242, "cserial", Path.Combine(_tempRoot, "cserial.exe"))],
            UninspectableProcessCount: 1);
        var blocked = await harness.Coordinator.ApplyDownloadedUpdateAsync(dialogHostRoot: null);
        Assert.Equal(UpdateApplyStatus.BlockedBySiblingProcesses, blocked.Status);
        Assert.Single(blocked.BlockingSiblings!);
        Assert.Equal(1, blocked.UninspectableProcessCount);
        Assert.Equal(0, applyHost.ExitCalls);

        // 4. UAC declined (Win32Exception 1223) -> LaunchFailedOrCancelled, app does NOT exit!
        siblings.NextResult = new SiblingProcessScanResult([]);
        launcher = (_, _) => throw new Win32Exception(1223, "The operation was canceled by the user.");
        var uacDeclined = await harness.Coordinator.ApplyDownloadedUpdateAsync(dialogHostRoot: null);
        Assert.Equal(UpdateApplyStatus.LaunchFailedOrCancelled, uacDeclined.Status);
        Assert.Equal(UpdateErrorKind.Cancelled, uacDeclined.ErrorKind);
        Assert.Equal(0, applyHost.ExitCalls);

        // 5. All clear -> launches with /SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE and calls CompleteUpdateExitAsync.
        launcher = (path, args) =>
        {
            launchedPath = path;
            launchedArgs = args;
            return true;
        };
        var launched = await harness.Coordinator.ApplyDownloadedUpdateAsync(dialogHostRoot: null);
        Assert.Equal(UpdateApplyStatus.Launched, launched.Status);
        Assert.Equal(installerPath, launchedPath);
        Assert.Equal("/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE", launchedArgs);
        Assert.Equal(1, applyHost.ExitCalls);
    }

    [Fact]
    public async Task DisposeAsync_CancelsInFlightDownloadAndSuppressesBroadcasts()
    {
        var dispatcher = new RecordingUiDispatcher();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeService = new FakeUpdateService
        {
            NextCheckResult = AvailableCheckResult("2.3.0"),
            DownloadBehavior = async (_, _, _, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    cancelledObserved.TrySetResult();
                    return new UpdateDownloadResult(false, true, null, null, UpdateErrorKind.Cancelled);
                }

                return new UpdateDownloadResult(false, false, null, null);
            },
        };

        var harness = CreateHarness(fakeService, dispatcher, InstallationFlavor.Installed);
        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);

        var postDisposeBroadcasts = 0;
        var disposed = false;
        harness.Coordinator.StateChanged += (_, _) =>
        {
            if (disposed)
            {
                postDisposeBroadcasts++;
            }
        };

        var downloadTask = harness.Coordinator.StartDownloadAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        disposed = true;
        await harness.DisposeAsync();
        await cancelledObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await downloadTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, postDisposeBroadcasts);
    }

    [Fact]
    public async Task StoreFlavor_SuppressesAllExternalUpdateChecksAndOpensMicrosoftStoreUri()
    {
        var dispatcher = new RecordingUiDispatcher();
        var fakeService = new FakeUpdateService
        {
            NextCheckResult = AvailableCheckResult("2.4.0"),
        };

        Uri? openedUri = null;
        await using var harness = CreateHarness(
            fakeService,
            dispatcher,
            InstallationFlavor.Store,
            openBrowser: uri => openedUri = uri,
            storeProductId: "9NBLGGH4NNS1");

        harness.Coordinator.ScheduleStartupCheckIfEligible(isMinimizedLaunch: false);
        await Task.Delay(50);
        await harness.Coordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);
        await harness.Coordinator.StartDownloadAsync();

        Assert.Equal(InstallationFlavor.Store, harness.Coordinator.CurrentState.Flavor);
        Assert.Equal(0, fakeService.CheckCalls);
        Assert.Equal(UpdateUiStatus.Idle, harness.Coordinator.CurrentState.Status);
        Assert.False(harness.Coordinator.CurrentState.IsBannerVisible);
        Assert.False(harness.Coordinator.CurrentState.HasActiveIndicator);

        harness.Coordinator.OpenStoreUpdatesPage();
        Assert.Equal(new Uri("ms-windows-store://pdp/?productid=9NBLGGH4NNS1"), openedUri);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private CoordinatorHarness CreateHarness(
        FakeUpdateService service,
        RecordingUiDispatcher dispatcher,
        InstallationFlavor flavor,
        FakeUpdateApplyHost? applyHost = null,
        FakeSiblingInspector? siblings = null,
        Func<string, string, bool>? launcher = null,
        Action<Uri>? openBrowser = null,
        string? storeProductId = null)
    {
        var paths = new StoragePaths(_tempRoot, _tempRoot);
        var jsonStore = new AtomicJsonStore();
        var settingsStore = new AppSettingsStore(paths, jsonStore);
        var stateStore = new UpdateStateStore(paths, jsonStore, TimeProvider.System);
        var host = applyHost ?? new FakeUpdateApplyHost();
        var siblingInspector = siblings ?? new FakeSiblingInspector();
        var cacheDir = Path.Combine(_tempRoot, "cache");
        var portableDir = Path.Combine(_tempRoot, "downloads");

        var coordinator = new UpdateCoordinator(
            service,
            settingsStore,
            stateStore,
            paths,
            new FakeFlavorDetector(flavor),
            siblingInspector,
            host,
            dispatcher,
            TimeProvider.System,
            new SemanticVersion(2, 2, 0),
            _tempRoot,
            TimeSpan.Zero,
            launcher ?? ((_, _) => true),
            openBrowser ?? (_ => { }),
            _ => { },
            () =>
            {
                Directory.CreateDirectory(cacheDir);
                return cacheDir;
            },
            () =>
            {
                Directory.CreateDirectory(portableDir);
                return portableDir;
            },
            storeProductId);

        return new CoordinatorHarness(coordinator, settingsStore, stateStore);
    }

    private static UpdateCheckResult AvailableCheckResult(string version)
    {
        Assert.True(SemanticVersion.TryParse(version, out var semVer));
        var sha = new string('a', 64);
        var release = new UpdateReleaseInfo(
            semVer,
            $"v{version}",
            DateTimeOffset.UtcNow,
            new Uri($"https://github.com/Zuixi/ching-serials/releases/tag/v{version}"),
            "## Changes\n- Fixed serial framing",
            semVer.IsPreRelease,
            new UpdateArtifact(
                $"ChingSerials-{version}-win-x64-setup.exe",
                new Uri($"https://github.com/Zuixi/ching-serials/releases/download/v{version}/ChingSerials-{version}-win-x64-setup.exe"),
                sha,
                100_000),
            new UpdateArtifact(
                $"ChingSerials-{version}-win-x64-portable.zip",
                new Uri($"https://github.com/Zuixi/ching-serials/releases/download/v{version}/ChingSerials-{version}-win-x64-portable.zip"),
                sha,
                100_000));
        var manifest = new UpdateManifest(1, DateTimeOffset.UtcNow, release, null);
        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, new SemanticVersion(2, 2, 0), release, manifest, "\"e1\"");
    }

    private sealed class CoordinatorHarness(
        UpdateCoordinator coordinator,
        AppSettingsStore settingsStore,
        UpdateStateStore stateStore) : IAsyncDisposable
    {
        public UpdateCoordinator Coordinator { get; } = coordinator;

        public AppSettingsStore SettingsStore { get; } = settingsStore;

        public UpdateStateStore StateStore { get; } = stateStore;

        public async ValueTask DisposeAsync()
        {
            await Coordinator.DisposeAsync();
            SettingsStore.Dispose();
            StateStore.Dispose();
        }
    }

    internal sealed class RecordingUiDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _lowQueue = new();
        private int _normalEnqueues;
        private int _totalLowEnqueues;

        public bool AutoDrainLowPriority { get; set; } = true;

        public bool RejectLowPriority { get; set; }

        public int NormalPriorityEnqueues => Volatile.Read(ref _normalEnqueues);

        public int TotalLowPriorityEnqueues => Volatile.Read(ref _totalLowEnqueues);

        public int LowPriorityQueueCount => _lowQueue.Count;

        public bool HasThreadAccess => true;

        public void Initialize(DispatcherQueue dispatcherQueue) { }

        public void Enqueue(Action action)
        {
            Interlocked.Increment(ref _normalEnqueues);
            action();
        }

        public bool TryEnqueueLowPriority(Action action)
        {
            if (RejectLowPriority)
            {
                return false;
            }

            Interlocked.Increment(ref _totalLowEnqueues);
            if (AutoDrainLowPriority)
            {
                action();
                return true;
            }

            _lowQueue.Enqueue(action);
            return true;
        }

        public void DrainLowPriority()
        {
            while (_lowQueue.TryDequeue(out var next))
            {
                next();
            }
        }

        public Task EnqueueAsync(Func<Task> action)
        {
            Interlocked.Increment(ref _normalEnqueues);
            return action();
        }
    }

    internal sealed class FakeUpdateService : IUpdateService
    {
        public int CheckCalls { get; private set; }

        public UpdateCheckResult NextCheckResult { get; set; } =
            new(UpdateCheckStatus.UpToDate, new SemanticVersion(2, 2, 0));

        public Func<UpdateArtifact, string, IProgress<UpdateDownloadProgress>?, CancellationToken, Task<UpdateDownloadResult>>? DownloadBehavior { get; set; }

        public bool VerifyResult { get; set; } = true;

        public Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateCheckRequest request, CancellationToken ct = default)
        {
            CheckCalls++;
            return Task.FromResult(NextCheckResult);
        }

        public Task<UpdateDownloadResult> DownloadArtifactAsync(
            UpdateArtifact artifact,
            string destinationFilePath,
            IProgress<UpdateDownloadProgress>? progress = null,
            CancellationToken ct = default) =>
            DownloadBehavior is not null
                ? DownloadBehavior(artifact, destinationFilePath, progress, ct)
                : Task.FromResult(new UpdateDownloadResult(true, false, destinationFilePath, artifact.Sha256));

        public Task<bool> VerifyArtifactAsync(
            string filePath,
            string expectedSha256,
            bool deleteOnMismatch = true,
            CancellationToken ct = default) =>
            Task.FromResult(VerifyResult);

        public Task CleanupStaleCacheAsync(
            string cacheDirectory,
            SemanticVersion currentVersion,
            string? protectedFilePath = null,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class FakeFlavorDetector(InstallationFlavor flavor) : IInstallationFlavorDetector
    {
        public InstallationFlavor Detect(string baseDirectory, bool isPortableMode) => flavor;
    }

    private sealed class FakeSiblingInspector : ISiblingProcessInspector
    {
        public SiblingProcessScanResult NextResult { get; set; } = new([]);

        public SiblingProcessScanResult FindRunningInDirectory(string baseDirectory, int currentProcessId) => NextResult;
    }

    private sealed class FakeUpdateApplyHost : IUpdateApplyHost
    {
        public bool ConfirmReturnValue { get; set; } = true;

        public int ConfirmCalls { get; private set; }

        public int PrepareCalls { get; private set; }

        public int ExitCalls { get; private set; }

        public Task<bool> ConfirmCloseForUpdateAsync(XamlRoot? dialogHostRoot)
        {
            ConfirmCalls++;
            return Task.FromResult(ConfirmReturnValue);
        }

        public Task<bool> PrepareForInstallerLaunchAsync()
        {
            PrepareCalls++;
            return Task.FromResult(true);
        }

        public Task CompleteUpdateExitAsync()
        {
            ExitCalls++;
            return Task.CompletedTask;
        }
    }
}
