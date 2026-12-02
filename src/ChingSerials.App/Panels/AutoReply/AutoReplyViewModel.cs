using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.AutoReply;

public sealed partial class AutoReplyViewModel : ObservableObject, IDisposable
{
    private const int StatusThrottleMs = 80;

    private readonly ISessionWorkspace _workspace;
    private readonly IAutoReplyRuleStore _store;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly Lock _statusLock = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private AutoReplyStatus _latestStatus;
    private bool _lastDispatchedEnabled;
    private int _statusFlushScheduled;
    private bool _disposed;
    private CancellationTokenSource? _armCts;

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsArmed { get; set; }

    [ObservableProperty]
    public partial string ArmedBadgeText { get; set; }

    [ObservableProperty]
    public partial string SentCountText { get; set; }

    [ObservableProperty]
    public partial string SuppressedCountText { get; set; }

    [ObservableProperty]
    public partial string LastReplyText { get; set; }

    [ObservableProperty]
    public partial bool HasRules { get; set; }

    [ObservableProperty]
    public partial string ArmedHint { get; set; }

    [ObservableProperty]
    public partial bool IsDryRunOpen { get; set; }

    [ObservableProperty]
    public partial string DryRunInput { get; set; }

    [ObservableProperty]
    public partial PayloadFormat DryRunFormat { get; set; }

    [ObservableProperty]
    public partial string DryRunStatusText { get; set; }

    [ObservableProperty]
    public partial bool HasDryRunError { get; set; }

    public AutoReplyViewModel(
        ISessionWorkspace workspace,
        IAutoReplyRuleStore store,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        _workspace = workspace;
        _store = store;
        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _messenger = messenger;

        Rules = [];
        DryRunMatches = [];
        ArmedBadgeText = string.Empty;
        SentCountText = string.Empty;
        SuppressedCountText = string.Empty;
        LastReplyText = string.Empty;
        ArmedHint = string.Empty;
        DryRunInput = string.Empty;
        DryRunStatusText = string.Empty;
        DryRunFormat = PayloadFormat.Text;
        IsConnected = _workspace.Session.State == SessionState.Connected;

        _latestStatus = _workspace.AutoReply.Status;
        _lastDispatchedEnabled = _latestStatus.IsEnabled;

        _store.Changed += OnStoreChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.AutoReply.StatusChanged += OnEngineStatusChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        RebuildRules();
        UpdateStatus(_latestStatus);
    }

    public ObservableCollection<AutoReplyRuleListItem> Rules { get; }

    public ObservableCollection<AutoReplyDryRunMatchItem> DryRunMatches { get; }

    public bool IsDryRunText => DryRunFormat == PayloadFormat.Text;

    public bool IsDryRunHex => DryRunFormat == PayloadFormat.Hex;

    public bool IsDryRunMixed => DryRunFormat == PayloadFormat.Mixed;

    /// <summary>
    /// Master safety switch. Defaults OFF on every launch and is never persisted as ON.
    /// </summary>
    public bool IsEnabled
    {
        get => _workspace.AutoReply.IsEnabled;
        set
        {
            if (!value)
            {
                // Disarming is always synchronous and cancels any pending arm transition for safety.
                CancelPendingArm();
                if (_workspace.AutoReply.IsEnabled)
                {
                    _workspace.AutoReply.IsEnabled = false;
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(CanArm));
                return;
            }

            if (_workspace.AutoReply.IsEnabled)
            {
                return;
            }

            ArmAutoReplyAsync().Forget();
        }
    }

    /// <summary>
    /// Arming requires an active connection; turning OFF is always permitted for safety.
    /// </summary>
    public bool CanArm => IsConnected || IsEnabled;

    [RelayCommand]
    public Task AddRuleAsync() => ShowEditDialogAsync(existing: null);

    [RelayCommand]
    public Task EditRuleAsync(AutoReplyRuleListItem? item) =>
        item is null ? Task.CompletedTask : ShowEditDialogAsync(item.Rule);

    [RelayCommand]
    public async Task ToggleRuleEnabledAsync(AutoReplyRuleListItem? item)
    {
        if (item is null)
        {
            return;
        }

        await _store.UpsertAsync(item.Rule with { IsEnabled = !item.Rule.IsEnabled });
    }

