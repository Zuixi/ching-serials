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
        if (_matchIndices.Count == 0)
        {
            return;
        }

        _currentMatchIndex = (_currentMatchIndex + 1) % _matchIndices.Count;
        UpdateMatchCountText();
        ScrollToIndexRequested?.Invoke(this, _matchIndices[_currentMatchIndex]);
    }

    [RelayCommand]
    public void FindPreviousMatch()
    {
        if (_matchIndices.Count == 0)
        {
            return;
        }

        _currentMatchIndex = _currentMatchIndex <= 0 ? _matchIndices.Count - 1 : _currentMatchIndex - 1;
        UpdateMatchCountText();
        ScrollToIndexRequested?.Invoke(this, _matchIndices[_currentMatchIndex]);
    }

    public void Receive(FocusSearchMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            IsSearchOpen = true;
            FocusSearchBoxRequested?.Invoke(this, EventArgs.Empty);
        });

    public void Receive(BufferCapacityChangedMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            if (Items.Count > message.MaxBufferedFrames)
            {
                _ = ReprojectAllInBackgroundAsync();
            }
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

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnSearchDebounceTick(DispatcherQueueTimer sender, object args) => ApplySearchNow();

    private void ApplySearchNow()
    {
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
        _ = ReprojectAllInBackgroundAsync();
    }

    private async Task ReprojectAllInBackgroundAsync()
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
        var snapshot = _workspace.Session.Frames.SnapshotAll();
        var latestSeq = snapshot.Count > 0 ? snapshot[^1].SequenceId : _workspace.Session.Frames.LatestSequenceId;

        try
        {
            var projected = await Task.Run(() => FrameViewProjector.ProjectAll(snapshot, display, filter, token), token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            _dispatcher.Enqueue(() =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                Items.ReplaceAll(projected);
                _pumpEngine.ResetCursor(latestSeq, snapshot.Count);
                IsEmptyState = Items.Count == 0;
                RebuildMatchIndices();

                if (!IsScrollPaused && !IsUserScrolledUp)
                {
                    ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                }

                OnPropertyChanged(nameof(ShowJumpToBottomPill));
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer display/search update.
        }
    }

    private void RebuildMatchIndices()
    {
        var matches = new List<int>();
        if (_compiledFilter.HasQuery && _compiledFilter.IsValid)
        {
            for (var i = 0; i < Items.Count; i++)
            {
                if (Items[i].IsSearchMatch)
                {
                    matches.Add(i);
                }
            }
        }

        _matchIndices = matches;
        if (_matchIndices.Count == 0)
        {
            _currentMatchIndex = -1;
        }
        else if (_currentMatchIndex < 0 || _currentMatchIndex >= _matchIndices.Count)
        {
            _currentMatchIndex = 0;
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

        MatchCountText = _matchIndices.Count == 0
            ? "0 / 0"
            : string.Create(CultureInfo.InvariantCulture, $"{_currentMatchIndex + 1} / {_matchIndices.Count}");
    }
}
