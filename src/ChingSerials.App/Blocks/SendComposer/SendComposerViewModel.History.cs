using System.Diagnostics;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.SendComposer;

public sealed partial class SendComposerViewModel
{
    private readonly Lock _historyRecordLock = new();
    private RecordedHistoryKey? _inFlightHistoryKey;
    private long _historyRecordGeneration;

    private readonly record struct RecordedHistoryKey(
        PayloadFormat Format,
        string Payload,
        LineEndingKind LineEnding,
        string? ChecksumProviderId);

    [RelayCommand]
    public void SelectHistoryItem(SendHistoryItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        ApplyHistoryEntry(item.Entry);
        _historyCursor = FindHistoryIndex(item.Id);
    }

    [RelayCommand]
    public async Task TogglePinHistoryItemAsync(SendHistoryItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            await _historyStore.TogglePinAsync(item.Id);
        }
        catch (StorageException ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed toggling history pin: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task DeleteHistoryItemAsync(SendHistoryItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            await _historyStore.DeleteAsync(item.Id);
        }
        catch (StorageException ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed deleting history item: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task ClearUnpinnedHistoryAsync()
    {
        try
        {
            await _historyStore.ClearUnpinnedAsync();
            _historyCursor = -1;
        }
        catch (StorageException ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed clearing unpinned history: {ex.Message}");
        }
    }

    public void NavigateHistory(bool older)
    {
        if (_allHistory.Count == 0)
        {
            return;
        }

        if (older)
        {
            _historyCursor = Math.Min(_allHistory.Count - 1, _historyCursor + 1);
            ApplyHistoryEntry(_allHistory[_historyCursor]);
        }
        else if (_historyCursor > 0)
        {
            _historyCursor--;
            ApplyHistoryEntry(_allHistory[_historyCursor]);
        }
        else
        {
            _historyCursor = -1;
            InputText = string.Empty;
        }
    }

    private void TryRecordHistoryIfNeeded(SendRequest request)
    {
        var key = CreateHistoryKey(request);
        if (IsAlreadyTopOfHistoryPartition(key))
        {
            return;
        }

        long generation;
        lock (_historyRecordLock)
        {
            if (_inFlightHistoryKey == key)
            {
                return;
            }

            _inFlightHistoryKey = key;
            generation = ++_historyRecordGeneration;
        }

        RecordHistorySafeAsync(request, generation).Forget();
    }

    private async Task RecordHistorySafeAsync(SendRequest request, long generation)
    {
        try
        {
            await _historyStore.RecordAsync(request);
        }
        catch (StorageException ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed persisting send history: {ex.Message}");
        }
        finally
        {
            lock (_historyRecordLock)
            {
                if (_historyRecordGeneration == generation)
                {
                    _inFlightHistoryKey = null;
                }
            }
        }
    }

    private bool IsAlreadyTopOfHistoryPartition(RecordedHistoryKey key)
    {
        // Read directly from the store snapshot instead of the dispatcher-delayed _allHistory copy
        // so cross-tab writes or clears can never leave a stale cache window.
        var history = _historyStore.GetAll();
        if (history.Count == 0)
        {
            return false;
        }

        // SendHistoryStore deduplicates on (Format, Payload) and sorts (IsPinned DESC, LastUsedUtc DESC).
        // If this exact command with identical wire options is already first among pinned entries or
        // first among unpinned entries, re-recording would neither change ordering nor any visible field.
        if (history[0].IsPinned && EntryMatchesKey(history[0], key))
        {
            return true;
        }

        for (var i = 0; i < history.Count; i++)
        {
            var entry = history[i];
            if (!entry.IsPinned)
            {
                return EntryMatchesKey(entry, key);
            }
        }

        return false;
    }

    private static RecordedHistoryKey CreateHistoryKey(SendRequest request) =>
        new(
            request.Format,
            request.RawInput,
            request.Format == PayloadFormat.Hex ? LineEndingKind.None : request.LineEnding,
            string.IsNullOrWhiteSpace(request.ChecksumProviderId) ? null : request.ChecksumProviderId.Trim());

    private static bool EntryMatchesKey(SendHistoryEntry entry, RecordedHistoryKey key) =>
        entry.Format == key.Format
        && entry.LineEnding == key.LineEnding
        && string.Equals(entry.Payload, key.Payload, StringComparison.Ordinal)
        && string.Equals(entry.ChecksumProviderId, key.ChecksumProviderId, StringComparison.Ordinal);

    private void ApplyHistoryEntry(SendHistoryEntry entry)
    {
        SelectedFormat = entry.Format;
        InputText = entry.Payload;

        if (entry.Format != PayloadFormat.Hex)
        {
            var lineEndingMatch = LineEndingOptions.FirstOrDefault(o => o.Kind == entry.LineEnding);
            if (lineEndingMatch is not null)
            {
                SelectedLineEnding = lineEndingMatch;
            }
        }

        var checksumId = string.IsNullOrWhiteSpace(entry.ChecksumProviderId) ? "none" : entry.ChecksumProviderId;
        var checksumMatch = ChecksumOptions.FirstOrDefault(c => c.Id.Equals(checksumId, StringComparison.OrdinalIgnoreCase));
        if (checksumMatch is not null)
        {
            SelectedChecksum = checksumMatch;
        }
    }

    private int FindHistoryIndex(string id)
    {
        for (var i = 0; i < _allHistory.Count; i++)
        {
            if (_allHistory[i].Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private void RebuildFilteredHistory()
    {
        _allHistory = _historyStore.GetAll();
        var query = HistorySearchQuery?.Trim() ?? string.Empty;

        FilteredHistory.Clear();
        for (var i = 0; i < _allHistory.Count; i++)
        {
            var entry = _allHistory[i];
            if (query.Length > 0 && !entry.Payload.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredHistory.Add(new SendHistoryItemViewModel(entry));
        }

        OnPropertyChanged(nameof(IsHistoryEmpty));
        OnPropertyChanged(nameof(HasUnpinnedHistory));
    }

    private void OnHistoryStoreChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RebuildFilteredHistory);
}
