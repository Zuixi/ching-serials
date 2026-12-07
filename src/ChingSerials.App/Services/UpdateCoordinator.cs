using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Updates;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Services;

public enum UpdateUiStatus : byte
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    UpdateAvailable = 3,
    Downloading = 4,
    Verifying = 5,
    ReadyToApply = 6,
    Error = 7,
}

public enum UpdateApplyStatus : byte
{
    Launched = 0,
    CancelledByUser = 1,
    BlockedBySiblingProcesses = 2,
    VerificationFailed = 3,
    LaunchFailedOrCancelled = 4,
    AlreadyInProgress = 5,
}

public sealed record UpdateApplyOutcome(
    UpdateApplyStatus Status,
    IReadOnlyList<SiblingProcessInfo>? BlockingSiblings = null,
    int UninspectableProcessCount = 0,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null);

public interface IUpdateApplyHost
{
    Task<bool> ConfirmCloseForUpdateAsync(XamlRoot? dialogHostRoot);

    Task<bool> PrepareForInstallerLaunchAsync();

    Task CompleteUpdateExitAsync();
}

public sealed record UpdateUiState(
    UpdateUiStatus Status,
    SemanticVersion CurrentVersion,
    InstallationFlavor Flavor,
    UpdateReleaseInfo? AvailableRelease = null,
    UpdateDownloadProgress? DownloadProgress = null,
    string? DownloadedFilePath = null,
    DateTimeOffset? LastCheckedUtc = null,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null,
    bool IsBannerVisible = false,
    bool IsApplying = false)
{
    public bool HasActiveIndicator =>
        Status is UpdateUiStatus.UpdateAvailable
            or UpdateUiStatus.Downloading
            or UpdateUiStatus.Verifying
            or UpdateUiStatus.ReadyToApply;
}

public interface IUpdateCoordinator : IAsyncDisposable
{
    UpdateUiState CurrentState { get; }

    event EventHandler<UpdateUiState>? StateChanged;

    void ScheduleStartupCheckIfEligible(bool isMinimizedLaunch);

    Task CheckForUpdatesAsync(UpdateCheckTrigger trigger, CancellationToken ct = default);

    Task StartDownloadAsync();

    void CancelDownload();

    Task SkipAvailableVersionAsync();

    void DismissBannerForSession();

    Task<UpdateApplyOutcome> ApplyDownloadedUpdateAsync(XamlRoot? dialogHostRoot);

    void RevealDownloadedFile();

    void OpenReleasePageInBrowser();

    void OpenStoreUpdatesPage();
}

/// <summary>
/// Non-capturing <see cref="IProgress{T}"/> adapter invoking the callback synchronously on the
/// background thread so BCL <see cref="Progress{T}"/> never captures the WinUI
/// <see cref="SynchronizationContext"/> at Normal priority (Spec 14 invariant U1).
/// </summary>
internal sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
{
    private readonly Action<T> _handler = handler ?? throw new ArgumentNullException(nameof(handler));

    public void Report(T value) => _handler(value);
}

public sealed class UpdateCoordinator : IUpdateCoordinator
{
    private const int Win32ErrorCancelled = 1223;
    private const string InstallerSilentArgs = "/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE";

    private readonly IUpdateService _updateService;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IUpdateStateStore _stateStore;
    private readonly IStoragePaths _storagePaths;
    private readonly IInstallationFlavorDetector _flavorDetector;
    private readonly ISiblingProcessInspector _siblingInspector;
    private readonly IUpdateApplyHost _applyHost;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _startupDelay;
    private readonly Func<string, string, bool> _launchInstallerProcess;
    private readonly Action<Uri> _openBrowser;
    private readonly Action<string> _revealInExplorer;
    private readonly Func<string> _resolveInstalledCacheDirectory;
    private readonly Func<string> _resolvePortableDownloadDirectory;
    private readonly string _appBaseDirectory;
    private readonly string? _storeProductId;

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly SemaphoreSlim _applyGate = new(1, 1);

