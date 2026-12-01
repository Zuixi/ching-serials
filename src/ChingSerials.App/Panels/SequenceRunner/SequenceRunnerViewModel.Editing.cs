using ChingSerials.Core.Automation;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.SequenceRunner;

public sealed partial class SequenceRunnerViewModel
{
    private static readonly string[] _jsonOpenFilters = [".json"];

    [RelayCommand]
    public async Task NewSequenceAsync()
    {
        if (!CanEditSteps)
        {
            return;
        }

        var definition = new SequenceDefinition(
            Id: Guid.NewGuid().ToString("N"),
            Name: _localization.GetString("SequenceRunner_NewSequenceName"),
            Steps: [],
            LoopCount: 1,
            LoopIntervalMs: 500);
        await SaveNewAsync(definition);
    }

    [RelayCommand]
    public async Task DuplicateSequenceAsync()
    {
        if (!CanEditSteps || SelectedSequence is not { } selected)
        {
            return;
        }

        var source = selected.Definition;
        var suffix = _localization.GetString("SequenceRunner_CopySuffix");
        var copy = source with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"{source.Name} {suffix}".Trim(),
            Order = 0,
        };

        await SaveNewAsync(copy);
    }

    [RelayCommand]
    public async Task RenameSequenceAsync()
    {
        if (!CanEditSteps || SelectedSequence is not { } selected)
        {
            return;
        }

        var currentName = selected.Definition.Name;
        var updatedName = await PromptForNameAsync(
            _localization.GetString("SequenceRunner_RenameTitle"),
            currentName);
        if (string.IsNullOrWhiteSpace(updatedName)
            || string.Equals(updatedName, currentName, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await _store.UpsertAsync(selected.Definition with { Name = updatedName });
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
        }
    }

    [RelayCommand]
    public async Task DeleteSequenceAsync()
    {
        if (!CanEditSteps || SelectedSequence is not { } selected)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = _localization.GetString("SequenceRunner_ConfirmDeleteTitle"),
            Content = _localization.Format("SequenceRunner_ConfirmDeleteFormat", selected.Definition.Name),
            PrimaryButtonText = _localization.GetString("Dialog_Delete"),
            CloseButtonText = _localization.GetString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        if (await _dialogService.ShowContentDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var deletedId = selected.Definition.Id;
        var previousId = _selectedSequenceId;
        _selectedSequenceId = null;
        try
        {
            await _store.DeleteAsync(deletedId);
        }
        catch (StorageException ex)
        {
            _selectedSequenceId = previousId;
            ShowStorageError(ex);
        }
    }

    [RelayCommand]
    public async Task ImportQuickGroupAsync()
    {
        if (!CanEditSteps)
        {
            return;
        }

        var groups = _quickCommandStore.GetGroups();
        if (groups.Count == 0)
        {
            ShowWarning("SequenceRunner_NoQuickGroupsWarning");
            return;
        }

        var picker = new ComboBox
        {
            ItemsSource = groups.ToArray(),
            DisplayMemberPath = nameof(QuickCommandGroup.Name),
            SelectedIndex = 0,
            MinWidth = 280,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var dialog = new ContentDialog
        {
            Title = _localization.GetString("SequenceRunner_ImportQuickGroupTitle"),
            Content = picker,
            PrimaryButtonText = _localization.GetString("Dialog_Import"),
            CloseButtonText = _localization.GetString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await _dialogService.ShowContentDialogAsync(dialog) != ContentDialogResult.Primary
            || picker.SelectedItem is not QuickCommandGroup group)
        {
            return;
        }

        var commands = _quickCommandStore
            .GetAll()
            .Where(command => string.Equals(command.GroupId, group.Id, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var definition = _store.CreateFromQuickCommandGroup(group, commands);
        await SaveNewAsync(definition);
    }

    [RelayCommand]
    public async Task ImportJsonAsync()
    {
        if (!CanEditSteps)
        {
            return;
        }

        var path = await _dialogService.PickOpenFileAsync(_jsonOpenFilters);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var count = await _store.ImportAsync(path, merge: true);
            ShowInfo("SequenceRunner_ImportSuccessFormat", count);
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
        }
    }

    [RelayCommand]
    public async Task ExportCurrentAsync()
    {
        if (SelectedSequence is not { } selected)
        {
            return;
        }

        var path = await PickExportPathAsync(selected.Definition.Name);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _store.ExportAsync(path, selected.Definition.Id);
            ShowInfo("SequenceRunner_ExportSuccessFormat", 1);
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
        }
    }

    [RelayCommand]
    public async Task ExportAllAsync()
    {
        var count = _store.GetAll().Count;
        if (count == 0)
        {
            return;
        }

        var path = await PickExportPathAsync("sequences");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _store.ExportAsync(path);
            ShowInfo("SequenceRunner_ExportSuccessFormat", count);
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
        }
    }

    private async Task SaveNewAsync(SequenceDefinition definition)
    {
        var previousId = _selectedSequenceId;
        _selectedSequenceId = definition.Id;
        try
        {
            await _store.UpsertAsync(definition);
        }
        catch (StorageException ex)
        {
            _selectedSequenceId = previousId;
            ShowStorageError(ex);
        }
    }

    private async Task<string?> PromptForNameAsync(string title, string initial)
    {
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = _localization.GetString("SequenceRunner_NamePromptPlaceholder"),
            MinWidth = 280,
        };

        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = _localization.GetString("Dialog_Save"),
            CloseButtonText = _localization.GetString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        var result = await _dialogService.ShowContentDialogAsync(dialog);
        return result == ContentDialogResult.Primary ? box.Text?.Trim() : null;
    }

    private Task<string?> PickExportPathAsync(string baseName)
    {
        var choices = new Dictionary<string, IList<string>>
        {
            [_localization.GetString("FileFilter_Json")] = [".json"],
        };

        return _dialogService.PickSaveFileAsync($"sequence-{SanitizeFileName(baseName)}", choices);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        return chars.Length == 0 ? "sequence" : new string(chars);
    }
}
