using System.Globalization;
using System.Text;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed class EncodingOptionItem
{
    public required TextEncodingKind Kind { get; init; }

    public required string Label { get; init; }

    public override string ToString() => Label;
}

public sealed class FramingModeOptionItem
{
    public required FramingMode Mode { get; init; }

    public required string Label { get; init; }

    public override string ToString() => Label;
}

public sealed partial class ReceiveViewportViewModel : ObservableObject,
    IRecipient<ClearViewportMessage>,
    IRecipient<TogglePauseScrollMessage>,
    IRecipient<FocusSearchMessage>,
    IRecipient<ZoomViewportMessage>,
    IRecipient<BufferCapacityChangedMessage>,
    IRecipient<SyncFramingOptionsMessage>,
    IDisposable
{
    private const int BatchIntervalMs = 33;
    private const int SearchDebounceMs = 150;
    private const int IdleStopTickThreshold = 12;

    private readonly ISessionWorkspace _workspace;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly FrameBatchPumpEngine _pumpEngine = new();
    private readonly List<RenderedFrameItem> _tickBuffer = new(FrameBatchPumpEngine.DefaultMaxPullPerTick);
    private readonly HashSet<long> _selectedSequenceIds = [];

    private DispatcherQueueTimer? _batchTimer;
    private DispatcherQueueTimer? _searchDebounceTimer;
    private CancellationTokenSource? _reprojectCts;
    private CompiledSearchFilter _compiledFilter = CompiledSearchFilter.Empty;
    private bool _garbledHintDismissed;
    private long _garbledSampleRawBytes;
    private long _garbledSampleEscapedBytes;
    private long _garbledSampleControlBytes;
    private int _currentMatchIndex = -1;
    private int _idleDisconnectedTicks;
    private List<int> _matchIndices = [];
    private bool _isInitializing;

    [ObservableProperty]
    public partial ReceiveViewMode ViewMode { get; set; }

    [ObservableProperty]
    public partial EncodingOptionItem SelectedEncoding { get; set; }

    [ObservableProperty]
    public partial FramingModeOptionItem SelectedFramingMode { get; set; }

    [ObservableProperty]
    public partial double FramingTimeoutMs { get; set; }

    [ObservableProperty]
    public partial string FramingDelimiterText { get; set; }

    [ObservableProperty]
    public partial string FramingDelimiterError { get; set; }

    [ObservableProperty]
    public partial bool ShowTimestamps { get; set; }

    [ObservableProperty]
    public partial bool ShowTxFrames { get; set; }

    [ObservableProperty]
    public partial bool ParseAnsiColors { get; set; }

    [ObservableProperty]
    public partial double ViewportFontSize { get; set; }

    [ObservableProperty]
    public partial bool IsScrollPaused { get; set; }

    [ObservableProperty]
    public partial bool IsAnchored { get; set; }

    [ObservableProperty]
    public partial int PendingNewCount { get; set; }

    [ObservableProperty]
    public partial string JumpToBottomText { get; set; }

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

    [ObservableProperty]
    public partial bool ShowGarbledHint { get; set; }

    [ObservableProperty]
    public partial string GarbledHintTitle { get; set; }

    [ObservableProperty]
    public partial string GarbledHintMessage { get; set; }

    [ObservableProperty]
    public partial bool ShowTrimmedPill { get; set; }

    [ObservableProperty]
    public partial string TrimmedPillText { get; set; }

    [ObservableProperty]
    public partial bool IsEmptyState { get; set; }

    public ReceiveViewportViewModel(
        ISessionWorkspace workspace,
        IAppSettingsStore settingsStore,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher)
    {
        _workspace = workspace;
        _settingsStore = settingsStore;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;

        Items = new BulkObservableCollection<RenderedFrameItem>();

        EncodingOptions =
        [
            new EncodingOptionItem { Kind = TextEncodingKind.Utf8, Label = "UTF-8" },
            new EncodingOptionItem { Kind = TextEncodingKind.Gbk, Label = "GBK" },
            new EncodingOptionItem { Kind = TextEncodingKind.Gb18030, Label = "GB18030" },
            new EncodingOptionItem { Kind = TextEncodingKind.Ascii, Label = "ASCII" },
        ];
        FramingModeOptions = BuildFramingModeOptions();

        _isInitializing = true;
        try
        {
            ViewMode = ReceiveViewMode.Text;
            SelectedEncoding = EncodingOptions[0];
            SelectedFramingMode = FramingModeOptions[0];
            FramingTimeoutMs = 20.0;
            FramingDelimiterText = DelimiterParser.FormatDelimiterByte(_workspace.Session.FramingOptions.DelimiterByte);
            FramingDelimiterError = string.Empty;
            ShowTimestamps = true;
            ShowTxFrames = true;
            ParseAnsiColors = true;
            ViewportFontSize = 13.0;
            JumpToBottomText = string.Empty;
            SearchQuery = string.Empty;
            RegexErrorTooltip = string.Empty;
            MatchCountText = string.Empty;
            GarbledHintTitle = string.Empty;
            GarbledHintMessage = string.Empty;
            TrimmedPillText = string.Empty;
            IsEmptyState = true;
        }
        finally
        {
            _isInitializing = false;
        }

        _workspace.DisplayOptionsChanged += OnWorkspaceDisplayOptionsChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.LoopbackFloodChanged += OnLoopbackFloodChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        WeakReferenceMessenger.Default.Register<ClearViewportMessage>(this);
        WeakReferenceMessenger.Default.Register<TogglePauseScrollMessage>(this);
        WeakReferenceMessenger.Default.Register<FocusSearchMessage>(this);
        WeakReferenceMessenger.Default.Register<ZoomViewportMessage>(this);
        WeakReferenceMessenger.Default.Register<BufferCapacityChangedMessage>(this);
        WeakReferenceMessenger.Default.Register<SyncFramingOptionsMessage>(this);

        SyncFromDisplayOptions(_workspace.DisplayOptions);
        RefreshLocalizedStrings();
    }

    public BulkObservableCollection<RenderedFrameItem> Items { get; }

    public EncodingOptionItem[] EncodingOptions { get; }

    public FramingModeOptionItem[] FramingModeOptions { get; private set; }

    public bool IsTextMode => ViewMode == ReceiveViewMode.Text;

    public bool IsHexMode => ViewMode == ReceiveViewMode.Hex;

    public bool IsHexAsciiMode => ViewMode == ReceiveViewMode.HexAscii;

    /// <summary>
    /// HEX modes keep fixed byte columns, so overflow scrolls horizontally instead of wrapping.
    /// </summary>
    public ScrollBarVisibility ViewportHorizontalScrollBar =>
        ViewMode == ReceiveViewMode.Text ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

    public ScrollMode ViewportHorizontalScrollMode =>
        ViewMode == ReceiveViewMode.Text ? ScrollMode.Disabled : ScrollMode.Auto;

    public bool IsDelimiterMode => SelectedFramingMode?.Mode == FramingMode.Delimiter;

    public bool IsFramingTimeoutVisible => SelectedFramingMode?.Mode != FramingMode.Immediate;

    public bool HasFramingDelimiterError => !string.IsNullOrEmpty(FramingDelimiterError);

    public bool ShowJumpToBottomPill => (IsScrollPaused || IsAnchored) && Items.Count > 0;

    public event EventHandler? ScrollToBottomRequested;

    public event EventHandler? PinToBottomRequested;

    public event EventHandler<int>? ScrollToIndexRequested;

    public event EventHandler? FocusSearchBoxRequested;

    public void StartBatchPump(DispatcherQueue dispatcherQueue)
    {
        if (_batchTimer is not null)
        {
            return;
        }

        _batchTimer = dispatcherQueue.CreateTimer();
        _batchTimer.Interval = TimeSpan.FromMilliseconds(BatchIntervalMs);
        _batchTimer.Tick += OnBatchTick;
        _batchTimer.Start();

        _searchDebounceTimer = dispatcherQueue.CreateTimer();
        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(SearchDebounceMs);
        _searchDebounceTimer.IsRepeating = false;
        _searchDebounceTimer.Tick += OnSearchDebounceTick;
    }

    // Anchored state is owned by the view-layer AutoScrollController; it is the single writer.
    partial void OnIsAnchoredChanged(bool value)
    {
        if (!value)
        {
            PendingNewCount = 0;
        }

        UpdateJumpToBottomText();
        OnPropertyChanged(nameof(ShowJumpToBottomPill));
    }

    public void ToggleRowSelection(RenderedFrameItem item, bool multiSelect)
    {
        if (!multiSelect)
        {
            foreach (var existing in Items)
            {
                if (existing.IsSelected && existing.SequenceId != item.SequenceId)
                {
                    existing.IsSelected = false;
                }
            }

            _selectedSequenceIds.Clear();
        }

        item.IsSelected = !item.IsSelected;
        if (item.IsSelected)
        {
            _selectedSequenceIds.Add(item.SequenceId);
        }
        else
        {
            _selectedSequenceIds.Remove(item.SequenceId);
        }
    }

    public bool CopySelectedRows()
    {
        if (_selectedSequenceIds.Count == 0)
        {
            return false;
        }

        var sb = new StringBuilder();
        var first = true;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_selectedSequenceIds.Contains(item.SequenceId))
            {
                continue;
            }

            if (!first)
            {
                sb.AppendLine();
            }

            sb.Append(item.FormatForCopy(ShowTimestamps));
            first = false;
        }

        if (sb.Length == 0)
        {
            return false;
        }

        _dialogService.CopyTextToClipboard(sb.ToString());
        return true;
    }

    [RelayCommand]
    public void SetTextMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.Text });

    [RelayCommand]
    public void SetHexMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.Hex });

    [RelayCommand]
    public void SetHexAsciiMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.HexAscii });

    [RelayCommand]
    public void TogglePauseScroll()
    {
        IsScrollPaused = !IsScrollPaused;
        if (!IsScrollPaused)
        {
            PendingNewCount = 0;
            EnsureBatchTimerRunning();
            PullDeltaFramesNow(notifyScroll: false);
            PinToBottomRequested?.Invoke(this, EventArgs.Empty);
        }

        UpdateJumpToBottomText();
        OnPropertyChanged(nameof(ShowJumpToBottomPill));
    }

    [RelayCommand]
    public void JumpToBottom()
    {
        IsScrollPaused = false;
        PendingNewCount = 0;
        EnsureBatchTimerRunning();
        PullDeltaFramesNow(notifyScroll: false);
        UpdateJumpToBottomText();
        OnPropertyChanged(nameof(ShowJumpToBottomPill));
        PinToBottomRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ClearViewport()
    {
        _workspace.Session.ClearFrames();
        Items.Clear();
        _selectedSequenceIds.Clear();
        _matchIndices.Clear();
        _currentMatchIndex = -1;
        PendingNewCount = 0;
        IsEmptyState = true;
        ShowGarbledHint = false;
        _garbledHintDismissed = false;
        _garbledSampleRawBytes = 0;
        _garbledSampleEscapedBytes = 0;
        _garbledSampleControlBytes = 0;
        _pumpEngine.ResetCursor(_workspace.Session.Frames.LatestSequenceId, 0);
        UpdateMatchCountText();
        if (!IsScrollPaused)
        {
            PinToBottomRequested?.Invoke(this, EventArgs.Empty);
        }

        OnPropertyChanged(nameof(ShowJumpToBottomPill));

        if (_workspace.Recorder.IsRecording)
        {
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                _localization.GetString("Banner_InfoTitle"),
                _localization.GetString("ReceiveViewport_ClearWhileRecordingNotice"),
                InfoBarSeverity.Informational));
        }
    }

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

    [RelayCommand]
    public void CopyRow(RenderedFrameItem? item)
    {
        if (item is null)
        {
            return;
        }

        _dialogService.CopyTextToClipboard(item.FormatForCopy(ShowTimestamps));
    }

    [RelayCommand]
    public void CopyVisible()
    {
        if (Items.Count == 0)
        {
            return;
        }

        var sb = new StringBuilder(Items.Count * 48);
        for (var i = 0; i < Items.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.Append(Items[i].FormatForCopy(ShowTimestamps));
        }

        _dialogService.CopyTextToClipboard(sb.ToString());
    }

    [RelayCommand]
    public void DismissGarbledHint()
    {
        _garbledHintDismissed = true;
        ShowGarbledHint = false;
    }

    [RelayCommand]
    public void SetDelimiterPreset(string? preset)
    {
        if (!string.IsNullOrEmpty(preset))
        {
            FramingDelimiterText = preset;
        }
    }

    public void Receive(ClearViewportMessage message) => _dispatcher.Enqueue(ClearViewport);

    public void Receive(TogglePauseScrollMessage message) => _dispatcher.Enqueue(TogglePauseScroll);

    public void Receive(FocusSearchMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            IsSearchOpen = true;
            FocusSearchBoxRequested?.Invoke(this, EventArgs.Empty);
        });

    public void Receive(ZoomViewportMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            _workspace.UpdateDisplayOptions(d => d with
            {
                FontSize = message.Reset ? 13.0 : Math.Clamp(d.FontSize + message.DeltaPoints, 10.0, 24.0),
            });
        });

    public void Receive(BufferCapacityChangedMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            if (Items.Count > message.MaxBufferedFrames)
            {
                _ = ReprojectAllInBackgroundAsync();
            }
        });

    public void Receive(SyncFramingOptionsMessage message) =>
        _dispatcher.Enqueue(SyncFromSessionFraming);

    partial void OnSelectedEncodingChanged(EncodingOptionItem value)
    {
        if (!_isInitializing && value is not null && _workspace.DisplayOptions.Encoding != value.Kind)
        {
            _workspace.UpdateDisplayOptions(d => d with { Encoding = value.Kind });
        }
    }

    partial void OnSelectedFramingModeChanged(FramingModeOptionItem value)
    {
        OnPropertyChanged(nameof(IsDelimiterMode));
        OnPropertyChanged(nameof(IsFramingTimeoutVisible));

        if (!_isInitializing && value is not null)
        {
            var current = _workspace.Session.FramingOptions;
            var prevInit = _isInitializing;
            _isInitializing = true;
            try
            {
                FramingTimeoutMs = value.Mode == FramingMode.Delimiter
                    ? current.TextFallbackTimeoutMs
                    : current.IdleTimeoutMs;
            }
            finally
            {
                _isInitializing = prevInit;
            }

            ApplyFramingOptions();
        }
    }

    partial void OnFramingTimeoutMsChanged(double value)
    {
        if (!_isInitializing)
        {
            ApplyFramingOptions();
        }
    }

    partial void OnFramingDelimiterTextChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        if (DelimiterParser.TryParseDelimiterByte(value, out _))
        {
            FramingDelimiterError = string.Empty;
            OnPropertyChanged(nameof(HasFramingDelimiterError));
            ApplyFramingOptions();
        }
        else
        {
            FramingDelimiterError = _localization.GetString("ReceiveViewport_InvalidDelimiterError");
            OnPropertyChanged(nameof(HasFramingDelimiterError));
        }
    }

    partial void OnShowTimestampsChanged(bool value)
    {
        if (!_isInitializing && _workspace.DisplayOptions.ShowTimestamps != value)
        {
            _workspace.UpdateDisplayOptions(d => d with { ShowTimestamps = value });
        }
    }

    partial void OnShowTxFramesChanged(bool value)
    {
        if (!_isInitializing && _workspace.DisplayOptions.ShowTxFrames != value)
        {
            _workspace.UpdateDisplayOptions(d => d with { ShowTxFrames = value });
        }
    }

    partial void OnParseAnsiColorsChanged(bool value)
    {
        if (!_isInitializing && _workspace.DisplayOptions.ParseAnsiColors != value)
        {
            _workspace.UpdateDisplayOptions(d => d with { ParseAnsiColors = value });
        }
    }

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

    private void ApplyFramingOptions()
    {
        if (SelectedFramingMode is null)
        {
            return;
        }

        var current = _workspace.Session.FramingOptions;
        var rawMs = double.IsNaN(FramingTimeoutMs) ? 20.0 : FramingTimeoutMs;
        var clampedTimeout = Math.Clamp((int)Math.Round(rawMs), 5, 5000);
        var updated = SelectedFramingMode.Mode == FramingMode.Delimiter
            ? current with
            {
                Mode = FramingMode.Delimiter,
                TextFallbackTimeoutMs = clampedTimeout,
                DelimiterByte = DelimiterParser.TryParseDelimiterByte(FramingDelimiterText, out var parsedByte)
                    ? parsedByte
                    : current.DelimiterByte,
            }
            : current with
            {
                Mode = SelectedFramingMode.Mode,
                IdleTimeoutMs = clampedTimeout,
            };

        _workspace.Session.UpdateFraming(updated, _workspace.DisplayOptions.ViewMode);
    }

    private void SyncFromSessionFraming()
    {
        var current = _workspace.Session.FramingOptions;
        var prevInit = _isInitializing;
        _isInitializing = true;
        try
        {
            SelectedFramingMode = FramingModeOptions.FirstOrDefault(o => o.Mode == current.Mode) ?? FramingModeOptions[0];
            FramingTimeoutMs = current.Mode == FramingMode.Delimiter
                ? current.TextFallbackTimeoutMs
                : current.IdleTimeoutMs;
            FramingDelimiterText = DelimiterParser.FormatDelimiterByte(current.DelimiterByte);
            FramingDelimiterError = string.Empty;
        }
        finally
        {
            _isInitializing = prevInit;
        }

        OnPropertyChanged(nameof(IsDelimiterMode));
        OnPropertyChanged(nameof(IsFramingTimeoutVisible));
        OnPropertyChanged(nameof(HasFramingDelimiterError));
    }

    private void OnBatchTick(DispatcherQueueTimer sender, object args)
    {
        var store = _workspace.Session.Frames;
        var evicted = store.EvictedFrameCount;
        if (evicted > 0)
        {
            ShowTrimmedPill = true;
            TrimmedPillText = _localization.Format("ReceiveViewport_TrimmedPillFormat", evicted);
        }
        else if (ShowTrimmedPill)
        {
            ShowTrimmedPill = false;
        }

        if (IsScrollPaused)
        {
            var unread = (int)Math.Max(0, store.LatestSequenceId - _pumpEngine.LastRenderedSequenceId);
            if (unread != PendingNewCount)
            {
                PendingNewCount = unread;
                UpdateJumpToBottomText();
                OnPropertyChanged(nameof(ShowJumpToBottomPill));
            }

            return;
        }

        if (!PullDeltaFramesNow())
        {
            if (_workspace.Session.State == SessionState.Disconnected
                && !_workspace.IsLoopbackFloodRunning
                && store.LatestSequenceId == _pumpEngine.LastRenderedSequenceId)
            {
                _idleDisconnectedTicks++;
                if (_idleDisconnectedTicks >= IdleStopTickThreshold && _batchTimer is { IsRunning: true })
                {
                    _batchTimer.Stop();
                }
            }
            else
            {
                _idleDisconnectedTicks = 0;
            }
        }
    }

    private bool PullDeltaFramesNow(bool notifyScroll = true)
    {
        var store = _workspace.Session.Frames;
        var maxItems = Math.Max(500, _settingsStore.Current.MaxBufferedFrames);
        var tickResult = _pumpEngine.PullDelta(store, _workspace.DisplayOptions, _compiledFilter, _tickBuffer);
        if (!tickResult.WasReset && tickResult.AddedCount == 0)
        {
            return false;
        }

        _idleDisconnectedTicks = 0;

        if (tickResult.WasReset)
        {
            Items.ReplaceAll(_tickBuffer);
        }
        else if (_tickBuffer.Count > 0)
        {
            Items.AddRange(_tickBuffer, maxItems);
        }

        IsEmptyState = Items.Count == 0;
        UpdateGarbledDetection(tickResult.RawRxBytes, tickResult.EscapedRxBytes, tickResult.UnexpectedControlBytes);

        if (_compiledFilter.HasQuery && _compiledFilter.IsValid)
        {
            RebuildMatchIndices();
        }

        if (IsAnchored)
        {
            PendingNewCount += tickResult.AddedCount;
            UpdateJumpToBottomText();
        }
        else
        {
            PendingNewCount = 0;
        }

        if (notifyScroll)
        {
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
        }

        OnPropertyChanged(nameof(ShowJumpToBottomPill));
        return true;
    }

    private void UpdateGarbledDetection(int rawBytes, int escapedBytes, int controlBytes)
    {
        if (ViewMode != ReceiveViewMode.Text || _garbledHintDismissed || rawBytes <= 0)
        {
            return;
        }

        _garbledSampleRawBytes += rawBytes;
        _garbledSampleEscapedBytes += escapedBytes;
        _garbledSampleControlBytes += controlBytes;

        if (GarbledDataDetector.LooksLikeBaudMismatch(
            (int)Math.Min(int.MaxValue, _garbledSampleRawBytes),
            (int)Math.Min(int.MaxValue, _garbledSampleEscapedBytes),
            (int)Math.Min(int.MaxValue, _garbledSampleControlBytes)))
        {
            ShowGarbledHint = true;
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

                ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);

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

    private void UpdateJumpToBottomText()
    {
        JumpToBottomText = PendingNewCount > 0
            ? _localization.Format("ReceiveViewport_JumpToBottomFormat", PendingNewCount)
            : _localization.GetString("ReceiveViewport_JumpToBottomSimple");
    }

    private void SyncFromDisplayOptions(DisplayOptions options)
    {
        ViewMode = options.ViewMode;
        OnPropertyChanged(nameof(IsTextMode));
        OnPropertyChanged(nameof(IsHexMode));
        OnPropertyChanged(nameof(IsHexAsciiMode));
        OnPropertyChanged(nameof(ViewportHorizontalScrollBar));
        OnPropertyChanged(nameof(ViewportHorizontalScrollMode));

        var enc = EncodingOptions.FirstOrDefault(o => o.Kind == options.Encoding);
        if (enc is not null)
        {
            SelectedEncoding = enc;
        }

        ShowTimestamps = options.ShowTimestamps;
        ShowTxFrames = options.ShowTxFrames;
        ParseAnsiColors = options.ParseAnsiColors;
        ViewportFontSize = options.FontSize;

        if (options.ViewMode != ReceiveViewMode.Text)
        {
            ShowGarbledHint = false;
        }
    }

    private void OnWorkspaceDisplayOptionsChanged(object? sender, DisplayOptions options) =>
        _dispatcher.Enqueue(() =>
        {
            var needsReproject = ViewMode != options.ViewMode
                || SelectedEncoding.Kind != options.Encoding
                || ShowTimestamps != options.ShowTimestamps
                || ShowTxFrames != options.ShowTxFrames
                || ParseAnsiColors != options.ParseAnsiColors;

            SyncFromDisplayOptions(options);

            if (needsReproject)
            {
                _ = ReprojectAllInBackgroundAsync();
            }
        });

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(RefreshLocalizedStrings);

    private void RefreshLocalizedStrings()
    {
        GarbledHintTitle = _localization.GetString("ReceiveViewport_GarbledHintTitle");
        GarbledHintMessage = _localization.GetString("ReceiveViewport_GarbledHintMessage");
        UpdateJumpToBottomText();

        // Capture current mode BEFORE replacing ItemsSource: WinUI ComboBox TwoWay binding
        // synchronously pushes null into SelectedFramingMode when ItemsSource changes.
        var previousMode = SelectedFramingMode?.Mode ?? _workspace.Session.FramingOptions.Mode;
        var previousInit = _isInitializing;
        _isInitializing = true;
        try
        {
            FramingModeOptions = BuildFramingModeOptions();
            OnPropertyChanged(nameof(FramingModeOptions));
            SelectedFramingMode = FramingModeOptions.FirstOrDefault(o => o.Mode == previousMode) ?? FramingModeOptions[0];
        }
        finally
        {
            _isInitializing = previousInit;
        }
    }

    private FramingModeOptionItem[] BuildFramingModeOptions() =>
    [
        new FramingModeOptionItem { Mode = FramingMode.Auto, Label = _localization.GetString("ReceiveViewport_FramingAuto") },
        new FramingModeOptionItem { Mode = FramingMode.IdleTimeout, Label = _localization.GetString("ReceiveViewport_FramingTimeout") },
        new FramingModeOptionItem { Mode = FramingMode.Delimiter, Label = _localization.GetString("ReceiveViewport_FramingDelimiter") },
        new FramingModeOptionItem { Mode = FramingMode.Immediate, Label = _localization.GetString("ReceiveViewport_FramingImmediate") },
    ];

    public void Dispose()
    {
        if (_batchTimer is not null)
        {
            _batchTimer.Stop();
            _batchTimer.Tick -= OnBatchTick;
            _batchTimer = null;
        }

        if (_searchDebounceTimer is not null)
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Tick -= OnSearchDebounceTick;
            _searchDebounceTimer = null;
        }

        if (_reprojectCts is not null)
        {
            try
            {
                _reprojectCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore concurrent disposal.
            }

            _reprojectCts.Dispose();
            _reprojectCts = null;
        }

        _workspace.DisplayOptionsChanged -= OnWorkspaceDisplayOptionsChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.LoopbackFloodChanged -= OnLoopbackFloodChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(EnsureBatchTimerRunning);

    private void OnLoopbackFloodChanged(object? sender, bool isRunning) =>
        _dispatcher.Enqueue(EnsureBatchTimerRunning);

    private void EnsureBatchTimerRunning()
    {
        _idleDisconnectedTicks = 0;
        if (_batchTimer is { IsRunning: false })
        {
            _batchTimer.Start();
        }
    }
}
