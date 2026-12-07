using System.Globalization;
using ChingSerials.App.Shell;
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
        ReprojectAllInBackgroundAsync(clearSelection: false).Forget();
    }

    private async Task ReprojectAllInBackgroundAsync(bool clearSelection = false)
    {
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
        var display = _workspace.DisplayOptions;
        var filter = _compiledFilter;
        var (channelAAlias, channelBAlias) = GetChannelAliases();
        var snapshot = _workspace.Frames.SnapshotAll();
        var latestSeq = snapshot.Count > 0 ? snapshot[^1].SequenceId : _workspace.Frames.LatestSequenceId;

        try
        {
            var projected = await Task.Run(
                () => FrameViewProjector.ProjectAll(snapshot, display, filter, channelAAlias, channelBAlias, token),
                token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            _dispatcher.Enqueue(() =>
            {
                if (_disposed || token.IsCancellationRequested)
                {
                    return;
                }

                // Invalidate any stale in-flight delta, replace with reprojected snapshot, then
                // immediately catch up frames that arrived during Task.Run so the UI never flickers.
                _projectionGeneration++;
                Frames.ReplaceAll(projected);
                _pumpEngine.ResetCursor(latestSeq, snapshot.Count);

                var store = _workspace.Frames;
                if (store.LatestSequenceId > latestSeq)
                {
                    var maxItems = Math.Max(500, _settingsStore.Current.MaxBufferedFrames);
                    var catchUp = _pumpEngine.PullDelta(
                        store,
                        display,
                        filter,
                        _tickBuffer,
                        FrameBatchPumpEngine.DefaultMaxPullPerTick,
                        channelAAlias,
                        channelBAlias);
                    if (catchUp.WasReset)
                    {
                        Frames.ReplaceAll(_tickBuffer);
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
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer display/search update.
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
