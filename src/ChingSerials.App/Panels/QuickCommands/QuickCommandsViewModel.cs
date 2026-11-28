using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed class QuickCommandListItem
{
    public required QuickCommand Command { get; init; }

    public string Name => Command.Name;

    public string PayloadPreview => Command.Payload;

    public string FormatBadge => Command.Format == PayloadFormat.Hex ? "HEX" : "TXT";

    public string ShortcutBadge => Command.ShortcutSlot is int slot ? $"Ctrl+{slot}" : string.Empty;

    public bool HasShortcut => Command.ShortcutSlot.HasValue;
}

public sealed partial class QuickCommandsViewModel : ObservableObject, IDisposable
{
    private static readonly string[] _jsonFileTypes = [".json"];

    private readonly ISessionWorkspace _workspace;
    private readonly IQuickCommandStore _store;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;

    private string _allGroupsSentinel = string.Empty;
    private readonly bool _isInitializing;

    [ObservableProperty]
    public partial string SelectedGroup { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    public QuickCommandsViewModel(
        ISessionWorkspace workspace,
        IQuickCommandStore store,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher)
    {
        _workspace = workspace;
        _store = store;
        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;

        Groups = new ObservableCollection<string>();
        FilteredCommands = new ObservableCollection<QuickCommandListItem>();

        _isInitializing = true;
        try
        {
            _allGroupsSentinel = _localization.GetString("QuickCommands_AllGroups");
            SelectedGroup = _allGroupsSentinel;
            SearchText = string.Empty;
            IsConnected = _workspace.Session.State == SessionState.Connected;
        }
        finally
        {
            _isInitializing = false;
        }

        _store.Changed += OnStoreChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        RebuildView();
    }

    public ObservableCollection<string> Groups { get; }

    public ObservableCollection<QuickCommandListItem> FilteredCommands { get; }

    [RelayCommand]
    public async Task SendCommandItemAsync(QuickCommandListItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (_workspace.Session.State != SessionState.Connected)
        {
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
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
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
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

        WeakReferenceMessenger.Default.Send(new PopulateSendComposerMessage(
            item.Command.Payload,
            item.Command.Format,
            item.Command.LineEnding,
            item.Command.ChecksumProviderId));
    }
#pragma warning restore CA1822

    [RelayCommand]
    public Task AddCommandAsync() => ShowEditDialogAsync(existing: null);

    [RelayCommand]
    public Task EditCommandAsync(QuickCommandListItem? item) =>
        item is null ? Task.CompletedTask : ShowEditDialogAsync(item.Command);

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
    public async Task ImportJsonAsync()
    {
        var path = await _dialogService.PickOpenFileAsync(_jsonFileTypes);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _store.ImportAsync(path, merge: true);
        }
        catch (StorageException ex)
        {
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
    }

    [RelayCommand]
    public async Task ExportJsonAsync()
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
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
    }

    partial void OnSelectedGroupChanged(string value)
    {
        if (!_isInitializing)
        {
            RebuildFilteredList();
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!_isInitializing)
        {
            RebuildFilteredList();
        }
    }

    private async Task ShowEditDialogAsync(QuickCommand? existing)
    {
        var dialog = new QuickCommandEditDialog(existing, _checksumRegistry, _localization);
        var result = await _dialogService.ShowContentDialogAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var updated = dialog.BuildCommand(existing, _workspace.DisplayOptions.Encoding);
        await _store.UpsertAsync(updated);
    }

    private void RebuildView()
    {
        var all = _store.GetAll();
        var prevGroup = SelectedGroup;

        Groups.Clear();
        Groups.Add(_allGroupsSentinel);
        foreach (var group in all.Select(static c => c.GroupName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static g => g, StringComparer.OrdinalIgnoreCase))
        {
            Groups.Add(group);
        }

        SelectedGroup = Groups.Contains(prevGroup) ? prevGroup : _allGroupsSentinel;
        RebuildFilteredList();
    }

    private void RebuildFilteredList()
    {
        var all = _store.GetAll();
        var query = SearchText?.Trim() ?? string.Empty;
        var filterGroup = !string.IsNullOrWhiteSpace(SelectedGroup)
            && !string.Equals(SelectedGroup, _allGroupsSentinel, StringComparison.Ordinal);

        FilteredCommands.Clear();
        foreach (var cmd in all)
        {
            if (filterGroup && !cmd.GroupName.Equals(SelectedGroup, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(query)
                && !cmd.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !cmd.Payload.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredCommands.Add(new QuickCommandListItem { Command = cmd });
        }
    }

    private void OnStoreChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RebuildView);

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() => IsConnected = e.NewState == SessionState.Connected);

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            var wasAll = string.Equals(SelectedGroup, _allGroupsSentinel, StringComparison.Ordinal);
            _allGroupsSentinel = _localization.GetString("QuickCommands_AllGroups");
            if (wasAll)
            {
                SelectedGroup = _allGroupsSentinel;
            }

            RebuildView();
        });

    public void Dispose()
    {
        _store.Changed -= OnStoreChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
