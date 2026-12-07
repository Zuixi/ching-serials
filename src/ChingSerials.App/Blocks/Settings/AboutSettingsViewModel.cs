using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChingSerials.App.Services;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class AboutSettingsViewModel : ObservableObject, IDisposable
{
    private readonly IUpdateCoordinator _updateCoordinator;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action<Uri> _openExternalUri = OpenExternalUri;

    private bool _isSyncing;
    private bool _isAttached;

    [ObservableProperty]
    public partial string CurrentVersionBadgeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FlavorBadgeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusTitleText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusDetailText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LastCheckedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowLastChecked { get; set; }

    [ObservableProperty]
    public partial bool IsChecking { get; set; }

    [ObservableProperty]
    public partial bool IsProgressVisible { get; set; }

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; set; }

    [ObservableProperty]
    public partial double ProgressPercent { get; set; }

    [ObservableProperty]
    public partial string ProgressTelemetryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowCancelDownloadButton { get; set; }

    [ObservableProperty]
    public partial bool ShowPrimaryActionButton { get; set; }

    [ObservableProperty]
    public partial string PrimaryActionButtonText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsPrimaryActionEnabled { get; set; }

    [ObservableProperty]
    public partial bool ShowCheckButton { get; set; } = true;

    [ObservableProperty]
    public partial bool IsCheckButtonEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowSkipButton { get; set; }

    [ObservableProperty]
    public partial bool ShowOpenReleasesButton { get; set; }

    [ObservableProperty]
    public partial bool ShowReleaseNotes { get; set; }

    [ObservableProperty]
    public partial string ReleaseNotesHeadingText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReleaseNotesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowPortableReadyHint { get; set; }

    [ObservableProperty]
    public partial string PortableReadyHintText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowErrorAccent { get; set; }

    [ObservableProperty]
    public partial bool AutoCheckUpdates { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludePreReleases { get; set; }

    [ObservableProperty]
    public partial bool ShowUpdatePreferences { get; set; } = true;

    public AboutSettingsViewModel(
        IUpdateCoordinator updateCoordinator,
        IAppSettingsStore settingsStore,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(updateCoordinator);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(dispatcher);

        _updateCoordinator = updateCoordinator;
        _settingsStore = settingsStore;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;

        SyncFromSettings(_settingsStore.Current);
        ApplyState(_updateCoordinator.CurrentState);
    }

    public event EventHandler? SettingsSaved;

    public void OnViewOpened()
    {
        if (!_isAttached)
        {
            _isAttached = true;
            _updateCoordinator.StateChanged += OnUpdateStateChanged;
            _settingsStore.Changed += OnAppSettingsChanged;
            _localization.LanguageChanged += OnLanguageChanged;
        }

        SyncFromSettings(_settingsStore.Current);
        ApplyState(_updateCoordinator.CurrentState);
    }

    public void OnViewClosed()
    {
        if (!_isAttached)
        {
            return;
        }

        _isAttached = false;
        _updateCoordinator.StateChanged -= OnUpdateStateChanged;
        _settingsStore.Changed -= OnAppSettingsChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }

    [RelayCommand]
    public Task CheckForUpdatesAsync() =>
        _updateCoordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);

    [RelayCommand]
    public void CancelDownload() => _updateCoordinator.CancelDownload();

    [RelayCommand]
    public Task SkipAvailableVersionAsync() => _updateCoordinator.SkipAvailableVersionAsync();

    [RelayCommand]
    public void OpenReleasesPage() => _updateCoordinator.OpenReleasePageInBrowser();

    [RelayCommand]
    public void OpenRepository() => _openExternalUri(UpdateHostPolicy.RepositoryPageUri);

    [RelayCommand]
    public void OpenDocs() => _openExternalUri(UpdateHostPolicy.DocsPageUri);

    [RelayCommand]
    public void OpenIssues() => _openExternalUri(UpdateHostPolicy.IssuesPageUri);

    [RelayCommand]
    public void OpenPrivacyPolicy() => _openExternalUri(UpdateHostPolicy.PrivacyPolicyUri);

    public async Task ExecutePrimaryActionAsync(XamlRoot? dialogHostRoot)
    {
        var state = _updateCoordinator.CurrentState;
        if (state.Flavor == InstallationFlavor.Store)
        {
            _updateCoordinator.OpenStoreUpdatesPage();
            return;
        }

        if (state.Status == UpdateUiStatus.UpdateAvailable)
        {
            await _updateCoordinator.StartDownloadAsync();
            return;
        }

        if (state.Status != UpdateUiStatus.ReadyToApply)
        {
            return;
        }

        if (state.Flavor == InstallationFlavor.Portable)
        {
            _updateCoordinator.RevealDownloadedFile();
            return;
        }

        var outcome = await _updateCoordinator.ApplyDownloadedUpdateAsync(dialogHostRoot);
        if (outcome.Status == UpdateApplyStatus.BlockedBySiblingProcesses)
        {
            await ShowSiblingProcessesDialogAsync(outcome, dialogHostRoot);
        }
        else if (outcome.Status == UpdateApplyStatus.LaunchFailedOrCancelled)
        {
            await ShowLaunchFailedDialogAsync(outcome, dialogHostRoot);
        }
    }

    public void Dispose() => OnViewClosed();

    partial void OnAutoCheckUpdatesChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        PersistPreferenceAsync(s => s with { AutoCheckUpdates = value }, recheckAfterSave: false).Forget();
    }

    partial void OnIncludePreReleasesChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        PersistPreferenceAsync(s => s with { IncludePreReleases = value }, recheckAfterSave: true).Forget();
    }

    private async Task PersistPreferenceAsync(Func<AppSettings, AppSettings> updater, bool recheckAfterSave)
    {
        try
        {
            await _settingsStore.UpdateAsync(updater);
            SettingsSaved?.Invoke(this, EventArgs.Empty);

            if (recheckAfterSave && _isAttached)
            {
                await _updateCoordinator.CheckForUpdatesAsync(UpdateCheckTrigger.Manual);
            }
        }
        catch (StorageException ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed saving update preferences: {ex.Message}");
        }
    }

    private void OnUpdateStateChanged(object? sender, UpdateUiState state) =>
        _dispatcher.Enqueue(() => ApplyState(state));

    private void OnAppSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher.Enqueue(() => SyncFromSettings(settings));

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() => ApplyState(_updateCoordinator.CurrentState));

    private void SyncFromSettings(AppSettings settings)
    {
        _isSyncing = true;
        try
        {
            AutoCheckUpdates = settings.AutoCheckUpdates;
            IncludePreReleases = settings.IncludePreReleases;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void ApplyState(UpdateUiState state)
    {
        CurrentVersionBadgeText = $"v{state.CurrentVersion}";
        FlavorBadgeText = state.Flavor switch
        {
            InstallationFlavor.Store => _localization.GetString("About_FlavorStore"),
            InstallationFlavor.Installed => _localization.GetString("About_FlavorInstalled"),
            _ => _localization.GetString("About_FlavorPortable"),
        };

        var isStore = state.Flavor == InstallationFlavor.Store;
        ShowUpdatePreferences = !isStore;

        if (isStore)
        {
            LastCheckedText = string.Empty;
            ShowLastChecked = false;
            IsChecking = false;
            ShowErrorAccent = false;
            ShowCancelDownloadButton = false;
            IsProgressVisible = false;
            IsProgressIndeterminate = false;
            ProgressPercent = 0;
            ProgressTelemetryText = string.Empty;
            ShowPortableReadyHint = false;
            PortableReadyHintText = string.Empty;
            ShowReleaseNotes = false;
            ReleaseNotesHeadingText = string.Empty;
            ReleaseNotesText = string.Empty;

            StatusTitleText = _localization.GetString("About_StatusStoreManagedTitle");
            StatusDetailText = _localization.GetString("About_StatusStoreManagedDetail");
            ShowPrimaryActionButton = true;
            IsPrimaryActionEnabled = true;
            PrimaryActionButtonText = _localization.GetString("About_ActionOpenStore");
            ShowCheckButton = false;
            IsCheckButtonEnabled = false;
            ShowSkipButton = false;
            ShowOpenReleasesButton = true;
            return;
        }

        if (state.LastCheckedUtc is { } lastChecked)
        {
            var localText = lastChecked.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
            LastCheckedText = _localization.Format("About_LastCheckedFormat", localText);
            ShowLastChecked = true;
        }
        else
        {
            LastCheckedText = string.Empty;
            ShowLastChecked = false;
        }

        var release = state.AvailableRelease;
        var versionText = release?.Version.ToString() ?? string.Empty;

        IsChecking = state.Status == UpdateUiStatus.Checking;
        ShowErrorAccent = state.Status == UpdateUiStatus.Error;
        ShowCancelDownloadButton = state.Status == UpdateUiStatus.Downloading;
        IsProgressVisible = state.Status is UpdateUiStatus.Downloading or UpdateUiStatus.Verifying;

        if (state.Status == UpdateUiStatus.Downloading && state.DownloadProgress is { } prog)
        {
            IsProgressIndeterminate = prog.Stage == UpdateDownloadStage.Connecting || prog.Percent is null;
            ProgressPercent = prog.Percent ?? 0;
            ProgressTelemetryText = FormatProgressTelemetry(prog);
        }
        else if (state.Status == UpdateUiStatus.Verifying)
        {
            IsProgressIndeterminate = true;
            ProgressPercent = 100;
            ProgressTelemetryText = _localization.GetString("About_StatusVerifying");
        }
        else
        {
            IsProgressIndeterminate = false;
            ProgressPercent = 0;
            ProgressTelemetryText = string.Empty;
        }

        ShowPrimaryActionButton = state.Status is UpdateUiStatus.UpdateAvailable or UpdateUiStatus.ReadyToApply;
        IsPrimaryActionEnabled = ShowPrimaryActionButton && !state.IsApplying;
        ShowCheckButton = state.Status is UpdateUiStatus.Idle or UpdateUiStatus.UpToDate or UpdateUiStatus.Error or UpdateUiStatus.Checking;
        IsCheckButtonEnabled = !IsChecking && !state.IsApplying;
        ShowSkipButton = state.Status == UpdateUiStatus.UpdateAvailable && release is not null;
        ShowOpenReleasesButton = release is not null || state.Status == UpdateUiStatus.Error;

        ShowPortableReadyHint = state.Status == UpdateUiStatus.ReadyToApply
            && state.Flavor == InstallationFlavor.Portable
            && !string.IsNullOrWhiteSpace(state.DownloadedFilePath);
        PortableReadyHintText = ShowPortableReadyHint
            ? _localization.Format("About_PortableReadyHintFormat", state.DownloadedFilePath!)
            : string.Empty;

        if (release is not null && !string.IsNullOrWhiteSpace(release.ReleaseNotes))
        {
            ShowReleaseNotes = true;
            ReleaseNotesHeadingText = _localization.Format("About_ReleaseNotesHeadingFormat", versionText);
            ReleaseNotesText = CleanReleaseNotes(release.ReleaseNotes);
        }
        else
        {
            ShowReleaseNotes = false;
            ReleaseNotesHeadingText = string.Empty;
            ReleaseNotesText = string.Empty;
        }

        switch (state.Status)
        {
            case UpdateUiStatus.Checking:
                StatusTitleText = _localization.GetString("About_StatusChecking");
                StatusDetailText = _localization.GetString("About_StatusCheckingDetail");
                PrimaryActionButtonText = string.Empty;
                break;

            case UpdateUiStatus.UpToDate:
                StatusTitleText = _localization.GetString("About_StatusUpToDate");
                StatusDetailText = _localization.Format("About_StatusUpToDateDetailFormat", state.CurrentVersion.ToString());
                PrimaryActionButtonText = string.Empty;
                break;

            case UpdateUiStatus.UpdateAvailable:
                StatusTitleText = _localization.Format("About_StatusAvailableFormat", versionText);
                StatusDetailText = release?.IsPreRelease == true
                    ? _localization.GetString("About_StatusAvailablePreReleaseDetail")
                    : _localization.GetString("About_StatusAvailableDetail");
                PrimaryActionButtonText = state.Flavor == InstallationFlavor.Installed
                    ? _localization.GetString("About_ActionDownloadAndInstall")
                    : _localization.GetString("About_ActionDownloadPortable");
                break;

            case UpdateUiStatus.Downloading:
                StatusTitleText = _localization.Format("About_StatusDownloadingFormat", versionText);
                StatusDetailText = _localization.GetString("About_StatusDownloadingDetail");
                PrimaryActionButtonText = string.Empty;
                break;

            case UpdateUiStatus.Verifying:
                StatusTitleText = _localization.GetString("About_StatusVerifying");
                StatusDetailText = _localization.GetString("About_StatusVerifyingDetail");
                PrimaryActionButtonText = string.Empty;
                break;

            case UpdateUiStatus.ReadyToApply:
                StatusTitleText = state.Flavor == InstallationFlavor.Installed
                    ? _localization.Format("About_StatusReadyInstallFormat", versionText)
                    : _localization.Format("About_StatusReadyPortableFormat", versionText);
                StatusDetailText = state.Flavor == InstallationFlavor.Installed
                    ? _localization.GetString("About_StatusReadyInstallDetail")
                    : _localization.GetString("About_StatusReadyPortableDetail");
                PrimaryActionButtonText = state.Flavor == InstallationFlavor.Installed
                    ? _localization.GetString("About_ActionInstallAndRestart")
                    : _localization.GetString("About_ActionShowInFolder");
                break;

            case UpdateUiStatus.Error:
                StatusTitleText = _localization.GetString("About_StatusErrorTitle");
                StatusDetailText = MapErrorMessage(state.ErrorKind);
                PrimaryActionButtonText = string.Empty;
                break;

            default:
                StatusTitleText = _localization.GetString("About_StatusIdle");
                StatusDetailText = _localization.GetString("About_StatusIdleDetail");
                PrimaryActionButtonText = string.Empty;
                break;
        }
    }

    internal string MapErrorMessage(UpdateErrorKind errorKind) => errorKind switch
    {
        UpdateErrorKind.Network => _localization.GetString("About_ErrorNetwork"),
        UpdateErrorKind.Timeout => _localization.GetString("About_ErrorTimeout"),
        UpdateErrorKind.HttpError => _localization.GetString("About_ErrorHttp"),
        UpdateErrorKind.InvalidManifest => _localization.GetString("About_ErrorInvalidManifest"),
        UpdateErrorKind.UntrustedHost => _localization.GetString("About_ErrorUntrustedHost"),
        UpdateErrorKind.ArtifactUnavailable => _localization.GetString("About_ErrorArtifactUnavailable"),
        UpdateErrorKind.SizeLimitExceeded => _localization.GetString("About_ErrorSizeLimit"),
        UpdateErrorKind.HashMismatch => _localization.GetString("About_ErrorHashMismatch"),
        UpdateErrorKind.IoError => _localization.GetString("About_ErrorIo"),
        UpdateErrorKind.Cancelled => _localization.GetString("About_ErrorCancelled"),
        _ => _localization.GetString("About_ErrorGeneric"),
    };

    internal string FormatProgressTelemetry(UpdateDownloadProgress progress)
    {
        if (progress.Stage == UpdateDownloadStage.Connecting)
        {
            return _localization.GetString("About_ProgressConnecting");
        }

        var downloadedText = FormatBytes(progress.DownloadedBytes);
        var speedText = $"{FormatBytes((long)Math.Max(0, progress.BytesPerSecond))}/s";

        if (progress.TotalBytes is > 0 && progress.Percent is { } pct)
        {
            var roundedPct = (int)Math.Round(Math.Clamp(pct, 0, 100));
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{roundedPct}% · {downloadedText} / {FormatBytes(progress.TotalBytes.Value)} · {speedText}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{downloadedText} · {speedText}");
    }

    internal static string CleanReleaseNotes(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                sb.AppendLine(trimmed[4..].Trim());
            }
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                sb.AppendLine(trimmed[3..].Trim());
            }
            else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                sb.AppendLine(trimmed[2..].Trim());
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                sb.Append("• ").AppendLine(trimmed[2..].Trim());
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString().Trim();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MB");
        }

        if (bytes >= 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    private async Task ShowSiblingProcessesDialogAsync(UpdateApplyOutcome outcome, XamlRoot? dialogHostRoot)
    {
        var listLines = (outcome.BlockingSiblings ?? [])
            .Select(static p => $"• {p.ProcessName}.exe (PID {p.ProcessId})")
            .ToList();

        var body = _localization.Format("About_SiblingsDialogBodyFormat", string.Join(Environment.NewLine, listLines));
        if (outcome.UninspectableProcessCount > 0)
        {
            body += Environment.NewLine + Environment.NewLine
                + _localization.Format("About_SiblingsUninspectableFormat", outcome.UninspectableProcessCount);
        }

        var dialog = new ContentDialog
        {
            Title = _localization.GetString("About_SiblingsDialogTitle"),
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = _localization.GetString("Shortcuts_CloseButton"),
            DefaultButton = ContentDialogButton.Close,
        };
        await _dialogService.ShowContentDialogAsync(dialog, dialogHostRoot);
    }

    private async Task ShowLaunchFailedDialogAsync(UpdateApplyOutcome outcome, XamlRoot? dialogHostRoot)
    {
        var message = outcome.ErrorKind == UpdateErrorKind.Cancelled
            ? _localization.GetString("About_LaunchCancelledBody")
            : _localization.GetString("About_LaunchFailedBody");

        var dialog = new ContentDialog
        {
            Title = _localization.GetString("About_LaunchFailedTitle"),
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = _localization.GetString("Shortcuts_CloseButton"),
            DefaultButton = ContentDialogButton.Close,
        };
        await _dialogService.ShowContentDialogAsync(dialog, dialogHostRoot);
    }

    private static void OpenExternalUri(Uri uri)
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
            Trace.TraceWarning($"[ChingSerials.App] Failed opening URL '{uri}': {ex.Message}");
        }
    }
}
