using System.Globalization;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportViewModel
{
    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    [ObservableProperty]
    public partial bool SearchCaseSensitive { get; set; }

    [ObservableProperty]
    public partial bool SearchUseRegex { get; set; }

    [ObservableProperty]
    public partial bool SearchIsFilterMode { get; set; }

    [ObservableProperty]
    public partial bool IsRegexError { get; set; }

    [ObservableProperty]
    public partial string RegexErrorTooltip { get; set; }

    [ObservableProperty]
    public partial string MatchCountText { get; set; }

    public event EventHandler? FocusSearchBoxRequested;

    [RelayCommand]
    public void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        if (IsSearchOpen)
        {
            FocusSearchBoxRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (!string.IsNullOrEmpty(SearchQuery))
        {
            SearchQuery = string.Empty;
            ApplySearchNow();
        }
    }

    [RelayCommand]
    public void CloseSearch()
    {
        IsSearchOpen = false;
        if (!string.IsNullOrEmpty(SearchQuery))
        {
            SearchQuery = string.Empty;
            ApplySearchNow();
        }
    }

    [RelayCommand]
    public void FindNextMatch()
    {
        if (_matchSeqRing.IsEmpty)
        {
            return;
        }

        int nextIdx;
        if (_activeMatchSequenceId <= 0)
        {
            nextIdx = 0;
        }
        else if (_matchSeqRing.TryFindIndex(_activeMatchSequenceId, out var currentIdx))
        {
            nextIdx = (currentIdx + 1) % _matchSeqRing.Count;
        }
        else
        {
            var lb = _matchSeqRing.FindLowerBoundIndex(_activeMatchSequenceId);
            nextIdx = lb < _matchSeqRing.Count ? lb : 0;
        }

        _activeMatchSequenceId = _matchSeqRing[nextIdx];
        UpdateMatchCountText();
        SearchHighlightChanged?.Invoke(this, EventArgs.Empty);
        if (Frames.TryFindIndexBySequenceId(_activeMatchSequenceId, out var rowIdx))
        {
            ScrollToIndexRequested?.Invoke(this, rowIdx);
        }
    }

    [RelayCommand]
    public void FindPreviousMatch()
    {
        if (_matchSeqRing.IsEmpty)
        {
            return;
        }

        int prevIdx;
        if (_activeMatchSequenceId <= 0)
        {
            prevIdx = _matchSeqRing.Count - 1;
        }
        else if (_matchSeqRing.TryFindIndex(_activeMatchSequenceId, out var currentIdx))
        {
            prevIdx = currentIdx <= 0 ? _matchSeqRing.Count - 1 : currentIdx - 1;
        }
        else
        {
            var lb = _matchSeqRing.FindLowerBoundIndex(_activeMatchSequenceId);
            prevIdx = lb > 0 ? lb - 1 : _matchSeqRing.Count - 1;
        }

        _activeMatchSequenceId = _matchSeqRing[prevIdx];
        UpdateMatchCountText();
        SearchHighlightChanged?.Invoke(this, EventArgs.Empty);
        if (Frames.TryFindIndexBySequenceId(_activeMatchSequenceId, out var rowIdx))
        {
            ScrollToIndexRequested?.Invoke(this, rowIdx);
        }
    }

    public void Receive(FocusSearchMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            IsSearchOpen = true;
            FocusSearchBoxRequested?.Invoke(this, EventArgs.Empty);
        });

    partial void OnSearchQueryChanged(string value)
    {
        if (!_isInitializing)
        {
            RestartSearchDebounce();
        }
    }

    partial void OnSearchCaseSensitiveChanged(bool value)
    {
        if (!_isInitializing)
        {
            ApplySearchNow();
        }
    }

    partial void OnSearchUseRegexChanged(bool value)
    {
        if (!_isInitializing)
        {
            ApplySearchNow();
        }
    }

    partial void OnSearchIsFilterModeChanged(bool value)
    {
        if (!_isInitializing)
        {
            ApplySearchNow();
        }
    }

    private void RestartSearchDebounce()
    {
        if (_searchDebounceTimer is null)
        {
            ApplySearchNow();
            return;
        }

        _hasPendingSearchDebounce = true;
        _searchDebounceTimer.Stop();
        if (_isBatchPumpActive)
        {
            _searchDebounceTimer.Start();
        }
    }

    private void OnSearchDebounceTick(DispatcherQueueTimer sender, object args)
    {
        _hasPendingSearchDebounce = false;
        ApplySearchNow();
    }

    private void ApplySearchNow()
    {
        _hasPendingSearchDebounce = false;
        var compiled = CompiledSearchFilter.Compile(new SearchFilterOptions(
            Query: SearchQuery ?? string.Empty,
            IsFilterMode: SearchIsFilterMode,
            CaseSensitive: SearchCaseSensitive,
            UseRegex: SearchUseRegex));

        if (!compiled.IsValid)
        {
            IsRegexError = true;
            RegexErrorTooltip = compiled.ErrorMessage ?? _localization.GetString("ReceiveViewport_InvalidRegexTooltip");
            return;
        }

        IsRegexError = false;
        RegexErrorTooltip = string.Empty;
        _compiledFilter = compiled;
        StartBackgroundReproject(clearSelection: false, isWrapCatchUp: false);
    }

    private void StartBackgroundReproject(bool clearSelection = false, bool isWrapCatchUp = false)
    {
        var task = ReprojectAllInBackgroundAsync(clearSelection, isWrapCatchUp);
        _activeReprojectTask = task;
        task.Forget();
    }

    private async Task ReprojectAllInBackgroundAsync(bool clearSelection = false, bool isWrapCatchUp = false)
    {
        var requestId = Interlocked.Increment(ref _reprojectRequestSequence);
        // Any user-initiated reproject supersedes an earlier wrap catch-up and refreshes the full
        // buffer, so clear or assign _activeWrapReprojectId accordingly.
        Volatile.Write(ref _activeWrapReprojectId, isWrapCatchUp ? requestId : 0);

        var previousCts = _reprojectCts;
        var nextCts = new CancellationTokenSource();
        _reprojectCts = nextCts;

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            previousCts.Dispose();
        }

        var token = nextCts.Token;
        var store = _workspace.Frames;
        var display = _workspace.DisplayOptions;
        var filter = _compiledFilter;
        var (channelAAlias, channelBAlias) = GetChannelAliases();
        var maxItemsSnapshot = Math.Max(500, _settingsStore.Current.MaxBufferedFrames);

        var dispatchedToUi = false;
        try
        {
            var (projected, latestSeq, snapshotCount) = await Task.Run(
                () =>
                {
                    // Run SnapshotAll() off the UI thread so copying 10k-100k frames never blocks UI.
                    var snapshot = store.SnapshotAll();
                    token.ThrowIfCancellationRequested();

                    var seq = snapshot.Count > 0 ? snapshot[^1].SequenceId : store.LatestSequenceId;
                    IReadOnlyList<DataFrame> toProject = snapshot;
                    if (!filter.IsFilterMode && snapshot.Count > maxItemsSnapshot)
                    {
                        var tail = new DataFrame[maxItemsSnapshot];
                        var start = snapshot.Count - maxItemsSnapshot;
                        for (var i = 0; i < maxItemsSnapshot; i++)
                        {
                            tail[i] = snapshot[start + i];
                        }

                        toProject = tail;
                    }

                    var items = FrameViewProjector.ProjectAll(toProject, display, filter, channelAAlias, channelBAlias, token);
                    return (items, seq, snapshot.Count);
                },
                token);
            if (token.IsCancellationRequested || _disposed)
            {
                return;
            }

            dispatchedToUi = true;
            var rescheduleWrap = false;
            _dispatcher.Enqueue(() =>
            {
                try
                {
                    if (_disposed || token.IsCancellationRequested || (isWrapCatchUp && IsScrollPaused))
                    {
                        return;
                    }

                    // Invalidate any stale in-flight delta, replace with reprojected snapshot, then
                    // catch up small incremental arrivals without ever running a synchronous wrap reset.
                    _projectionGeneration++;
                    var maxItems = Math.Max(500, _settingsStore.Current.MaxBufferedFrames);
                    if (projected.Count > maxItems)
                    {
                        projected.RemoveRange(0, projected.Count - maxItems);
                    }

                    Frames.ReplaceAll(projected);
                    _pumpEngine.ResetCursor(latestSeq, snapshotCount);

                    var currentStore = _workspace.Frames;
                    if (currentStore.LatestSequenceId > latestSeq && currentStore.OldestSequenceId <= latestSeq + 1)
                    {
                        var catchUp = _pumpEngine.PullDelta(
                            currentStore,
                            display,
                            filter,
                            _tickBuffer,
                            FrameBatchPumpEngine.DefaultMaxPullPerTick,
                            channelAAlias,
                            channelBAlias,
                            allowSyncWrapReset: false);
                        if (catchUp.WasReset)
                        {
                            // The ring wrapped again between our snapshot and this incremental
                            // catch-up. Re-arm the background reprojector immediately (still
                            // off-thread) instead of waiting for the next 33 ms tick.
                            rescheduleWrap = true;
                        }
                        else if (_tickBuffer.Count > 0)
                        {
                            Frames.AppendRange(_tickBuffer, maxItems);
                        }
                    }

                    IsEmptyState = Frames.IsEmpty;
                    RebuildMatchIndices();

                    BufferReplaced?.Invoke(this, clearSelection);
                    SearchHighlightChanged?.Invoke(this, EventArgs.Empty);
                    NotifyShowJumpToBottomPillIfChanged();
                }
                finally
                {
                    if (isWrapCatchUp)
                    {
                        Interlocked.CompareExchange(ref _activeWrapReprojectId, 0, requestId);
                    }

                    if (rescheduleWrap && !IsScrollPaused)
                    {
                        StartBackgroundReproject(clearSelection: false, isWrapCatchUp: true);
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer display/search update or clear.
        }
        finally
        {
            if (!dispatchedToUi && isWrapCatchUp)
            {
                Interlocked.CompareExchange(ref _activeWrapReprojectId, 0, requestId);
            }
        }
    }

    private void UpdateMatchRingIncremental(List<RenderedFrameItem> appendedItems, int evictedCount)
    {
        if (!_compiledFilter.HasQuery || !_compiledFilter.IsValid)
        {
            if (!_matchSeqRing.IsEmpty)
            {
                _matchSeqRing.Clear();
                _activeMatchSequenceId = 0;
                UpdateMatchCountText();
            }

            return;
        }

        var changed = false;
        if (evictedCount > 0)
        {
            if (Frames.IsEmpty)
            {
                if (!_matchSeqRing.IsEmpty)
                {
                    _matchSeqRing.Clear();
                    changed = true;
                }
            }
            else if (_matchSeqRing.EvictOlderThan(Frames.FirstSequenceId) > 0)
            {
                changed = true;
            }
        }

        var firstRemaining = Frames.FirstSequenceId;
        for (var i = 0; i < appendedItems.Count; i++)
        {
            var item = appendedItems[i];
            if (item.IsSearchMatch && item.SequenceId >= firstRemaining)
            {
                _matchSeqRing.Append(item.SequenceId);
                changed = true;
            }
        }

        if (_matchSeqRing.IsEmpty)
        {
            _activeMatchSequenceId = 0;
        }
        else if (_activeMatchSequenceId <= 0 || _activeMatchSequenceId < _matchSeqRing[0])
        {
            _activeMatchSequenceId = _matchSeqRing[0];
        }

        if (changed)
        {
            UpdateMatchCountText();
        }
    }

    private void RebuildMatchIndices()
    {
        _matchSeqRing.Clear();
        if (_compiledFilter.HasQuery && _compiledFilter.IsValid)
        {
            for (var i = 0; i < Frames.Count; i++)
            {
                var item = Frames[i];
                if (item.IsSearchMatch)
                {
                    _matchSeqRing.Append(item.SequenceId);
                }
            }
        }

        if (_matchSeqRing.IsEmpty)
        {
            _activeMatchSequenceId = 0;
        }
        else if (_activeMatchSequenceId <= 0 || !_matchSeqRing.TryFindIndex(_activeMatchSequenceId, out _))
        {
            _activeMatchSequenceId = _matchSeqRing[0];
        }

        UpdateMatchCountText();
    }

    private void UpdateMatchCountText()
    {
        if (!_compiledFilter.HasQuery || !_compiledFilter.IsValid)
        {
            MatchCountText = string.Empty;
            return;
        }

        if (_matchSeqRing.IsEmpty)
        {
            MatchCountText = "0 / 0";
            return;
        }

        var displayIdx = _matchSeqRing.TryFindIndex(_activeMatchSequenceId, out var foundIdx) ? foundIdx + 1 : 1;
        MatchCountText = string.Create(CultureInfo.InvariantCulture, $"{displayIdx} / {_matchSeqRing.Count}");
    }
}
