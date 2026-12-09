using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

public sealed partial class ToolPanelTabItem : ObservableObject
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required string Glyph { get; init; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial bool HasRunningActivity { get; set; }
}

public sealed partial class WorkbenchHostViewModel : ObservableObject,
    IRecipient<ShowBannerMessage>,
    IRecipient<OpenToolPanelMessage>,
    IRecipient<TriggerQuickCommandSlotMessage>,
    IRecipient<SaveToQuickCommandMessage>,
    IDisposable
{
    private readonly ISessionWorkspace _workspace;
    private readonly IToolPanelRegistry _panelRegistry;
    private readonly ITabShellCoordinator _tabShellCoordinator;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IQuickCommandStore _quickCommandStore;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly IMessenger _messenger;

    private bool _bannerCanRetry;
    private Guid? _bannerSwitchToTabId;

    private CancellationTokenSource? _shelfPersistDebounceCts;
    private Task _pendingShelfPersistTask = Task.CompletedTask;

    [ObservableProperty]
    public partial bool IsToolShelfOpen { get; set; }

    [ObservableProperty]
    public partial double ToolShelfWidth { get; set; }

    [ObservableProperty]
    public partial string? ActiveToolPanelId { get; set; }

    [ObservableProperty]
    public partial string ActiveToolPanelTitle { get; set; }

    [ObservableProperty]
    public partial UIElement? ActiveToolPanelView { get; set; }

    [ObservableProperty]
    public partial bool IsBannerOpen { get; set; }

    [ObservableProperty]
    public partial string BannerTitle { get; set; }

    [ObservableProperty]
    public partial string BannerMessage { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity BannerSeverity { get; set; }

    [ObservableProperty]
    public partial bool HasBannerAction { get; set; }

    [ObservableProperty]
    public partial string BannerActionLabel { get; set; }

    public WorkbenchHostViewModel(
        ISessionWorkspace workspace,
        IToolPanelRegistry panelRegistry,
        ITabShellCoordinator tabShellCoordinator,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IAppSettingsStore settingsStore,
        IQuickCommandStore quickCommandStore,
        ISettingsWindowService settingsWindowService,
        IMessenger messenger)
    {
        _workspace = workspace;
        _panelRegistry = panelRegistry;
        _tabShellCoordinator = tabShellCoordinator;
        _localization = localization;
        _dispatcher = dispatcher;
        _settingsStore = settingsStore;
        _quickCommandStore = quickCommandStore;
        _settingsWindowService = settingsWindowService;
        _messenger = messenger;

        BannerTitle = string.Empty;
        BannerMessage = string.Empty;
        BannerActionLabel = string.Empty;
        BannerSeverity = InfoBarSeverity.Error;
        ActiveToolPanelTitle = string.Empty;
        ToolShelfWidth = 320.0;

        ToolPanels = new ObservableCollection<ToolPanelTabItem>();
        RebuildToolPanelTabs();

        _workspace.Session.ErrorOccurred += OnSessionError;
        _workspace.Recorder.ErrorOccurred += OnRecorderError;
        _workspace.PeriodicSender.StatusChanged += OnPeriodicStatusChanged;
        _workspace.SequenceRunner.StatusChanged += OnQuickSequenceStatusChanged;
        _workspace.AutoReply.StatusChanged += OnAutoReplyStatusChanged;
        _workspace.InteractiveSequenceRunner.StatusChanged += OnInteractiveSequenceStatusChanged;
        _workspace.Forwarder.StatusChanged += OnForwarderStatusChanged;
        _workspace.Modbus.StatusChanged += OnModbusStatusChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        RefreshActivityBadges();

        _messenger.Register<ShowBannerMessage>(this);
        _messenger.Register<OpenToolPanelMessage>(this);
        _messenger.Register<TriggerQuickCommandSlotMessage>(this);
        _messenger.Register<SaveToQuickCommandMessage>(this);
    }

    public ObservableCollection<ToolPanelTabItem> ToolPanels { get; }

    public void ApplySavedLayout(AppSettings settings)
    {
        ToolShelfWidth = double.IsFinite(settings.ToolShelfWidth)
            ? Math.Clamp(settings.ToolShelfWidth, 240.0, 560.0)
            : 320.0;

        if (settings.IsToolShelfOpen)
        {
            var panelId = !string.IsNullOrWhiteSpace(settings.ActiveToolPanelId)
                ? settings.ActiveToolPanelId
                : (_panelRegistry.Panels.Count > 0 ? _panelRegistry.Panels[0].Id : null);
            if (!string.IsNullOrWhiteSpace(panelId))
            {
                OpenPanel(panelId);
            }
        }
        else
        {
            IsToolShelfOpen = false;
        }
    }

    public void CommitToolShelfWidth(double width)
    {
        var clamped = double.IsFinite(width) ? Math.Clamp(width, 240.0, 560.0) : 320.0;
        ToolShelfWidth = clamped;
        SchedulePersistShelfState(debounced: true);
    }

    public async Task CancelPendingShelfPersistenceAsync()
    {
        var cts = Interlocked.Exchange(ref _shelfPersistDebounceCts, null);
        if (cts is not null)
        {
            await cts.CancelAsync();
            cts.Dispose();
        }

        try
        {
            await _pendingShelfPersistTask;
        }
        catch (Exception ex) when (ex is OperationCanceledException or StorageException or ObjectDisposedException)
        {
            // Non-fatal; shutdown will write the authoritative settings snapshot next.
        }
    }

    [RelayCommand]
    public void ToggleToolShelf()
    {
        if (IsToolShelfOpen)
        {
            IsToolShelfOpen = false;
            UpdateActiveTabFlags();
            SchedulePersistShelfState(debounced: false);
            return;
        }

        var targetId = !string.IsNullOrWhiteSpace(ActiveToolPanelId)
            ? ActiveToolPanelId
            : (_panelRegistry.Panels.Count > 0 ? _panelRegistry.Panels[0].Id : null);
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            OpenPanel(targetId);
        }
    }

    [RelayCommand]
    public void SelectToolPanel(string? panelId)
    {
        if (string.IsNullOrWhiteSpace(panelId))
        {
            return;
        }

        if (IsToolShelfOpen && string.Equals(ActiveToolPanelId, panelId, StringComparison.OrdinalIgnoreCase))
        {
            IsToolShelfOpen = false;
            UpdateActiveTabFlags();
            SchedulePersistShelfState(debounced: false);
            return;
        }

        OpenPanel(panelId);
    }

    [RelayCommand]
    public void DismissBanner() => IsBannerOpen = false;

    [RelayCommand]
    public void ExecuteBannerAction()
    {
        IsBannerOpen = false;
        if (_bannerSwitchToTabId is { } targetTabId)
        {
            _tabShellCoordinator.ActivateTab(targetTabId);
            return;
        }

        if (_bannerCanRetry)
        {
            _messenger.Send(new ToggleConnectMessage());
        }
    }

    public void Receive(ShowBannerMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            BannerTitle = message.Title;
            BannerMessage = message.Message;
            BannerSeverity = message.Severity;
            _bannerSwitchToTabId = message.SwitchToTabId;
            _bannerCanRetry = message.AllowRetryConnect && message.SwitchToTabId is null;
            RefreshBannerActionState();
            IsBannerOpen = true;
        });

    public void Receive(OpenToolPanelMessage message) =>
        _dispatcher.Enqueue(() => OpenPanel(message.PanelId));

    [RelayCommand]
    public void OpenSettings() => _settingsWindowService.ShowOrActivate();

    [RelayCommand]
    public void CloseSettings() => _settingsWindowService.CloseIfOpen();

    public void ToggleSettings() => _settingsWindowService.Toggle();

    public void Receive(TriggerQuickCommandSlotMessage message) =>
        SendQuickCommandSlotAsync(message.Slot).Forget();

    public void Receive(SaveToQuickCommandMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            OpenPanel("quick-commands");
            _messenger.Send(new CreateQuickCommandFromDraftMessage(message.Draft));
        });

    private void OpenPanel(string panelId)
    {
        var panel = _panelRegistry.FindById(panelId)
            ?? (_panelRegistry.Panels.Count > 0 ? _panelRegistry.Panels[0] : null);
        if (panel is null)
        {
            return;
        }

        // Lazy view creation: panel views are only instantiated on first open.
        ActiveToolPanelView = _panelRegistry.GetOrCreateView(panel.Id);
        ActiveToolPanelId = panel.Id;
        ActiveToolPanelTitle = _localization.GetString(panel.TitleResourceKey);
        IsToolShelfOpen = true;
        UpdateActiveTabFlags();
        SchedulePersistShelfState(debounced: false);
    }

    private void UpdateActiveTabFlags()
    {
        for (var i = 0; i < ToolPanels.Count; i++)
        {
            var tab = ToolPanels[i];
            tab.IsActive = IsToolShelfOpen
                && string.Equals(tab.Id, ActiveToolPanelId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SchedulePersistShelfState(bool debounced)
    {
        var nextCts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _shelfPersistDebounceCts, nextCts);
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }

        var delayMs = debounced ? 250 : 0;
        var isOpen = IsToolShelfOpen;
        var panelId = ActiveToolPanelId;
        var width = ToolShelfWidth;
        _pendingShelfPersistTask = PersistShelfStateAsync(isOpen, panelId, width, delayMs, nextCts.Token);
    }

    private async Task PersistShelfStateAsync(
        bool isOpen,
        string? panelId,
        double width,
        int delayMs,
        CancellationToken ct)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct);
            }

            ct.ThrowIfCancellationRequested();

            var updated = _settingsStore.Current with
            {
                IsToolShelfOpen = isOpen,
                ActiveToolPanelId = panelId,
                ToolShelfWidth = width,
            };
            await _settingsStore.SaveAsync(updated, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or StorageException or ObjectDisposedException)
        {
            // Non-fatal UI layout preference save failure or superseded by a newer update / shutdown.
        }
    }

    private Task SendQuickCommandSlotAsync(int slot)
    {
        var command = _quickCommandStore.GetAll().FirstOrDefault(c => c.ShortcutSlot == slot);
        return command is null ? Task.CompletedTask : SendQuickCommandAsync(command);
    }

    private async Task SendQuickCommandAsync(QuickCommand command)
    {
        if (_workspace.IsManualTxBlocked)
        {
            Receive(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString(
                    _workspace.IsManualTxBlockedByMcp
                        ? "McpLock_ManualTx"
                        : "SequenceRunner_ManualTxBlockedNotice"),
                InfoBarSeverity.Warning));
            return;
        }

        if (_workspace.Session.State != SessionState.Connected)
        {
            Receive(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString("Error_NotConnected"),
                InfoBarSeverity.Warning));
            return;
        }

        try
        {
            await _workspace.Session.SendAsync(command.ToSendRequest());
        }
        catch (Exception ex) when (ex is Core.Transport.SerialTransportException or InvalidOperationException)
        {
            Receive(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ex.Message,
                InfoBarSeverity.Error));
        }
    }

    private void OnSessionError(object? sender, SessionErrorEventArgs e)
    {
        var portName = _workspace.Session.CurrentPort?.PortName ?? _workspace.SelectedPort?.PortName;
        var text = ErrorMessageMapper.FormatSerialError(_localization, e.Kind, portName, e.Detail);
        var allowRetry = e.Kind is SerialErrorKind.PortBusy or SerialErrorKind.AccessDenied or SerialErrorKind.PortNotFound;

        Receive(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            text,
            InfoBarSeverity.Error,
            allowRetry));
    }

    private void OnRecorderError(object? sender, FileRecorderErrorEventArgs e)
    {
        var text = ErrorMessageMapper.FormatStorageError(_localization, e.Kind, e.Detail, e.FilePath);
        Receive(new ShowBannerMessage(
            _localization.GetString("Banner_RecordingErrorTitle"),
            text,
            InfoBarSeverity.Error));
    }

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            RebuildToolPanelTabs();
            RefreshBannerActionState();
        });

    private void RefreshBannerActionState()
    {
        if (_bannerSwitchToTabId is not null)
        {
            BannerActionLabel = _localization.GetString("Banner_SwitchToTabButton");
            HasBannerAction = true;
        }
        else if (_bannerCanRetry)
        {
            BannerActionLabel = _localization.GetString("Banner_RetryButton.Content");
            HasBannerAction = true;
        }
        else
        {
            BannerActionLabel = string.Empty;
            HasBannerAction = false;
        }
    }

    private void RebuildToolPanelTabs()
    {
        ToolPanels.Clear();
        foreach (var panel in _panelRegistry.Panels)
        {
            ToolPanels.Add(new ToolPanelTabItem
            {
                Id = panel.Id,
                Title = _localization.GetString(panel.TitleResourceKey),
                Glyph = panel.Glyph,
                IsActive = IsToolShelfOpen && string.Equals(panel.Id, ActiveToolPanelId, StringComparison.OrdinalIgnoreCase),
            });
        }

        ActiveToolPanelTitle = ToolPanels
            .FirstOrDefault(tab => string.Equals(tab.Id, ActiveToolPanelId, StringComparison.OrdinalIgnoreCase))
            ?.Title
            ?? string.Empty;
        RefreshActivityBadges();
    }

    private void OnPeriodicStatusChanged(object? sender, PeriodicSendStatus status) =>
        _dispatcher.Enqueue(() => SetPanelActivity("periodic-send", status.IsRunning));

    private void OnQuickSequenceStatusChanged(object? sender, SequenceRunStatus status) =>
        _dispatcher.Enqueue(() => SetPanelActivity("quick-commands", status.IsRunning));

    private void OnAutoReplyStatusChanged(object? sender, AutoReplyStatus status) =>
        _dispatcher.Enqueue(() => SetPanelActivity("auto-reply", status.IsEnabled));

    private void OnInteractiveSequenceStatusChanged(object? sender, InteractiveSequenceStatus status) =>
        _dispatcher.Enqueue(() => SetPanelActivity("sequence-runner", status.Mode != SequenceRunMode.Idle));

    private void OnForwarderStatusChanged(object? sender, ForwardEngineStatus status) =>
        _dispatcher.Enqueue(() => SetPanelActivity("network-forward", status.IsRunning));

    private void OnModbusStatusChanged(object? sender, ModbusMasterStatus status) =>
        _dispatcher.Enqueue(() => SetPanelActivity("modbus", status.IsPolling));

    private void RefreshActivityBadges()
    {
        SetPanelActivity("periodic-send", _workspace.PeriodicSender.Status.IsRunning);
        SetPanelActivity("quick-commands", _workspace.SequenceRunner.Status.IsRunning);
        SetPanelActivity("auto-reply", _workspace.AutoReply.IsEnabled);
        SetPanelActivity("sequence-runner", _workspace.InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle);
        SetPanelActivity("network-forward", _workspace.Forwarder.IsRunning);
        SetPanelActivity("modbus", _workspace.Modbus.Status.IsPolling);
    }

    private void SetPanelActivity(string panelId, bool active)
    {
        for (var i = 0; i < ToolPanels.Count; i++)
        {
            if (string.Equals(ToolPanels[i].Id, panelId, StringComparison.OrdinalIgnoreCase))
            {
                ToolPanels[i].HasRunningActivity = active;
                return;
            }
        }
    }

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _shelfPersistDebounceCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        _workspace.Session.ErrorOccurred -= OnSessionError;
        _workspace.Recorder.ErrorOccurred -= OnRecorderError;
        _workspace.PeriodicSender.StatusChanged -= OnPeriodicStatusChanged;
        _workspace.SequenceRunner.StatusChanged -= OnQuickSequenceStatusChanged;
        _workspace.AutoReply.StatusChanged -= OnAutoReplyStatusChanged;
        _workspace.InteractiveSequenceRunner.StatusChanged -= OnInteractiveSequenceStatusChanged;
        _workspace.Forwarder.StatusChanged -= OnForwarderStatusChanged;
        _workspace.Modbus.StatusChanged -= OnModbusStatusChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _messenger.UnregisterAll(this);
    }
}