    private UpdateUiState _state;
    private UpdateManifest? _cachedManifest;
    private string? _cachedETag;
    private bool _bannerDismissedForSession;
    private bool _startupScheduled;
    private bool _flavorDetected;
    private CancellationTokenSource? _startupCts;
    private CancellationTokenSource? _downloadCts;
    private Task _startupTask = Task.CompletedTask;
    private Task _activeDownloadTask = Task.CompletedTask;
    private UpdateDownloadProgress? _pendingProgress;
    private int _progressDrainScheduled;
    private int _disposed;

    public UpdateCoordinator(
        IUpdateService updateService,
        IAppSettingsStore settingsStore,
        IUpdateStateStore stateStore,
        IStoragePaths storagePaths,
        IInstallationFlavorDetector flavorDetector,
        ISiblingProcessInspector siblingInspector,
        IUpdateApplyHost applyHost,
        IUiDispatcher dispatcher,
        TimeProvider timeProvider)
        : this(
            updateService,
            settingsStore,
            stateStore,
            storagePaths,
            flavorDetector,
            siblingInspector,
            applyHost,
            dispatcher,
            timeProvider,
            ResolveCurrentAppVersion(),
            AppContext.BaseDirectory,
            TimeSpan.FromSeconds(5),
            LaunchInstallerDefault,
            OpenBrowserDefault,
            RevealInExplorerDefault,
            static () => UpdatePathHelper.EnsurePrivateUpdateCacheDirectory(),
            () => UpdatePathHelper.ResolvePortableDownloadDirectory(storagePaths.DataDirectory),
            ResolveStoreProductId())
    {
    }

    internal UpdateCoordinator(
        IUpdateService updateService,
        IAppSettingsStore settingsStore,
        IUpdateStateStore stateStore,
        IStoragePaths storagePaths,
        IInstallationFlavorDetector flavorDetector,
        ISiblingProcessInspector siblingInspector,
        IUpdateApplyHost applyHost,
        IUiDispatcher dispatcher,
        TimeProvider timeProvider,
        SemanticVersion currentVersion,
        string appBaseDirectory,
        TimeSpan startupDelay,
        Func<string, string, bool> launchInstallerProcess,
        Action<Uri> openBrowser,
        Action<string> revealInExplorer,
        Func<string> resolveInstalledCacheDirectory,
        Func<string> resolvePortableDownloadDirectory,
        string? storeProductId = null)
    {
        ArgumentNullException.ThrowIfNull(updateService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(flavorDetector);
        ArgumentNullException.ThrowIfNull(siblingInspector);
        ArgumentNullException.ThrowIfNull(applyHost);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _updateService = updateService;
        _settingsStore = settingsStore;
        _stateStore = stateStore;
        _storagePaths = storagePaths;
        _flavorDetector = flavorDetector;
        _siblingInspector = siblingInspector;
        _applyHost = applyHost;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider;
        _appBaseDirectory = appBaseDirectory;
        _startupDelay = startupDelay;
        _launchInstallerProcess = launchInstallerProcess;
        _openBrowser = openBrowser;
        _revealInExplorer = revealInExplorer;
        _resolveInstalledCacheDirectory = resolveInstalledCacheDirectory;
        _resolvePortableDownloadDirectory = resolvePortableDownloadDirectory;
        _storeProductId = storeProductId;

        _state = new UpdateUiState(
            UpdateUiStatus.Idle,
            currentVersion,
            InstallationFlavor.Portable,
            LastCheckedUtc: stateStore.Current.LastUpdateCheckUtc);
    }

    public UpdateUiState CurrentState
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public event EventHandler<UpdateUiState>? StateChanged;

    public void ScheduleStartupCheckIfEligible(bool isMinimizedLaunch)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CancellationToken token;
        lock (_stateLock)
        {
            if (_startupScheduled)
            {
                return;
            }

            _startupScheduled = true;
            _startupCts = new CancellationTokenSource();
            token = _startupCts.Token;
        }

        _startupTask = RunStartupRoutineAsync(isMinimizedLaunch, token);
    }

