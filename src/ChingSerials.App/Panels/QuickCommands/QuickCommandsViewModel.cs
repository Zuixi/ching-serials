using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed partial class QuickCommandsViewModel : ObservableObject,
    IRecipient<CreateQuickCommandFromDraftMessage>,
    IDisposable
{
    private static readonly string[] _importFileTypes = [".json", ".ini"];

    private readonly ISessionWorkspace _workspace;
    private readonly IQuickCommandStore _store;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly McpOperationCoordinator _mcpOperationCoordinator;

    private readonly Dictionary<string, QuickCommandListItem> _visibleById = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressFilterRebuild;
    private string? _lastSelectedGroupId;
    private string? _activeSequenceCommandId;
    private QuickCommandListItem? _executingItem;

    [ObservableProperty]
    public partial GroupFilterItem? SelectedGroupFilter { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial PayloadFormat? ActiveFormatFilter { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsSequenceRunning { get; set; }

    [ObservableProperty]
    public partial double SequenceDelayMs { get; set; }

    [ObservableProperty]
    public partial string SequenceButtonLabel { get; set; }

    /// <summary>True while the interactive sequence runner owns the port; manual TX is locked.</summary>
    [ObservableProperty]
    public partial bool IsManualTxBlocked { get; set; }

    /// <summary>True when the lockout comes from an MCP operation (shows the Stop AI operation notice).</summary>
    [ObservableProperty]
    public partial bool IsManualTxBlockedByMcp { get; set; }

    [ObservableProperty]
    public partial string McpLockText { get; set; }

    public QuickCommandsViewModel(
        ISessionWorkspace workspace,
        IQuickCommandStore store,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher,
        IMessenger messenger,
        McpOperationCoordinator mcpOperationCoordinator)
    {
        _workspace = workspace;
        _store = store;
        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _messenger = messenger;
        _mcpOperationCoordinator = mcpOperationCoordinator;

        GroupFilters = new ObservableCollection<GroupFilterItem>();
        FilteredCommands = new ObservableCollection<QuickCommandListItem>();

        _suppressFilterRebuild = true;
        try
        {
            SearchText = string.Empty;
            ActiveFormatFilter = null;
            IsConnected = _workspace.Session.State == SessionState.Connected;
            IsManualTxBlocked = _workspace.IsManualTxBlocked;
            IsManualTxBlockedByMcp = _workspace.IsManualTxBlockedByMcp;
            McpLockText = _localization.GetString("McpLock_ManualTx");
            SequenceDelayMs = QuickCommandStore.DefaultGroupDelayMs;
            SequenceButtonLabel = string.Empty;
        }
        finally
        {
            _suppressFilterRebuild = false;
        }

        _store.Changed += OnStoreChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.SequenceRunner.StatusChanged += OnSequenceStatusChanged;
        _workspace.ManualTxBlockedChanged += OnManualTxBlockedChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        _messenger.Register<CreateQuickCommandFromDraftMessage>(this);

        RebuildView();
        UpdateSequenceStatus(_workspace.SequenceRunner.Status);
    }

    public event EventHandler<QuickCommandListItem>? ActiveExecutingItemChanged;

    public ObservableCollection<GroupFilterItem> GroupFilters { get; }

    public ObservableCollection<QuickCommandListItem> FilteredCommands { get; }

    public IReadOnlyList<QuickCommandGroup> AvailableGroups => _store.GetGroups();

    public ILocalizationService Localization => _localization;

    public bool IsFilterAll => ActiveFormatFilter is null;

    public bool IsFilterText => ActiveFormatFilter == PayloadFormat.Text;

    public bool IsFilterHex => ActiveFormatFilter == PayloadFormat.Hex;

    public bool IsFilterMixed => ActiveFormatFilter == PayloadFormat.Mixed;

    public bool HasActiveFilters => !string.IsNullOrWhiteSpace(SearchText) || ActiveFormatFilter is not null;

    public bool IsEmpty => FilteredCommands.Count == 0;

    public bool CanExportCurrentGroup => SelectedGroupFilter is { IsAllGroups: false };

    public bool CanReorderItems =>
        SelectedGroupFilter is { IsAllGroups: false }
        && !HasActiveFilters
        && !IsSequenceRunning
        && !IsManualTxBlocked;

    public bool ShowSequenceBar =>
        IsSequenceRunning
        || (SelectedGroupFilter is { IsAllGroups: false } && FilteredCommands.Count > 0);

    public bool CanToggleSequence =>
        IsSequenceRunning || (!IsManualTxBlocked && IsConnected && FilteredCommands.Count > 0);

    public void Receive(CreateQuickCommandFromDraftMessage message) =>
        _dispatcher.Enqueue(() => ShowEditDialogAsync(existing: null, prefillDraft: message.Draft).Forget());

    [RelayCommand]
    public void StopAiOperation() =>
        _mcpOperationCoordinator.CancelTabOperation(_workspace.TabId, "user_stop");

    partial void OnSelectedGroupFilterChanged(GroupFilterItem? value)
    {
        var nextGroupId = value?.GroupId;
        if (!string.Equals(nextGroupId, _lastSelectedGroupId, StringComparison.OrdinalIgnoreCase))
        {
            _lastSelectedGroupId = nextGroupId;
            if (value is { IsAllGroups: false })
            {
                SequenceDelayMs = value.DefaultDelayMs;
            }
        }

        if (_suppressFilterRebuild)
        {
            return;
        }

        RebuildFilteredList();
        NotifyFilterDependentProperties();
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!_suppressFilterRebuild)
        {
            RebuildFilteredList();
            NotifyFilterDependentProperties();
        }
    }

    partial void OnActiveFormatFilterChanged(PayloadFormat? value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterText));
        OnPropertyChanged(nameof(IsFilterHex));
        OnPropertyChanged(nameof(IsFilterMixed));

        if (!_suppressFilterRebuild)
        {
            RebuildFilteredList();
            NotifyFilterDependentProperties();
        }
    }

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(CanToggleSequence));

    partial void OnIsManualTxBlockedChanged(bool value)
    {
        var sendEnabled = !value;
        for (var i = 0; i < FilteredCommands.Count; i++)
        {
            FilteredCommands[i].IsSendEnabled = sendEnabled;
            FilteredCommands[i].ShowDragHandle = CanReorderItems;
        }

        OnPropertyChanged(nameof(CanReorderItems));
        OnPropertyChanged(nameof(CanToggleSequence));
    }

    partial void OnIsSequenceRunningChanged(bool value)
    {
        var showDrag = CanReorderItems;
        for (var i = 0; i < FilteredCommands.Count; i++)
        {
            FilteredCommands[i].ShowDragHandle = showDrag;
        }

        OnPropertyChanged(nameof(CanReorderItems));
        OnPropertyChanged(nameof(ShowSequenceBar));
        OnPropertyChanged(nameof(CanToggleSequence));
    }

    private void RebuildView()
    {
        var groups = _store.GetGroups();
        var all = _store.GetAll();
        var prevGroupId = SelectedGroupFilter?.GroupId;

        var countsByGroup = new Dictionary<string, int>(groups.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < all.Count; i++)
        {
            var gid = all[i].GroupId ?? QuickCommandStore.DefaultGroupId;
            countsByGroup[gid] = countsByGroup.GetValueOrDefault(gid) + 1;
        }

        // Suppress intermediate rebuild while swapping GroupFilters & SelectedGroupFilter.
        _suppressFilterRebuild = true;
        try
        {
            GroupFilters.Clear();
            GroupFilters.Add(new GroupFilterItem
            {
                GroupId = null,
                Name = _localization.GetString("QuickCommands_AllGroups"),
                Count = all.Count,
                DefaultDelayMs = QuickCommandStore.DefaultGroupDelayMs,
            });

            GroupFilterItem? restored = null;
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                var filter = new GroupFilterItem
                {
                    GroupId = group.Id,
                    Name = group.Name,
                    Count = countsByGroup.GetValueOrDefault(group.Id, 0),
                    DefaultDelayMs = group.DefaultDelayMs,
                };
                GroupFilters.Add(filter);
                if (prevGroupId is not null && string.Equals(group.Id, prevGroupId, StringComparison.OrdinalIgnoreCase))
                {
                    restored = filter;
                }
            }

            SelectedGroupFilter = restored ?? GroupFilters[0];
        }
        finally
        {
            _suppressFilterRebuild = false;
        }

        RebuildFilteredList();
        NotifyFilterDependentProperties();
    }

    private void RebuildFilteredList()
    {
        var all = _store.GetAll();
        var query = SearchText?.Trim() ?? string.Empty;
        var selectedGroup = SelectedGroupFilter;
        var filterByGroup = selectedGroup is { IsAllGroups: false };
        var showGroupBadge = !filterByGroup;
        var showDrag = CanReorderItems;

        FilteredCommands.Clear();
        _visibleById.Clear();
        _executingItem = null;

        for (var i = 0; i < all.Count; i++)
        {
            var cmd = all[i];
            if (filterByGroup && !string.Equals(cmd.GroupId, selectedGroup!.GroupId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ActiveFormatFilter is { } formatFilter && cmd.Format != formatFilter)
            {
                continue;
            }

            if (query.Length > 0
                && !cmd.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !cmd.Payload.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !cmd.GroupName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isExecuting = _activeSequenceCommandId is not null
                && string.Equals(cmd.Id, _activeSequenceCommandId, StringComparison.OrdinalIgnoreCase);

            var item = QuickCommandItemFactory.Create(
                cmd,
                showGroupBadge,
                showDrag,
                isExecuting,
                _checksumRegistry,
                _localization);
            item.IsSendEnabled = !IsManualTxBlocked;

            FilteredCommands.Add(item);
            _visibleById[cmd.Id] = item;
            if (isExecuting)
            {
                _executingItem = item;
            }
        }

        UpdateSequenceButtonLabel(_workspace.SequenceRunner.Status);
    }

    private void NotifyFilterDependentProperties()
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanExportCurrentGroup));
        OnPropertyChanged(nameof(CanReorderItems));
        OnPropertyChanged(nameof(ShowSequenceBar));
        OnPropertyChanged(nameof(CanToggleSequence));
    }

    private void UpdateSequenceStatus(SequenceRunStatus status)
    {
        _activeSequenceCommandId = status.IsRunning ? status.CurrentCommandId : null;
        IsSequenceRunning = status.IsRunning;

        if (_executingItem is not null
            && (!status.IsRunning || !string.Equals(_executingItem.Command.Id, status.CurrentCommandId, StringComparison.OrdinalIgnoreCase)))
        {
            _executingItem.IsExecuting = false;
            _executingItem = null;
        }

        if (status.IsRunning
            && !string.IsNullOrWhiteSpace(status.CurrentCommandId)
            && _visibleById.TryGetValue(status.CurrentCommandId, out var nextExecuting))
        {
            nextExecuting.IsExecuting = true;
            _executingItem = nextExecuting;
            ActiveExecutingItemChanged?.Invoke(this, nextExecuting);
        }

        UpdateSequenceButtonLabel(status);
    }

    private void UpdateSequenceButtonLabel(SequenceRunStatus status)
    {
        SequenceButtonLabel = status.IsRunning
            ? _localization.Format("QuickCommands_SequenceStopFormat", status.CurrentIndex, status.TotalCount)
            : _localization.Format("QuickCommands_SequenceSendFormat", FilteredCommands.Count);
    }

    private void OnStoreChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RebuildView);

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() => IsConnected = e.NewState == SessionState.Connected);

    private void OnSequenceStatusChanged(object? sender, SequenceRunStatus status) =>
        _dispatcher.Enqueue(() => UpdateSequenceStatus(status));

    private void OnManualTxBlockedChanged(object? sender, bool blocked) =>
        _dispatcher.Enqueue(() =>
        {
            IsManualTxBlocked = blocked;
            IsManualTxBlockedByMcp = _workspace.IsManualTxBlockedByMcp;
        });

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            IsManualTxBlocked = _workspace.IsManualTxBlocked;
            IsManualTxBlockedByMcp = _workspace.IsManualTxBlockedByMcp;
            McpLockText = _localization.GetString("McpLock_ManualTx");
            RebuildView();
            UpdateSequenceStatus(_workspace.SequenceRunner.Status);
        });

    public void Dispose()
    {
        _store.Changed -= OnStoreChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.SequenceRunner.StatusChanged -= OnSequenceStatusChanged;
        _workspace.ManualTxBlockedChanged -= OnManualTxBlockedChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _messenger.UnregisterAll(this);
    }
}
