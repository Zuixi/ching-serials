using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.Core.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed class ManageGroupRowItem
{
    public required string Id { get; init; }

    public required string OriginalName { get; init; }

    public required string EditableName { get; set; }

    public required int OriginalDelayMs { get; init; }

    public required double EditableDelayMs { get; set; }

    public required int CommandCount { get; init; }

    public required string CountLabel { get; init; }

    public required string DelayCaption { get; init; }

    public required bool CanMoveUp { get; init; }

    public required bool CanMoveDown { get; init; }

    public required bool CanDelete { get; init; }
}

public sealed partial class ManageGroupsDialog : ContentDialog
{
    private readonly IQuickCommandStore _store;
    private readonly ILocalizationService _localization;
    private readonly ObservableCollection<ManageGroupRowItem> _rows = [];
    private ManageGroupRowItem? _pendingDeleteGroup;
    private bool _isRefreshing;

    public ManageGroupsDialog(
        IQuickCommandStore store,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(localization);

        _store = store;
        _localization = localization;

        InitializeComponent();

        ApplyLocalizedText();

        GroupsItemsControl.ItemsSource = _rows;
        Closing += OnDialogClosingAsync;
        _localization.LanguageChanged += OnLanguageChanged;
        Closed += OnDialogClosed;
        RefreshRows();
    }

    // Row captions are rebuilt when the dialog reopens; scalar chrome hot-swaps while it is open.
    private void ApplyLocalizedText()
    {
        Title = _localization.GetString("QuickCommands_ManageGroupsTitle");
        CloseButtonText = _localization.GetString("Dialog_Close");
        NewGroupNameBox.PlaceholderText = _localization.GetString("QuickCommands_NewGroupPlaceholder");
        AddGroupButton.Content = _localization.GetString("QuickCommands_AddGroupButton");
        DeleteMoveCommandsButton.Content = _localization.GetString("QuickCommands_DeleteGroupMoveAction");
        DeleteAllCommandsButton.Content = _localization.GetString("QuickCommands_DeleteGroupWithCommandsAction");
        DeleteCancelButton.Content = _localization.GetString("Dialog_Cancel");
    }