    public async Task CheckForUpdatesAsync(UpdateCheckTrigger trigger, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await EnsureFlavorDetectedOffThreadAsync(ct).ConfigureAwait(false);

        if (CurrentState.Flavor == InstallationFlavor.Store)
        {
            // Microsoft Store manages MSIX package updates; never query or download external manifests.
            return;
        }

        if (!TryAcquireGate(_checkGate, out var acquiredCheck))
        {
            return;
        }

        if (!acquiredCheck)
        {
            // Single-flight: another check is already running.
            return;
        }

        try
        {
            var settings = _settingsStore.Current;
            var persistedState = _stateStore.Current;
            var current = CurrentState;

            if (trigger == UpdateCheckTrigger.Automatic && !settings.AutoCheckUpdates)
            {
                return;
            }

            // Do not disturb an active download or ready-to-apply state with a background automatic check.
            if (trigger == UpdateCheckTrigger.Automatic
                && current.Status is UpdateUiStatus.Downloading or UpdateUiStatus.Verifying or UpdateUiStatus.ReadyToApply)
            {
                return;
            }

            if (trigger == UpdateCheckTrigger.Manual)
            {
                PublishState(s => s with
                {
                    Status = UpdateUiStatus.Checking,
                    ErrorKind = UpdateErrorKind.None,
                    ErrorDetail = null,
                    LastCheckedUtc = persistedState.LastUpdateCheckUtc ?? s.LastCheckedUtc,
                });
            }

            UpdateManifest? inMemoryManifest;
            string? inMemoryETag;
            lock (_stateLock)
            {
                inMemoryManifest = _cachedManifest;
                inMemoryETag = _cachedETag;
            }

            var request = new UpdateCheckRequest(
                current.CurrentVersion,
                settings.IncludePreReleases,
                persistedState.SkippedUpdateVersion,
                trigger,
                persistedState.LastUpdateCheckUtc,
                settings.AutoCheckUpdates,
                inMemoryETag,
                inMemoryManifest);

            var result = await _updateService.CheckForUpdatesAsync(request, ct).ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // If user disabled automatic checks while the background check was in flight, discard result.
            if (trigger == UpdateCheckTrigger.Automatic && !_settingsStore.Current.AutoCheckUpdates)
            {
                return;
            }

            if (result.Status is UpdateCheckStatus.Disabled or UpdateCheckStatus.Throttled)
            {
                return;
            }

            if (result.Status == UpdateCheckStatus.Failed)
            {
                // U5: Failed/offline checks never overwrite LastUpdateCheckUtc and remain silent for Automatic.
                if (trigger == UpdateCheckTrigger.Manual)
                {
                    PublishState(s => s with
                    {
                        Status = UpdateUiStatus.Error,
                        ErrorKind = result.ErrorKind,
                        ErrorDetail = result.ErrorDetail,
                    });
                }

                return;
            }

            // Cache full manifest + ETag in memory only (never persisted to disk).
            lock (_stateLock)
            {
                if (result.Manifest is not null)
                {
                    _cachedManifest = result.Manifest;
                }

                if (!string.IsNullOrEmpty(result.ResponseETag))
                {
                    _cachedETag = result.ResponseETag;
                }
            }

            // Persist LastUpdateCheckUtc on every successful check (Automatic or Manual).
            var checkedUtc = _timeProvider.GetUtcNow();
            try
            {
                await _stateStore.UpdateAsync(st => st with { LastUpdateCheckUtc = checkedUtc }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StorageException or IOException or OperationCanceledException)
            {
                Trace.TraceWarning($"[ChingSerials.App] Failed persisting LastUpdateCheckUtc: {ex.Message}");
            }

            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.AvailableRelease is { } release)
            {
                var showBanner = false;
                lock (_stateLock)
                {
                    var isNewerThanPrevious = _state.AvailableRelease is null
                        || release.Version > _state.AvailableRelease.Version;
                    if (isNewerThanPrevious)
                    {
                        _bannerDismissedForSession = false;
                    }

                    showBanner = !_bannerDismissedForSession;
                }

                PublishState(s => s with
                {
                    Status = UpdateUiStatus.UpdateAvailable,
                    AvailableRelease = release,
                    DownloadProgress = null,
                    DownloadedFilePath = null,
                    LastCheckedUtc = checkedUtc,
                    ErrorKind = UpdateErrorKind.None,
                    ErrorDetail = null,
                    IsBannerVisible = showBanner,
                });
                return;
            }

            // UpToDate or Skipped (Automatic)
            PublishState(s => s with
            {
                Status = UpdateUiStatus.UpToDate,
                AvailableRelease = result.Status == UpdateCheckStatus.Skipped ? null : s.AvailableRelease,
                DownloadProgress = null,
                LastCheckedUtc = checkedUtc,
                ErrorKind = UpdateErrorKind.None,
                ErrorDetail = null,
                IsBannerVisible = false,
            });
        }
        finally
        {
            SafeReleaseGate(_checkGate);
        }
    }

