using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed partial class QuickCommandsViewModel
{
    [RelayCommand]
    public void SetFormatFilter(string? filterKey)
    {
        ActiveFormatFilter = filterKey?.ToUpperInvariant() switch
        {
            "TEXT" => PayloadFormat.Text,
            "HEX" => PayloadFormat.Hex,
            "MIXED" => PayloadFormat.Mixed,
            _ => null,
        };
    }

    [RelayCommand]
    public void ResetFilters()
    {
        _suppressFilterRebuild = true;
        try
        {
            SearchText = string.Empty;
            ActiveFormatFilter = null;
        }
        finally
        {
            _suppressFilterRebuild = false;
        }

        RebuildFilteredList();
        NotifyFilterDependentProperties();
    }

    [RelayCommand]
    public async Task SendCommandItemAsync(QuickCommandListItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (IsManualTxBlocked)
        {
            _messenger.Send(new ShowBannerMessage(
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
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString("Error_NotConnected"),
                InfoBarSeverity.Warning));
            return;
        }

        try
        {
            await _workspace.Session.SendAsync(item.Command.ToSendRequest());
        }
        catch (SerialTransportException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatSerialError(_localization, ex.Kind, _workspace.Session.CurrentPort?.PortName, ex.Message),
                InfoBarSeverity.Error));
        }
    }

    // RelayCommand target bound via ViewModel instance in XAML.
#pragma warning disable CA1822
    [RelayCommand]
    public void LoadIntoComposer(QuickCommandListItem? item)
    {
        if (item is null)
        {
            return;
        }

        _messenger.Send(new PopulateSendComposerMessage(
            item.Command.Payload,
            item.Command.Format,
            item.Command.LineEnding,
            item.Command.ChecksumProviderId));
    }