    private void OnLanguageChanged(object? sender, string language) => ApplyLocalizedText();

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args) =>
        _localization.LanguageChanged -= OnLanguageChanged;

    private void RefreshRows()
    {
        _isRefreshing = true;
        try
        {
            var groups = _store.GetGroups();
            var commands = _store.GetAll();
            var countsByGroup = commands
                .GroupBy(static c => c.GroupId ?? QuickCommandStore.DefaultGroupId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var delayCaption = _localization.GetString("QuickCommands_GroupDelayCaption");
            _rows.Clear();
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                var count = countsByGroup.GetValueOrDefault(group.Id, 0);
                _rows.Add(new ManageGroupRowItem
                {
                    Id = group.Id,
                    OriginalName = group.Name,
                    EditableName = group.Name,
                    OriginalDelayMs = group.DefaultDelayMs,
                    EditableDelayMs = group.DefaultDelayMs,
                    CommandCount = count,
                    CountLabel = _localization.Format("QuickCommands_GroupItemCountFormat", count),
                    DelayCaption = delayCaption,
                    CanMoveUp = i > 0,
                    CanMoveDown = i < groups.Count - 1,
                    CanDelete = groups.Count > 1,
                });
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void OnAddGroupClicked(object sender, RoutedEventArgs e) => CreateNewGroupAsync().Forget();

    private void OnNewGroupKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CreateNewGroupAsync().Forget();
        }
    }

    private async Task CreateNewGroupAsync()
    {
        var name = NewGroupNameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await _store.UpsertGroupAsync(new QuickCommandGroup(
            Id: Guid.NewGuid().ToString("N"),
            Name: name,
            Order: _rows.Count,
            DefaultDelayMs: QuickCommandStore.DefaultGroupDelayMs));

        NewGroupNameBox.Text = string.Empty;
        HideDeleteConfirm();
        RefreshRows();
    }

    private void OnGroupNameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is FrameworkElement { Tag: ManageGroupRowItem row })
        {
            e.Handled = true;
            PersistRowChangesAsync(row).Forget();
        }
    }

    private async void OnDialogClosingAsync(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var snapshot = _rows.ToArray();
            for (var i = 0; i < snapshot.Length; i++)
            {
                await PersistRowChangesAsync(snapshot[i], refreshAfter: false);
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnGroupFieldLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || sender is not FrameworkElement { Tag: ManageGroupRowItem row })
        {
            return;
        }

        PersistRowChangesAsync(row).Forget();
    }

    private void OnGroupDelayChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isRefreshing || sender.Tag is not ManageGroupRowItem row || double.IsNaN(args.NewValue))
        {
            return;
        }

        row.EditableDelayMs = args.NewValue;
        PersistRowChangesAsync(row).Forget();
    }

    private async Task PersistRowChangesAsync(ManageGroupRowItem row, bool refreshAfter = true)
    {
        var trimmedName = row.EditableName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            trimmedName = row.OriginalName;
        }

        var delayMs = double.IsNaN(row.EditableDelayMs)
            ? row.OriginalDelayMs
            : Math.Clamp((int)Math.Round(row.EditableDelayMs), QuickCommandStore.MinDelayMs, QuickCommandStore.MaxDelayMs);

        if (string.Equals(trimmedName, row.OriginalName, StringComparison.Ordinal)
            && delayMs == row.OriginalDelayMs)
        {
            return;
        }

        var existing = _store.GetGroups().FirstOrDefault(g => g.Id.Equals(row.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return;
        }

        await _store.UpsertGroupAsync(existing with
        {
            Name = trimmedName,
            DefaultDelayMs = delayMs,
        });

        if (refreshAfter)
        {
            RefreshRows();
        }
    }

    private void OnMoveUpClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ManageGroupRowItem row })
        {
            MoveGroupAsync(row, -1).Forget();
        }
    }

    private void OnMoveDownClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ManageGroupRowItem row })
        {
            MoveGroupAsync(row, 1).Forget();
        }
    }

    private async Task MoveGroupAsync(ManageGroupRowItem row, int delta)
    {
        var index = _rows.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _rows.Count)
        {
            return;
        }

        var ids = _rows.Select(static r => r.Id).ToList();
        (ids[target], ids[index]) = (ids[index], ids[target]);
        await _store.ReorderGroupsAsync(ids);
        RefreshRows();
    }

    private void OnDeleteGroupClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ManageGroupRowItem row } || !row.CanDelete)
        {
            return;
        }

        if (row.CommandCount == 0)
        {
            DeleteGroupAsync(row.Id, deleteCommands: false).Forget();
            return;
        }

        _pendingDeleteGroup = row;
        DeleteConfirmMessage.Text = _localization.Format(
            "QuickCommands_DeleteGroupConfirmFormat",
            row.OriginalName,
            row.CommandCount);
        DeleteConfirmPanel.Visibility = Visibility.Visible;
    }

    private void OnDeleteMoveCommandsClicked(object sender, RoutedEventArgs e) =>
        DeletePendingGroupAsync(deleteCommands: false).Forget();

    private void OnDeleteAllCommandsClicked(object sender, RoutedEventArgs e) =>
        DeletePendingGroupAsync(deleteCommands: true).Forget();

    private async Task DeleteGroupAsync(string groupId, bool deleteCommands)
    {
        await _store.DeleteGroupAsync(groupId, deleteCommands);
        HideDeleteConfirm();
        RefreshRows();
    }

    private async Task DeletePendingGroupAsync(bool deleteCommands)
    {
        if (_pendingDeleteGroup is null)
        {
            return;
        }

        await DeleteGroupAsync(_pendingDeleteGroup.Id, deleteCommands);
    }

    private void OnDeleteCancelClicked(object sender, RoutedEventArgs e) => HideDeleteConfirm();

    private void HideDeleteConfirm()
    {
        _pendingDeleteGroup = null;
        DeleteConfirmPanel.Visibility = Visibility.Collapsed;
    }
}