    public Task StartDownloadAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        if (!TryAcquireGate(_downloadGate, out var acquired) || !acquired)
        {
            return Task.CompletedTask;
        }

        var task = RunDownloadWithGateHeldAsync();
        lock (_stateLock)
        {
            _activeDownloadTask = task;
        }

        return task;
    }

    private async Task RunDownloadWithGateHeldAsync()
    {
        CancellationTokenSource? downloadCts = null;
        try
        {
            await EnsureFlavorDetectedOffThreadAsync(CancellationToken.None).ConfigureAwait(false);

            var current = CurrentState;
            if (current.Flavor == InstallationFlavor.Store)
            {
                return;
            }

            var release = current.AvailableRelease;
            if (release is null)
            {
                return;
            }

            var artifact = current.Flavor == InstallationFlavor.Installed
                ? release.Installer
                : release.Portable;

            if (artifact is null)
            {
                PublishState(s => s with
                {
                    Status = UpdateUiStatus.Error,
                    ErrorKind = UpdateErrorKind.ArtifactUnavailable,
                    ErrorDetail = $"No {current.Flavor} artifact available for {release.Tag}.",
                });
                return;
            }

            string destinationDir;
            try
            {
                destinationDir = await Task.Run(() =>
                    current.Flavor == InstallationFlavor.Installed
                        ? _resolveInstalledCacheDirectory()
                        : _resolvePortableDownloadDirectory()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PublishState(s => s with
                {
                    Status = UpdateUiStatus.Error,
                    ErrorKind = UpdateErrorKind.IoError,
                    ErrorDetail = ex.Message,
                });
                return;
            }

            var destinationPath = Path.Combine(destinationDir, artifact.FileName);

            downloadCts = new CancellationTokenSource();
            lock (_stateLock)
            {
                _downloadCts = downloadCts;
            }

            PublishState(s => s with
            {
                Status = UpdateUiStatus.Downloading,
                DownloadProgress = new UpdateDownloadProgress(UpdateDownloadStage.Connecting, 0, artifact.SizeBytes, 0, null),
                DownloadedFilePath = null,
                ErrorKind = UpdateErrorKind.None,
                ErrorDetail = null,
            });

            // U1: non-capturing progress callback -> single-slot Interlocked + TryEnqueueLowPriority.
            var progress = new SynchronousProgress<UpdateDownloadProgress>(OnBackgroundProgress);
            var result = await _updateService.DownloadArtifactAsync(artifact, destinationPath, progress, downloadCts.Token)
                .ConfigureAwait(false);

            // Clear any queued intermediate progress so final state wins cleanly.
            Interlocked.Exchange(ref _pendingProgress, null);

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (result.Succeeded && !string.IsNullOrEmpty(result.LocalFilePath))
            {
                PublishState(s => s with
                {
                    Status = UpdateUiStatus.ReadyToApply,
                    DownloadedFilePath = result.LocalFilePath,
                    DownloadProgress = new UpdateDownloadProgress(
                        UpdateDownloadStage.Completed,
                        artifact.SizeBytes,
                        artifact.SizeBytes,
                        0,
                        100.0),
                    ErrorKind = UpdateErrorKind.None,
                    ErrorDetail = null,
                });
                return;
            }

            if (result.WasCancelled)
            {
                PublishState(s => s with
                {
                    Status = UpdateUiStatus.UpdateAvailable,
                    DownloadProgress = null,
                    ErrorKind = UpdateErrorKind.None,
                    ErrorDetail = null,
                });
                return;
            }

            PublishState(s => s with
            {
                Status = UpdateUiStatus.Error,
                DownloadProgress = null,
                ErrorKind = result.ErrorKind,
                ErrorDetail = result.ErrorDetail,
            });
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_downloadCts, downloadCts))
                {
                    _downloadCts = null;
                }
            }

            downloadCts?.Dispose();
            SafeReleaseGate(_downloadGate);
        }
    }

    public void CancelDownload()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _downloadCts;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already completed.
        }
    }

    public async Task SkipAvailableVersionAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var release = CurrentState.AvailableRelease;
        if (release is null)
        {
            return;
        }

        var versionString = release.Version.ToString();
        try
        {
            await _stateStore.UpdateAsync(st => st with { SkippedUpdateVersion = versionString }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StorageException or IOException)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed persisting SkippedUpdateVersion: {ex.Message}");
        }

        lock (_stateLock)
        {
            _bannerDismissedForSession = true;
        }

        PublishState(s => s with
        {
            Status = UpdateUiStatus.UpToDate,
            AvailableRelease = null,
            DownloadProgress = null,
            DownloadedFilePath = null,
            IsBannerVisible = false,
            ErrorKind = UpdateErrorKind.None,
            ErrorDetail = null,
        });
    }

    public void DismissBannerForSession()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_stateLock)
        {
            _bannerDismissedForSession = true;
        }

        PublishState(s => s with { IsBannerVisible = false });
    }

    public async Task<UpdateApplyOutcome> ApplyDownloadedUpdateAsync(XamlRoot? dialogHostRoot)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new UpdateApplyOutcome(UpdateApplyStatus.AlreadyInProgress);
        }

        if (!TryAcquireGate(_applyGate, out var acquiredApply) || !acquiredApply)
        {
            return new UpdateApplyOutcome(UpdateApplyStatus.AlreadyInProgress);
        }

        try
        {
            var current = CurrentState;
            if (current.Flavor != InstallationFlavor.Installed
                || current.Status != UpdateUiStatus.ReadyToApply
                || current.AvailableRelease?.Installer is not { } installer
                || string.IsNullOrWhiteSpace(current.DownloadedFilePath))
            {
                return new UpdateApplyOutcome(
                    UpdateApplyStatus.VerificationFailed,
                    ErrorKind: UpdateErrorKind.ArtifactUnavailable,
                    ErrorDetail: "No verified installer is ready to apply.");
            }

            PublishState(s => s with { IsApplying = true });

            // Step A: Re-verify SHA-256 strictly off the UI thread before closing anything (U1/U3).
            var verified = await _updateService.VerifyArtifactAsync(
                current.DownloadedFilePath,
                installer.Sha256,
                deleteOnMismatch: true).ConfigureAwait(false);

            if (!verified)
            {
                PublishState(s => s with
                {
                    Status = UpdateUiStatus.Error,
                    DownloadedFilePath = null,
                    ErrorKind = UpdateErrorKind.HashMismatch,
                    ErrorDetail = "Pre-launch SHA-256 verification failed.",
                    IsApplying = false,
                });
                return new UpdateApplyOutcome(
                    UpdateApplyStatus.VerificationFailed,
                    ErrorKind: UpdateErrorKind.HashMismatch,
                    ErrorDetail: "Pre-launch SHA-256 verification failed.");
            }

            // Step B: Confirm active work on the invoking window's XamlRoot (U6).
            var confirmed = await _applyHost.ConfirmCloseForUpdateAsync(dialogHostRoot).ConfigureAwait(false);
            if (!confirmed)
            {
                PublishState(s => s with { IsApplying = false });
                return new UpdateApplyOutcome(UpdateApplyStatus.CancelledByUser);
            }

            // Step C: Non-destructive sibling process pre-flight off the UI thread (U1/U6).
            var scan = await Task.Run(() =>
                _siblingInspector.FindRunningInDirectory(_appBaseDirectory, Environment.ProcessId))
                .ConfigureAwait(false);

            if (scan.RunningSiblings.Count > 0)
            {
                PublishState(s => s with { IsApplying = false });
                return new UpdateApplyOutcome(
                    UpdateApplyStatus.BlockedBySiblingProcesses,
                    BlockingSiblings: scan.RunningSiblings,
                    UninspectableProcessCount: scan.UninspectableProcessCount);
            }

            // Step D: Release hardware/MCP locks while staying alive, launch installer, and exit ONLY on launch success.
            await _applyHost.PrepareForInstallerLaunchAsync().ConfigureAwait(false);

            try
            {
                var launched = _launchInstallerProcess(current.DownloadedFilePath, InstallerSilentArgs);
                if (!launched)
                {
                    PublishState(s => s with { IsApplying = false });
                    return new UpdateApplyOutcome(
                        UpdateApplyStatus.LaunchFailedOrCancelled,
                        ErrorKind: UpdateErrorKind.IoError,
                        ErrorDetail: "Process.Start returned false for the installer.");
                }
            }
            catch (Win32Exception ex)
            {
                PublishState(s => s with { IsApplying = false });
                return new UpdateApplyOutcome(
                    UpdateApplyStatus.LaunchFailedOrCancelled,
                    ErrorKind: ex.NativeErrorCode == Win32ErrorCancelled ? UpdateErrorKind.Cancelled : UpdateErrorKind.IoError,
                    ErrorDetail: ex.Message);
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or InvalidOperationException)
            {
                PublishState(s => s with { IsApplying = false });
                return new UpdateApplyOutcome(
                    UpdateApplyStatus.LaunchFailedOrCancelled,
                    ErrorKind: UpdateErrorKind.IoError,
                    ErrorDetail: ex.Message);
            }

            await _applyHost.CompleteUpdateExitAsync().ConfigureAwait(false);
            return new UpdateApplyOutcome(UpdateApplyStatus.Launched);
        }
        finally
        {
            SafeReleaseGate(_applyGate);
        }
    }

    public void RevealDownloadedFile()
    {
        var path = CurrentState.DownloadedFilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        _revealInExplorer(path);
    }

    public void OpenReleasePageInBrowser()
    {
        var uri = CurrentState.AvailableRelease?.ReleasePageUri ?? UpdateHostPolicy.ReleasesPageUri;
        if (!UpdateHostPolicy.IsAllowedReleasePageUri(uri))
        {
            uri = UpdateHostPolicy.ReleasesPageUri;
        }

        _openBrowser(uri);
    }

    public void OpenStoreUpdatesPage()
    {
        var uri = UpdateHostPolicy.BuildStoreUpdatesUri(_storeProductId);
        _openBrowser(uri);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? startupCts;
        CancellationTokenSource? downloadCts;
        Task startupTask;
        Task downloadTask;
        lock (_stateLock)
        {
            startupCts = _startupCts;
            _startupCts = null;
            downloadCts = _downloadCts;
            _downloadCts = null;
            startupTask = _startupTask;
            downloadTask = _activeDownloadTask;
        }

        try
        {
            startupCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            downloadCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await Task.WhenAll(startupTask, downloadTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Bounded cleanup during shutdown; never leak cancellation/timeout faults.
        }

        startupCts?.Dispose();
        downloadCts?.Dispose();
        _checkGate.Dispose();
        _downloadGate.Dispose();
        _applyGate.Dispose();
    }

    private async Task RunStartupRoutineAsync(bool isMinimizedLaunch, CancellationToken ct)
    {
        try
        {
            await EnsureFlavorDetectedOffThreadAsync(ct).ConfigureAwait(false);

            if (CurrentState.Flavor == InstallationFlavor.Store)
            {
                return;
            }

            if (_startupDelay > TimeSpan.Zero)
            {
                await Task.Delay(_startupDelay, _timeProvider, ct).ConfigureAwait(false);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // U12: Stale cache cleanup runs asynchronously in background after startup.
            try
            {
                var current = CurrentState;
                if (current.Flavor == InstallationFlavor.Installed)
                {
                    var cacheDir = _resolveInstalledCacheDirectory();
                    await _updateService.CleanupStaleCacheAsync(
                        cacheDir,
                        current.CurrentVersion,
                        protectedFilePath: current.DownloadedFilePath,
                        ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                Trace.TraceWarning($"[ChingSerials.App] Background update cache cleanup skipped: {ex.Message}");
            }

            if (isMinimizedLaunch)
            {
                return;
            }

            await CheckForUpdatesAsync(UpdateCheckTrigger.Automatic, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown cancelled the startup delay/check cleanly.
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Background startup update check failed: {ex.Message}");
        }
    }

    private async Task EnsureFlavorDetectedOffThreadAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_flavorDetected)
            {
                return;
            }
        }

        var flavor = await Task.Run(
            () => _flavorDetector.Detect(_appBaseDirectory, _storagePaths.IsPortableMode),
            ct).ConfigureAwait(false);

        lock (_stateLock)
        {
            if (_flavorDetected)
            {
                return;
            }

            _flavorDetected = true;
            _state = _state with { Flavor = flavor };
        }

        PublishState(s => s with { Flavor = flavor });
    }

    private void OnBackgroundProgress(UpdateDownloadProgress progress)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _pendingProgress, progress);
        ScheduleProgressDrain();
    }

    private void ScheduleProgressDrain()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _progressDrainScheduled, 1, 0) != 0)
        {
            return;
        }

        if (!_dispatcher.TryEnqueueLowPriority(DrainPendingProgress))
        {
            // Queue is uninitialized or shutting down; reset slot so later calls are never wedged.
            Interlocked.Exchange(ref _progressDrainScheduled, 0);
        }
    }

    private void DrainPendingProgress()
    {
        var snapshot = Interlocked.Exchange(ref _pendingProgress, null);
        Interlocked.Exchange(ref _progressDrainScheduled, 0);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (snapshot is not null)
        {
            UpdateUiState? nextState = null;
            lock (_stateLock)
            {
                if (_state.Status is UpdateUiStatus.Downloading or UpdateUiStatus.Verifying)
                {
                    var nextStatus = snapshot.Stage == UpdateDownloadStage.Verifying
                        ? UpdateUiStatus.Verifying
                        : UpdateUiStatus.Downloading;
                    _state = _state with
                    {
                        Status = nextStatus,
                        DownloadProgress = snapshot,
                    };
                    nextState = _state;
                }
            }

            if (nextState is not null)
            {
                StateChanged?.Invoke(this, nextState);
            }
        }

        // Re-check for a snapshot that arrived right before clearing _progressDrainScheduled.
        if (Volatile.Read(ref _pendingProgress) is not null)
        {
            ScheduleProgressDrain();
        }
    }

    private void PublishState(Func<UpdateUiState, UpdateUiState> updater)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        UpdateUiState next;
        lock (_stateLock)
        {
            _state = updater(_state);
            next = _state;
        }

        _dispatcher.Enqueue(() =>
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                StateChanged?.Invoke(this, next);
            }
        });
    }

    private static bool TryAcquireGate(SemaphoreSlim gate, out bool acquired)
    {
        try
        {
            acquired = gate.Wait(0);
            return true;
        }
        catch (ObjectDisposedException)
        {
            acquired = false;
            return false;
        }
    }

    private static void SafeReleaseGate(SemaphoreSlim gate)
    {
        try
        {
            gate.Release();
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync raced on shutdown timeout.
        }
    }

    internal static SemanticVersion ResolveCurrentAppVersion()
    {
        var assembly = typeof(UpdateCoordinator).Assembly;
        var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var assemblyVersion = assembly.GetName().Version;
        return SemanticVersion.TryParseAssemblyVersion(infoVersion, assemblyVersion, out var parsed)
            ? parsed
            : new SemanticVersion(0, 0, 0);
    }

    internal static string? ResolveStoreProductId()
    {
        var assembly = typeof(UpdateCoordinator).Assembly;
        foreach (var attr in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attr.Key, "StoreProductId", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(attr.Value))
            {
                return attr.Value.Trim();
            }
        }

        return null;
    }

    private static bool LaunchInstallerDefault(string installerPath, string arguments)
    {
        using var readGuard = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var startInfo = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = arguments,
            UseShellExecute = true,
        };
        using var process = Process.Start(startInfo);
        return process is not null;
    }

    private static void OpenBrowserDefault(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed to open browser URL '{uri}': {ex.Message}");
        }
    }

    private static void RevealInExplorerDefault(string filePath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{filePath}\"",
                UseShellExecute = false,
            };
            Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed revealing '{filePath}' in Explorer: {ex.Message}");
        }
    }
}