    [RelayCommand]
    public async Task DuplicateRuleAsync(AutoReplyRuleListItem? item)
    {
        if (item is null)
        {
            return;
        }

        var baseName = string.IsNullOrWhiteSpace(item.Rule.Name) ? item.Rule.MatchPattern : item.Rule.Name;
        var suffix = _localization.GetString("AutoReply_CopySuffix");
        var duplicate = item.Rule with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"{baseName} {suffix}".Trim(),
        };

        await _store.UpsertAsync(duplicate);
    }

    [RelayCommand]
    public Task MoveRuleUpAsync(AutoReplyRuleListItem? item) => MoveRuleByOffsetAsync(item, -1);

    [RelayCommand]
    public Task MoveRuleDownAsync(AutoReplyRuleListItem? item) => MoveRuleByOffsetAsync(item, 1);

    [RelayCommand]
    public async Task DeleteRuleAsync(AutoReplyRuleListItem? item)
    {
        if (item is null)
        {
            return;
        }

        await _store.DeleteAsync(item.Rule.Id);
    }

    [RelayCommand]
    public void ResetCounters() => _workspace.AutoReply.ResetCounters();

    [RelayCommand]
    public void SetDryRunText() => DryRunFormat = PayloadFormat.Text;

    [RelayCommand]
    public void SetDryRunHex() => DryRunFormat = PayloadFormat.Hex;

    [RelayCommand]
    public void SetDryRunMixed() => DryRunFormat = PayloadFormat.Mixed;

    [RelayCommand]
    public async Task ImportRulesAsync()
    {
        var path = await _dialogService.PickOpenFileAsync((string[])[".json"]);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var count = await _store.ImportAsync(path, merge: true);
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_InfoTitle"),
                _localization.Format("AutoReply_ImportSuccessFormat", count),
                InfoBarSeverity.Success));
        }
        catch (StorageException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
    }

    [RelayCommand]
    public async Task ExportRulesAsync()
    {
        if (!HasRules)
        {
            return;
        }

        var choices = new Dictionary<string, IList<string>>(StringComparer.Ordinal)
        {
            [_localization.GetString("AutoReply_ExportFileTypeLabel")] = [".json"],
        };
        var path = await _dialogService.PickSaveFileAsync("auto-reply-rules", choices);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _store.ExportAsync(path);
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_InfoTitle"),
                _localization.Format("AutoReply_ExportSuccessFormat", Rules.Count),
                InfoBarSeverity.Success));
        }
        catch (StorageException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
    }

    partial void OnIsDryRunOpenChanged(bool value)
    {
        if (value)
        {
            EvaluateDryRun();
        }
    }

    partial void OnDryRunInputChanged(string value) => EvaluateDryRun();

    partial void OnDryRunFormatChanged(PayloadFormat value)
    {
        OnPropertyChanged(nameof(IsDryRunText));
        OnPropertyChanged(nameof(IsDryRunHex));
        OnPropertyChanged(nameof(IsDryRunMixed));
        EvaluateDryRun();
    }

    public async Task ReorderRulesAsync(IReadOnlyList<string> orderedIds)
    {
        if (orderedIds.Count == 0)
        {
            return;
        }

        await _store.ReorderAsync(orderedIds);
    }

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(CanArm));

    private async Task MoveRuleByOffsetAsync(AutoReplyRuleListItem? item, int offset)
    {
        if (item is null)
        {
            return;
        }

        var all = _store.GetAll();
        var ids = new List<string>(all.Count);
        var currentIndex = -1;

        for (var i = 0; i < all.Count; i++)
        {
            ids.Add(all[i].Id);
            if (all[i].Id.Equals(item.Rule.Id, StringComparison.OrdinalIgnoreCase))
            {
                currentIndex = i;
            }
        }

        var targetIndex = currentIndex + offset;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= ids.Count)
        {
            return;
        }

        (ids[currentIndex], ids[targetIndex]) = (ids[targetIndex], ids[currentIndex]);
        await _store.ReorderAsync(ids);
    }

    private async Task ShowEditDialogAsync(AutoReplyRule? existing)
    {
        var dialog = new AutoReplyRuleEditDialog(existing, _checksumRegistry, _localization);
        var result = await _dialogService.ShowContentDialogAsync(dialog);
        if (result != ContentDialogResult.Primary || dialog.Result is null)
        {
            return;
        }

        await _store.UpsertAsync(dialog.Result);
    }

    private void RebuildRules()
    {
        var all = _store.GetAll();
        Rules.Clear();

        for (var i = 0; i < all.Count; i++)
        {
            var rule = all[i];
            var modeLabel = LocalizedMatchMode(rule.MatchMode);
            var meta = BuildMetaSummary(rule);
            var tooltip = BuildTooltip(rule, modeLabel, meta);
            Rules.Add(new AutoReplyRuleListItem(
                rule,
                modeLabel,
                meta,
                tooltip,
                canMoveUp: i > 0,
                canMoveDown: i < all.Count - 1));
        }

        HasRules = Rules.Count > 0;
        if (IsDryRunOpen)
        {
            EvaluateDryRun();
        }
    }

    private void UpdateStatus(AutoReplyStatus status)
    {
        IsArmed = status.IsEnabled;
        ArmedBadgeText = status.IsEnabled
            ? _localization.GetString("AutoReply_ArmedBadge")
            : _localization.GetString("AutoReply_DisarmedBadge");
        SentCountText = _localization.Format("AutoReply_SentCountFormat", status.RepliesSent);
        SuppressedCountText = _localization.Format("AutoReply_SuppressedCountFormat", status.SuppressedReplies);
        LastReplyText = status.LastRuleName is null
            ? string.Empty
            : _localization.Format("AutoReply_LastReplyFormat", status.LastRuleName);
        ArmedHint = status.IsEnabled
            ? _localization.GetString("AutoReply_ArmedHint")
            : _localization.GetString("AutoReply_DisarmedHint");

        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(CanArm));
    }

    private void OnStoreChanged(object? sender, EventArgs e) => _dispatcher.Enqueue(RebuildRules);

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() => IsConnected = e.NewState == SessionState.Connected);

    private void OnEngineStatusChanged(object? sender, AutoReplyStatus status)
    {
        bool immediate;
        lock (_statusLock)
        {
            if (_disposed)
            {
                return;
            }

            _latestStatus = status;
            immediate = status.IsEnabled != _lastDispatchedEnabled;
            if (immediate)
            {
                _lastDispatchedEnabled = status.IsEnabled;
            }
        }

        if (immediate)
        {
            _dispatcher.Enqueue(FlushLatestStatus);
            return;
        }

        // Coalesce high-frequency counter bursts (~12 Hz max) so 921600 floods never saturate DispatcherQueue.
        if (Interlocked.CompareExchange(ref _statusFlushScheduled, 1, 0) == 0)
        {
            ScheduleStatusFlushAsync().Forget();
        }
    }

    private async Task ScheduleStatusFlushAsync()
    {
        try
        {
            await Task.Delay(StatusThrottleMs, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            Interlocked.Exchange(ref _statusFlushScheduled, 0);
        }

        if (!_disposed)
        {
            _dispatcher.Enqueue(FlushLatestStatus);
        }
    }

    private void FlushLatestStatus()
    {
        AutoReplyStatus snapshot;
        lock (_statusLock)
        {
            if (_disposed)
            {
                return;
            }

            snapshot = _latestStatus;
            _lastDispatchedEnabled = snapshot.IsEnabled;
        }

        UpdateStatus(snapshot);
    }

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            RebuildRules();
            UpdateStatus(_workspace.AutoReply.Status);
        });

    public void Dispose()
    {
        lock (_statusLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _store.Changed -= OnStoreChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.AutoReply.StatusChanged -= OnEngineStatusChanged;
        _localization.LanguageChanged -= OnLanguageChanged;

        CancelPendingArm();

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        _disposeCts.Dispose();
    }

    private async Task ArmAutoReplyAsync()
    {
        CancelPendingArm();

        CancellationTokenSource armCts;
        lock (_statusLock)
        {
            if (_disposed)
            {
                return;
            }

            armCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _armCts = armCts;
        }

        try
        {
            await _workspace.SetAutoReplyEnabledAsync(true, armCts.Token);
        }
        catch (OperationCanceledException)
        {
            // User toggled OFF or the panel/workspace is tearing down before arming completed.
        }
        finally
        {
            lock (_statusLock)
            {
                if (ReferenceEquals(_armCts, armCts))
                {
                    _armCts = null;
                }
            }

            armCts.Dispose();
        }

        if (!_disposed)
        {
            _dispatcher.Enqueue(() =>
            {
                OnPropertyChanged(nameof(IsEnabled));
                OnPropertyChanged(nameof(CanArm));
            });
        }
    }

    private void CancelPendingArm()
    {
        CancellationTokenSource? pending;
        lock (_statusLock)
        {
            pending = _armCts;
            _armCts = null;
        }

        if (pending is null)
        {
            return;
        }

        try
        {
            pending.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by the completing task.
        }
    }
}
