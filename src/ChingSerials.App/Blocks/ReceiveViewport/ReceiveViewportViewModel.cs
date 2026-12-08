using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Dispatching;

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
    IRecipient<SyncFramingOptionsMessage>,
    IDisposable
{
    private const int BatchIntervalMs = 33;
    private const int SearchDebounceMs = 150;
    private const int ZoomPersistDebounceMs = 200;
    private const int IdleStopTickThreshold = 12;

    private readonly ITabWorkspaceBase _workspace;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly FrameBatchPumpEngine _pumpEngine = new();
    private readonly List<RenderedFrameItem> _tickBuffer = new(FrameBatchPumpEngine.DefaultMaxPullPerTick);
    private readonly List<DataFrame> _bgRawStaging = new(FrameBatchPumpEngine.DefaultMaxPullPerTick);
    private readonly List<RenderedFrameItem> _bgProjectedStaging = new(FrameBatchPumpEngine.DefaultMaxPullPerTick);
    private readonly LogMatchSequenceRing _matchSeqRing = new();

    private DispatcherQueue? _dispatcherQueue;
    private DispatcherQueueTimer? _batchTimer;
    private DispatcherQueueTimer? _searchDebounceTimer;
    private CancellationTokenSource? _reprojectCts;
    private Task _activeReprojectTask = Task.CompletedTask;
    private CancellationTokenSource? _zoomPersistCts;
    private Task _pendingZoomPersistTask = Task.CompletedTask;
    private double? _pendingZoomPersistSize;
    private CompiledSearchFilter _compiledFilter = CompiledSearchFilter.Empty;
    private bool _garbledHintDismissed;
    private long _garbledSampleRawBytes;
    private long _garbledSampleEscapedBytes;
    private long _garbledSampleControlBytes;
    private byte _lastBusChannelFilter;
    private long _activeMatchSequenceId;
    private int _projectionGeneration;
    private int _backgroundDeltaInFlight;
    private int _reprojectRequestSequence;
    private int _activeWrapReprojectId;
    private int _idleDisconnectedTicks;
    private long _lastEvictedFrameCount = -1;
    private bool _lastShowJumpToBottomPill;
    private bool _isBatchPumpActive;
    private bool _hasPendingSearchDebounce;
    private bool _isInitializing;
    private bool _disposed;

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
    public partial string ViewportFontFamily { get; set; }

    [ObservableProperty]
    public partial string ViewportFontSizeText { get; set; }

    [ObservableProperty]
    public partial string ViewportFontFamilyLabel { get; set; }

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
        ITabWorkspaceBase workspace,
        IAppSettingsStore settingsStore,
        ISettingsWindowService settingsWindowService,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        _workspace = workspace;
        _settingsStore = settingsStore;
        _settingsWindowService = settingsWindowService;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _messenger = messenger;

        Frames = new LogFrameBuffer();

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
            FramingDelimiterText = DelimiterParser.FormatDelimiterByte(_workspace.GetFramingOptions().DelimiterByte);
            FramingDelimiterError = string.Empty;
            ShowTimestamps = true;
            ShowTxFrames = true;
            ParseAnsiColors = true;
            ViewportFontSize = 13.0;
            ViewportFontFamily = string.Empty;
            ViewportFontSizeText = "13 pt";
            ViewportFontFamilyLabel = string.Empty;
            JumpToBottomText = string.Empty;
            SearchQuery = string.Empty;
            RegexErrorTooltip = string.Empty;
            MatchCountText = string.Empty;
            GarbledHintTitle = string.Empty;
            GarbledHintMessage = string.Empty;
            LineEndingHintTitle = string.Empty;
            LineEndingHintMessage = string.Empty;
            TrimmedPillText = string.Empty;
            IsEmptyState = true;
        }
        finally
        {
            _isInitializing = false;
        }

        _workspace.DisplayOptionsChanged += OnWorkspaceDisplayOptionsChanged;
        if (_workspace is ISessionWorkspace serial)
        {
            serial.Session.StateChanged += OnSessionStateChanged;
            serial.LoopbackFloodChanged += OnLoopbackFloodChanged;
            serial.SendLineEndingChanged += OnSessionSendLineEndingChanged;
        }
        else if (_workspace is IBusMonitorWorkspace bus)
        {
            bus.MonitorSession.StateChanged += OnBusMonitorStateChanged;
        }

        _settingsStore.Changed += OnAppSettingsChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        _messenger.Register<ClearViewportMessage>(this);
        _messenger.Register<TogglePauseScrollMessage>(this);
        _messenger.Register<FocusSearchMessage>(this);
        _messenger.Register<ZoomViewportMessage>(this);
        _messenger.Register<SyncFramingOptionsMessage>(this);
        _messenger.Register<BusChannelAliasesChangedMessage>(this);

        SyncFromDisplayOptions(_workspace.DisplayOptions);
        RefreshLocalizedStrings();
    }

    public LogFrameBuffer Frames { get; }

    public EncodingOptionItem[] EncodingOptions { get; }

    public FramingModeOptionItem[] FramingModeOptions { get; private set; }

    public bool IsTextMode => ViewMode == ReceiveViewMode.Text;

    public bool IsHexMode => ViewMode == ReceiveViewMode.Hex;

    public bool IsHexAsciiMode => ViewMode == ReceiveViewMode.HexAscii;

    public bool WrapsPayload => ViewMode == ReceiveViewMode.Text;

    public CompiledSearchFilter CompiledSearchFilter => _compiledFilter;

    public int ActiveMatchRowIndex =>
        _activeMatchSequenceId > 0 && Frames.TryFindIndexBySequenceId(_activeMatchSequenceId, out var rowIndex)
            ? rowIndex
            : -1;

    public (string? ChannelAAlias, string? ChannelBAlias) GetChannelAliasesForRender() =>
        GetChannelAliases();

    public bool IsDelimiterMode => SelectedFramingMode?.Mode == FramingMode.Delimiter;

    public bool IsFramingTimeoutVisible => SelectedFramingMode?.Mode != FramingMode.Immediate;

    public bool HasFramingDelimiterError => !string.IsNullOrEmpty(FramingDelimiterError);

    public void StartBatchPump(DispatcherQueue dispatcherQueue)
    {
        if (_disposed)
        {
            return;
        }

        var resuming = _batchTimer is not null;
        _dispatcherQueue = dispatcherQueue;
        _isBatchPumpActive = true;
        _idleDisconnectedTicks = 0;

        if (_batchTimer is null)
        {
            _batchTimer = dispatcherQueue.CreateTimer();
            _batchTimer.Interval = TimeSpan.FromMilliseconds(BatchIntervalMs);
            _batchTimer.Tick += OnBatchTick;

            _searchDebounceTimer = dispatcherQueue.CreateTimer();
            _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(SearchDebounceMs);
            _searchDebounceTimer.IsRepeating = false;
            _searchDebounceTimer.Tick += OnSearchDebounceTick;
        }

        if (!_batchTimer.IsRunning)
        {
            _batchTimer.Start();
        }

        if (resuming && !IsScrollPaused)
        {
            PullDeltaFramesNow();
        }

        if (_hasPendingSearchDebounce && _searchDebounceTimer is { IsRunning: false })
        {
            _searchDebounceTimer.Start();
        }
    }

    public void PauseBatchPump()
    {
        _isBatchPumpActive = false;
        _batchTimer?.Stop();
        _searchDebounceTimer?.Stop();
    }

    internal bool IsWrapReprojectInFlight => Volatile.Read(ref _activeWrapReprojectId) != 0;

    internal Task ActiveReprojectTask => _activeReprojectTask;

    private void OnBatchTick(DispatcherQueueTimer sender, object args) => ProcessBatchTick();

    internal void ProcessBatchTick()
    {
        var store = _workspace.Frames;
        var evicted = store.EvictedFrameCount;
        if (evicted != _lastEvictedFrameCount)
        {
            _lastEvictedFrameCount = evicted;
            if (evicted > 0)
            {
                ShowTrimmedPill = true;
                TrimmedPillText = _localization.Format("ReceiveViewport_TrimmedPillFormat", evicted);
            }
            else if (ShowTrimmedPill)
            {
                ShowTrimmedPill = false;
            }
        }

        if (IsScrollPaused)
        {
            var unread = (int)Math.Max(0, store.LatestSequenceId - _pumpEngine.LastRenderedSequenceId);
            if (unread != PendingNewCount)
            {
                PendingNewCount = unread;
                UpdateJumpToBottomText();
                NotifyShowJumpToBottomPillIfChanged();
            }

            return;
        }

        // Only serialize live incremental deltas with each other; user search/display reprojects
        // run concurrently and reconcile via _projectionGeneration so live streaming never stalls.
        if (Volatile.Read(ref _backgroundDeltaInFlight) != 0)
        {
            return;
        }

        if (TryScheduleBackgroundDeltaPull())
        {
            _idleDisconnectedTicks = 0;
            return;
        }

        if (_workspace.IsTabIdle()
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

    private bool TryScheduleBackgroundDeltaPull()
    {
        var store = _workspace.Frames;
        if (!_pumpEngine.TryCopyIncrementalRawFrames(
            store,
            _bgRawStaging,
            FrameBatchPumpEngine.DefaultMaxPullPerTick,
            out var needsSyncReset,
            out var storeCount))
        {
            if (needsSyncReset)
            {
                if (storeCount == 0)
                {
                    // Store was cleared externally: fast O(1) empty reset on UI thread.
                    return PullDeltaFramesNow();
                }

                // Ring buffer wrapped under extreme burst traffic: snapshot + project off the UI
                // thread without cancelling an already-running wrap catch-up (and never spin while paused).
                if (!IsScrollPaused && Volatile.Read(ref _activeWrapReprojectId) == 0)
                {
                    StartBackgroundReproject(clearSelection: false, isWrapCatchUp: true);
                }

                return true;
            }

            return false;
        }

        var generation = _projectionGeneration;
        var display = _workspace.DisplayOptions;
        var filter = _compiledFilter;
        var (channelAAlias, channelBAlias) = GetChannelAliases();
        var lastSeq = _bgRawStaging[^1].SequenceId;
        var queue = _dispatcherQueue;
        if (Interlocked.CompareExchange(ref _backgroundDeltaInFlight, 1, 0) != 0)
        {
            return true;
        }

        Task.Run(() =>
        {
            try
            {
                var tickResult = FrameBatchPumpEngine.ProjectRawBatch(
                    _bgRawStaging,
                    display,
                    filter,
                    _bgProjectedStaging,
                    channelAAlias,
                    channelBAlias);

                void CompleteOnUi()
                {
                    if (_disposed || generation != _projectionGeneration || IsScrollPaused)
                    {
                        Volatile.Write(ref _backgroundDeltaInFlight, 0);
                        return;
                    }

                    ObserveLineEndingFrames(_bgRawStaging);
                    _pumpEngine.ResetCursor(lastSeq, storeCount);
                    ApplyProjectedDeltaOnUiThread(tickResult, _bgProjectedStaging, notifyScroll: true);
                    Volatile.Write(ref _backgroundDeltaInFlight, 0);
                }

                if (queue is not null)
                {
                    if (!queue.TryEnqueue(CompleteOnUi))
                    {
                        Volatile.Write(ref _backgroundDeltaInFlight, 0);
                    }
                }
                else
                {
                    _dispatcher.Enqueue(CompleteOnUi);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"[ChingSerials.App] Background frame projection failed: {ex.Message}");
                Volatile.Write(ref _backgroundDeltaInFlight, 0);
            }
        }).Forget();

        return true;
    }

    private bool PullDeltaFramesNow(bool notifyScroll = true)
    {
        // Invalidate any in-flight background batch so synchronous pulls remain strictly ordered.
        if (Volatile.Read(ref _backgroundDeltaInFlight) != 0)
        {
            _projectionGeneration++;
        }

        var store = _workspace.Frames;
        if (_pumpEngine.NeedsWrapReset(store))
        {
            // Never project a 10k-100k wrapped snapshot synchronously on the UI thread (including on
            // JumpToBottom / TogglePauseScroll / tab resume); hand off to the background reprojector.
            _idleDisconnectedTicks = 0;
            if (!IsScrollPaused && Volatile.Read(ref _activeWrapReprojectId) == 0)
            {
                StartBackgroundReproject(clearSelection: false, isWrapCatchUp: true);
            }

            return true;
        }

        var (channelAAlias, channelBAlias) = GetChannelAliases();
        var tickResult = _pumpEngine.PullDelta(
            store,
            _workspace.DisplayOptions,
            _compiledFilter,
            _tickBuffer,
            FrameBatchPumpEngine.DefaultMaxPullPerTick,
            channelAAlias,
            channelBAlias,
            allowSyncWrapReset: false);

        // If the ring wrapped between NeedsWrapReset and CopySince (TOCTOU), PullDelta signals
        // WasReset without calling SnapshotAll(); route to background wrap reprojection instead.
        if (tickResult.WasReset && store.Count > 0)
        {
            _idleDisconnectedTicks = 0;
            if (!IsScrollPaused && Volatile.Read(ref _activeWrapReprojectId) == 0)
            {
                StartBackgroundReproject(clearSelection: false, isWrapCatchUp: true);
            }

            return true;
        }

        if (tickResult.RawRxBytes > 0)
        {
            UpdateGarbledDetection(tickResult.RawRxBytes, tickResult.EscapedRxBytes, tickResult.UnexpectedControlBytes);
        }

        if (!tickResult.WasReset && _pumpEngine.LastPulledRawFrames.Count > 0)
        {
            ObserveLineEndingFrames(_pumpEngine.LastPulledRawFrames);
        }

        if (!tickResult.WasReset && tickResult.AddedCount == 0)
        {
            return false;
        }

        _idleDisconnectedTicks = 0;
        ApplyProjectedDeltaOnUiThread(tickResult, _tickBuffer, notifyScroll, garbledAlreadyUpdated: true);
        return true;
    }

    private void ApplyProjectedDeltaOnUiThread(
        FrameBatchTickResult tickResult,
        List<RenderedFrameItem> items,
        bool notifyScroll,
        bool garbledAlreadyUpdated = false)
    {
        if (!garbledAlreadyUpdated && tickResult.RawRxBytes > 0)
        {
            UpdateGarbledDetection(tickResult.RawRxBytes, tickResult.EscapedRxBytes, tickResult.UnexpectedControlBytes);
        }

        if (!tickResult.WasReset && items.Count == 0)
        {
            return;
        }

        var maxItems = Math.Max(500, _settingsStore.Current.MaxBufferedFrames);
        var evictedCount = 0;
        var addedCount = 0;
        if (tickResult.WasReset)
        {
            Frames.ReplaceAll(items);
            RebuildMatchIndices();
        }
        else if (items.Count > 0)
        {
            evictedCount = Frames.AppendRange(items, maxItems);
            addedCount = items.Count;
            UpdateMatchRingIncremental(items, evictedCount);
        }

        IsEmptyState = Frames.IsEmpty;

        if (notifyScroll && IsAnchored)
        {
            PendingNewCount += tickResult.AddedCount;
            UpdateJumpToBottomText();
        }
        else
        {
            PendingNewCount = 0;
        }

        if (tickResult.WasReset)
        {
            BufferReplaced?.Invoke(this, false);
        }
        else if (addedCount > 0 || evictedCount > 0)
        {
            FramesAppended?.Invoke(this, (addedCount, evictedCount));
        }

        NotifyShowJumpToBottomPillIfChanged();
    }

    private void NotifyShowJumpToBottomPillIfChanged()
    {
        var current = ShowJumpToBottomPill;
        if (current != _lastShowJumpToBottomPill)
        {
            _lastShowJumpToBottomPill = current;
            OnPropertyChanged(nameof(ShowJumpToBottomPill));
        }
    }

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(RefreshLocalizedStrings);

    private void RefreshLocalizedStrings()
    {
        GarbledHintTitle = _localization.GetString("ReceiveViewport_GarbledHintTitle");
        GarbledHintMessage = _localization.GetString("ReceiveViewport_GarbledHintMessage");
        RefreshLineEndingHintText();
        _lastEvictedFrameCount = -1;
        if (_workspace.Frames.EvictedFrameCount is > 0 and var evicted)
        {
            _lastEvictedFrameCount = evicted;
            TrimmedPillText = _localization.Format("ReceiveViewport_TrimmedPillFormat", evicted);
        }

        UpdateJumpToBottomText();
        UpdateFontReadouts();

        // Capture current mode BEFORE replacing ItemsSource: WinUI ComboBox TwoWay binding
        // synchronously pushes null into SelectedFramingMode when ItemsSource changes.
        var previousMode = SelectedFramingMode?.Mode ?? _workspace.GetFramingOptions().Mode;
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var batchTimer = _batchTimer;
        _batchTimer = null;
        var searchTimer = _searchDebounceTimer;
        _searchDebounceTimer = null;

        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            StopAndDetachTimer(batchTimer, OnBatchTick);
            StopAndDetachTimer(searchTimer, OnSearchDebounceTick);
        }
        else
        {
            _dispatcher.Enqueue(() =>
            {
                StopAndDetachTimer(batchTimer, OnBatchTick);
                StopAndDetachTimer(searchTimer, OnSearchDebounceTick);
            });
        }

        CancelPendingReproject();
        CancelPendingZoomPersistCts();

        _workspace.DisplayOptionsChanged -= OnWorkspaceDisplayOptionsChanged;
        if (_workspace is ISessionWorkspace serial)
        {
            serial.Session.StateChanged -= OnSessionStateChanged;
            serial.LoopbackFloodChanged -= OnLoopbackFloodChanged;
            serial.SendLineEndingChanged -= OnSessionSendLineEndingChanged;
        }
        else if (_workspace is IBusMonitorWorkspace bus)
        {
            bus.MonitorSession.StateChanged -= OnBusMonitorStateChanged;
        }

        _settingsStore.Changed -= OnAppSettingsChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _messenger.UnregisterAll(this);
    }

    private void OnAppSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed && Frames.Count > settings.MaxBufferedFrames)
            {
                StartBackgroundReproject(clearSelection: false, isWrapCatchUp: false);
            }
        });

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                if (e.NewState == SessionState.Connected)
                {
                    ResetLineEndingHintState(resetWatermark: false);
                }

                EnsureBatchTimerRunning();
            }
        });

    private void OnLoopbackFloodChanged(object? sender, bool isRunning) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                EnsureBatchTimerRunning();
            }
        });

    private void OnBusMonitorStateChanged(object? sender, BusMonitorStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                EnsureBatchTimerRunning();
            }
        });

    private (string? A, string? B) GetChannelAliases() =>
        _workspace is IBusMonitorWorkspace bus
            ? (bus.MonitorSession.AliasA, bus.MonitorSession.AliasB)
            : (null, null);

    private void CancelPendingReproject()
    {
        Volatile.Write(ref _activeWrapReprojectId, 0);
        var previous = _reprojectCts;
        _reprojectCts = null;
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore concurrent disposal.
            }

            previous.Dispose();
        }
    }

    private void EnsureBatchTimerRunning()
    {
        _idleDisconnectedTicks = 0;
        if (_isBatchPumpActive && !_disposed && _batchTimer is { IsRunning: false })
        {
            _batchTimer.Start();
        }
    }

    private static void StopAndDetachTimer(
        DispatcherQueueTimer? timer,
        Windows.Foundation.TypedEventHandler<DispatcherQueueTimer, object> handler)
    {
        if (timer is not null)
        {
            timer.Stop();
            timer.Tick -= handler;
        }
    }
}