#pragma warning restore CA1822

    [RelayCommand]
    public Task AddCommandAsync() => ShowEditDialogAsync(existing: null, prefillDraft: null);

    [RelayCommand]
    public Task EditCommandAsync(QuickCommandListItem? item) =>
        item is null ? Task.CompletedTask : ShowEditDialogAsync(item.Command, prefillDraft: null);

    [RelayCommand]
    public async Task DuplicateCommandAsync(QuickCommandListItem? item)
    {
        if (item is null)
        {
            return;
        }

        var copySuffix = _localization.GetString("QuickCommands_CopySuffix");
        var duplicated = item.Command with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"{item.Command.Name} {copySuffix}".Trim(),
            ShortcutSlot = null,
            Order = 0,
        };

        await _store.UpsertAsync(duplicated);
    }

    public async Task MoveCommandToGroupAsync(QuickCommandListItem? item, string targetGroupId)
    {
        if (item is null || string.IsNullOrWhiteSpace(targetGroupId))
        {
            return;
        }

        string[] commandIds = [item.Command.Id];
        await _store.MoveCommandsToGroupAsync(commandIds, targetGroupId);
    }

    [RelayCommand]
    public async Task DeleteCommandAsync(QuickCommandListItem? item)
    {
        if (item is null)
        {
            return;
        }

        await _store.DeleteAsync(item.Command.Id);
    }

    [RelayCommand]
    public async Task ManageGroupsAsync()
    {
        var dialog = new ManageGroupsDialog(_store, _localization);
        await _dialogService.ShowContentDialogAsync(dialog);
    }

    [RelayCommand]
    public async Task ImportFileAsync()
    {
        var path = await _dialogService.PickOpenFileAsync(_importFileTypes);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (Path.GetExtension(path).Equals(".ini", StringComparison.OrdinalIgnoreCase))
            {
                var count = await _store.ImportSscomAsync(path);
                if (count > 0)
                {
                    _messenger.Send(new ShowBannerMessage(
                        _localization.GetString("QuickCommands_ImportSuccessTitle"),
                        _localization.Format("QuickCommands_ImportSscomCountFormat", count),
                        InfoBarSeverity.Success));
                }
                else
                {
                    _messenger.Send(new ShowBannerMessage(
                        _localization.GetString("Banner_WarningTitle"),
                        _localization.GetString("QuickCommands_ImportEmptyWarning"),
                        InfoBarSeverity.Warning));
                }
            }
            else
            {
                await _store.ImportAsync(path, merge: true);
            }
        }
        catch (StorageException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
        catch (IOException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, StorageErrorKind.IoFailure, ex.Message, path),
                InfoBarSeverity.Error));
        }
    }

    [RelayCommand]
    public async Task ExportAllAsync()
    {
        var choices = new Dictionary<string, IList<string>>
        {
            [_localization.GetString("FileFilter_Json")] = [".json"],
        };
        var path = await _dialogService.PickSaveFileAsync("quick-commands", choices);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _store.ExportAsync(path);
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
    public async Task ExportCurrentGroupAsync()
    {
        var group = SelectedGroupFilter;
        if (group is null || group.IsAllGroups || string.IsNullOrWhiteSpace(group.GroupId))
        {
            return;
        }

        var safeName = SanitizeFileName(group.Name);
        var choices = new Dictionary<string, IList<string>>
        {
            [_localization.GetString("FileFilter_Json")] = [".json"],
        };
        var path = await _dialogService.PickSaveFileAsync($"quick-commands-{safeName}", choices);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _store.ExportGroupAsync(path, group.GroupId);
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
    public async Task ToggleSequenceSendAsync()
    {
        if (IsSequenceRunning)
        {
            await _workspace.SequenceRunner.StopAsync();
            return;
        }

        if (IsManualTxBlocked)
        {
            _messenger.Send(new ShowBannerMessage(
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
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString("Error_NotConnected"),
                InfoBarSeverity.Warning));
            return;
        }

        if (FilteredCommands.Count == 0)
        {
            return;
        }

        var delayMs = double.IsNaN(SequenceDelayMs)
            ? QuickCommandStore.DefaultGroupDelayMs
            : Math.Clamp((int)Math.Round(SequenceDelayMs), QuickCommandStore.MinDelayMs, QuickCommandStore.MaxDelayMs);

        var commandsToSend = new QuickCommand[FilteredCommands.Count];
        for (var i = 0; i < FilteredCommands.Count; i++)
        {
            commandsToSend[i] = FilteredCommands[i].Command;
        }

        try
        {
            await _workspace.StartQuickSequenceAsync(commandsToSend, delayMs);
        }
        catch (OperationCanceledException)
        {
            // Workspace is tearing down.
        }
        catch (SerialTransportException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatSerialError(_localization, ex.Kind, _workspace.Session.CurrentPort?.PortName, ex.Message),
                InfoBarSeverity.Error));
        }
    }

    public async Task CommitVisibleReorderAsync()
    {
        if (!CanReorderItems || SelectedGroupFilter?.GroupId is not { } activeGroupId)
        {
            return;
        }

        var allCommands = _store.GetAll();
        var visibleIds = new List<string>(FilteredCommands.Count);
        for (var i = 0; i < FilteredCommands.Count; i++)
        {
            visibleIds.Add(FilteredCommands[i].Command.Id);
        }

        var visibleQueue = new Queue<string>(visibleIds);
        var visibleSet = new HashSet<string>(visibleIds, StringComparer.OrdinalIgnoreCase);

        var fullOrderedIds = new List<string>(allCommands.Count);
        for (var i = 0; i < allCommands.Count; i++)
        {
            var cmd = allCommands[i];
            if (string.Equals(cmd.GroupId, activeGroupId, StringComparison.OrdinalIgnoreCase) && visibleSet.Contains(cmd.Id))
            {
                if (visibleQueue.Count > 0)
                {
                    fullOrderedIds.Add(visibleQueue.Dequeue());
                }
            }
            else
            {
                fullOrderedIds.Add(cmd.Id);
            }
        }

        while (visibleQueue.Count > 0)
        {
            fullOrderedIds.Add(visibleQueue.Dequeue());
        }

        await _store.ReorderAsync(fullOrderedIds);
    }

    private async Task ShowEditDialogAsync(QuickCommand? existing, SendRequest? prefillDraft)
    {
        var groups = _store.GetGroups();
        var defaultGroupId = SelectedGroupFilter?.GroupId;
        var dialog = new QuickCommandEditDialog(
            existing,
            groups,
            _checksumRegistry,
            _localization,
            _workspace.DisplayOptions.Encoding,
            defaultGroupId,
            prefillDraft,
            _workspace.SendLineEnding);

        var result = await _dialogService.ShowContentDialogAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var updated = dialog.BuildCommand(existing, _workspace.DisplayOptions.Encoding);
        await _store.UpsertAsync(updated);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        return chars.Length == 0 ? "group" : new string(chars);
    }
}
