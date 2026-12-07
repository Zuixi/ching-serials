using System.ComponentModel;
using System.Diagnostics;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

/// <summary>
/// High-performance Win2D Direct2D/DirectWrite virtual log viewport hosting a single
/// <c>CanvasSwapChainPanel</c>, native WinUI scrollbars, and a pooled hover-copy overlay.
/// Replaces <c>ItemsRepeater</c> + <c>ScrollView</c> per ADR-0016.
/// </summary>
public sealed partial class LogCanvasControl : UserControl, INotifyPropertyChanged, IDisposable
{
    private const double StickyThresholdLineFactor = 2.5;
    private const int DragAutoScrollIntervalMs = 33;
    private const int ResizeSettleMs = 45;
    private const int DeferredWrapRebuildThreshold = 2_000;

    private readonly LogCanvasRenderer _renderer = new();
    private readonly LogRowHeightIndex _heights = new();
    private readonly LogMaxWidthWindow _maxWidthWindow = new();
    private readonly LogViewportScrollState _scroll = new();
    private readonly LogTextSelectionModel _selection = new();
    private readonly InputSystemCursor _iBeamCursor = InputSystemCursor.Create(InputSystemCursorShape.IBeam);

    private LogFrameBuffer _buffer = new();
    private CompiledSearchFilter _searchFilter = CompiledSearchFilter.Empty;
    private LogCanvasThemePalette _palette;
    private LogColumnLayoutMetrics _metrics;
    private XamlRoot? _subscribedXamlRoot;
    private DispatcherQueueTimer? _dragScrollTimer;
    private DispatcherQueueTimer? _resizeSettleTimer;
    private CancellationTokenSource? _heightRebuildCts;
    private int _heightRebuildGeneration;

    private double _fontSize = 13.0;
    private string _fontFamily = string.Empty;
    private bool _showTimestamps = true;
    private bool _isBusMonitor;
    private bool _wrapsPayload = true;
    private string? _channelAAlias;
    private string? _channelBAlias;
    private int _activeMatchRowIndex = -1;
    private long _hoveredSequenceId;
    private long _focusedActionSequenceId;
    private long _lastAnchoredSequenceId;
    private double _lastAnchoredSubOffset;
    private bool _isActionFocused;
    private bool _showRowActions;
    private bool _renderScheduled;
    private bool _isLoaded;
    private bool _isDisposed;
    private bool _isSyncingScrollBars;
    private bool _isPointerSelecting;
    private bool _wasFollowingBeforePointerPress;
    // Tracks user-initiated drag-edge vertical scrolling only (never set by head-eviction adjustments).
    private bool _pointerPressDidDragScroll;
    private bool _hasPendingWrappedHeightRebuild;
    private Point _lastDragPoint;
    private long _lastClickTimestampMs;
    private Point _lastClickPoint;
    private int _clickStreak;

    public LogCanvasControl()
    {
        InitializeComponent();

        _palette = LogCanvasThemePalette.Resolve(this);
        _renderer.UpdateTypography(_fontSize, _fontFamily);
        _scroll.StateChanged += OnScrollFollowStateChanged;
        _scroll.StickyThreshold = _fontSize * StickyThresholdLineFactor;

        RecomputeColumnMetrics();

        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        ActualThemeChanged += OnControlThemeChanged;
        SurfaceHost.SizeChanged += OnSurfaceHostSizeChanged;
        PreviewKeyDown += OnControlPreviewKeyDown;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? FollowStateChanged;

    public event EventHandler<double>? ZoomDeltaRequested;

    public event EventHandler? ZoomResetRequested;

    public event EventHandler<string>? CopyTextRequested;

    public event EventHandler<RenderedFrameItem>? CopyRowRequested;

    public event EventHandler? ClearRequested;

    public LogScrollFollowState FollowState => _scroll.State;

    public bool HasSelection => _selection.HasSelection;

    public bool ShowRowActions
    {
        get => _showRowActions;
        private set
        {
            if (_showRowActions != value)
            {
                _showRowActions = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowRowActions)));
            }
        }
    }

    internal LogFrameBuffer Buffer => _buffer;

    internal LogTextSelectionModel Selection => _selection;

    internal bool ShowTimestamps => _showTimestamps;

    public void BindBuffer(LogFrameBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        _buffer = buffer;
        RebuildAllRowHeights(preserveAnchor: false);
        RequestRender();
    }

    public void UpdateDisplayConfiguration(
        double fontSize,
        string fontFamily,
        bool showTimestamps,
        bool isBusMonitor,
        bool wrapsPayload,
        string? channelAAlias,
        string? channelBAlias)
    {
        var previousLineHeight = _renderer.LineHeight;
        var previousCharAdvance = _renderer.CharAdvance;
        var onlyTypographyChanged = _showTimestamps == showTimestamps
            && _isBusMonitor == isBusMonitor
            && _wrapsPayload == wrapsPayload
            && string.Equals(_channelAAlias, channelAAlias, StringComparison.Ordinal)
            && string.Equals(_channelBAlias, channelBAlias, StringComparison.Ordinal);

        var typographyChanged = _renderer.UpdateTypography(fontSize, fontFamily);
        var layoutChanged = typographyChanged || !onlyTypographyChanged;

        _fontSize = fontSize;
        _fontFamily = fontFamily;
        _showTimestamps = showTimestamps;
        _isBusMonitor = isBusMonitor;
        _wrapsPayload = wrapsPayload;
        _channelAAlias = channelAAlias;
        _channelBAlias = channelBAlias;
        _scroll.StickyThreshold = Math.Max(24.0, fontSize * StickyThresholdLineFactor);

        HorizontalScrollBar.Visibility = wrapsPayload ? Visibility.Collapsed : Visibility.Visible;
        if (wrapsPayload)
        {
            _maxWidthWindow.Clear();
            _scroll.SetMaxContentWidth(0.0);
        }

        if (!layoutChanged)
        {
            return;
        }

        RecomputeColumnMetrics();

        // Non-wrapping modes (HEX / HEX+ASCII) never change line counts on zoom:
        // scale all 100,000+ rows in strict O(1) via the height index's affine transform.
        if (!wrapsPayload && onlyTypographyChanged && typographyChanged && _heights.Count == _buffer.Count)
        {
            ApplyInstantAffineZoomScale(previousLineHeight, previousCharAdvance);
            RequestRender();
            return;
        }

        if (wrapsPayload && _buffer.Count > DeferredWrapRebuildThreshold && _heights.Count == _buffer.Count)
        {
            if (typographyChanged)
            {
                ApplyInstantAffineZoomScale(previousLineHeight, previousCharAdvance);
            }

            ScheduleDeferredHeightRebuild();
            RequestRender();
            return;
        }

        RebuildAllRowHeights(preserveAnchor: true);
        RequestRender();
    }

    public void UpdateSearchState(CompiledSearchFilter filter, int activeMatchRowIndex)
    {
        _searchFilter = filter ?? CompiledSearchFilter.Empty;
        _activeMatchRowIndex = activeMatchRowIndex;
        RequestRender();
    }

    public void SetFrozen(bool frozen)
    {
        _scroll.SetFrozen(frozen);
        SyncScrollBars();
        RequestRender();
    }

    public void JumpToBottom()
    {
        _scroll.JumpToBottom();
        SyncScrollBars();
        RequestRender();
    }

    public void ScrollToRowIndex(int index)
    {
        if (index < 0 || index >= _heights.Count)
        {
            return;
        }

        var rowTop = _heights.GetRowTopY(index);
        var rowHeight = _heights.GetHeight(index);
        _scroll.ScrollRowIntoView(rowTop, rowHeight);
        SyncScrollBars();
        RequestRender();
    }

    public void NotifyFramesAppended(int addedCount, int evictedCount)
    {
        if (addedCount <= 0 && evictedCount <= 0)
        {
            return;
        }

        var evictedHeight = evictedCount > 0 ? _heights.EvictHead(evictedCount) : 0.0;
        if (evictedCount > 0)
        {
            if (_buffer.IsEmpty)
            {
                _maxWidthWindow.Clear();
            }
            else
            {
                _maxWidthWindow.EvictOlderThan(_buffer.FirstSequenceId);
            }
        }

        var expectedNewRows = Math.Max(0, _buffer.Count - _heights.Count);
        var startIdx = _heights.Count;

        if (expectedNewRows > 0 && startIdx <= _buffer.Count)
        {
            for (var i = startIdx; i < _buffer.Count; i++)
            {
                var item = _buffer[i];
                _heights.Append(EstimateRowHeight(item));

                if (!item.WrapsPayload)
                {
                    _maxWidthWindow.Push(item.SequenceId, EstimateTotalRowWidth(item));
                }
            }
        }

        if (_heights.Count != _buffer.Count)
        {
            Trace.TraceWarning(
                $"[ChingSerials.App] Self-healing height index after append: buffer={_buffer.Count}, heights={_heights.Count}.");
            RebuildAllRowHeights(preserveAnchor: false);
            RequestRender();
            return;
        }

        if (evictedCount > 0)
        {
            _selection.OnHeadEvicted(_buffer.FirstSequenceId, _buffer.IsEmpty);
        }

        if (!_wrapsPayload)
        {
            _scroll.SetMaxContentWidth(_maxWidthWindow.CurrentMaxWidth);
        }

        _scroll.OnContentChanged(_heights.TotalHeight, evictedHeight);
        CaptureViewportAnchor();
        SyncScrollBars();
        UpdateHoverCopyOverlay();
        RequestRender();
    }

    public void NotifyBufferReplaced(bool clearSelection)
    {
        if (clearSelection || _buffer.IsEmpty)
        {
            _selection.Clear();
        }
        else
        {
            _selection.OnHeadEvicted(_buffer.FirstSequenceId, _buffer.IsEmpty);
        }

        _hoveredSequenceId = 0;
        _focusedActionSequenceId = 0;

        var savedAnchorSeq = !_scroll.IsFollowing ? _lastAnchoredSequenceId : 0;
        var savedAnchorSubOffset = _lastAnchoredSubOffset;

        if (_buffer.IsEmpty)
        {
            CancelPendingHeightRebuild();
            _heights.Clear();
            _maxWidthWindow.Clear();
            _renderer.InvalidateLayouts();
            _scroll.Reset();
            _lastAnchoredSequenceId = 0;
            _lastAnchoredSubOffset = 0.0;
            SyncScrollBars();
            UpdateHoverCopyOverlay();
            RequestRender();
            return;
        }

        if (_buffer.Count > DeferredWrapRebuildThreshold)
        {
            // Seed uniform placeholder heights in O(N/256) (~0.15 ms for 100k rows) so the UI thread
            // renders the anchored viewport immediately with zero stall, while exact heights & widths
            // compute asynchronously on a background worker.
            CancelPendingHeightRebuild();
            _heights.ReplaceAllUniform(_buffer.Count, _metrics.LineHeight + _metrics.RowVerticalPadding);
            _maxWidthWindow.Clear();
            _renderer.InvalidateLayouts();
            _scroll.SetMaxContentWidth(0.0);
            _scroll.OnContentChanged(_heights.TotalHeight);
            RestoreScrollAnchorBySequenceId(savedAnchorSeq, savedAnchorSubOffset);
            SyncScrollBars();
            UpdateHoverCopyOverlay();
            RequestRender();

            StartAsyncHeightRebuild(savedAnchorSeq, savedAnchorSubOffset);
            return;
        }

        RebuildAllRowHeights(
            preserveAnchor: savedAnchorSeq > 0,
            explicitAnchorSeq: savedAnchorSeq,
            explicitAnchorSubOffset: savedAnchorSubOffset);
        RequestRender();
    }

    public void NotifyBufferCleared()
    {
        CancelPendingHeightRebuild();
        _selection.Clear();
        _hoveredSequenceId = 0;
        _focusedActionSequenceId = 0;
        _lastAnchoredSequenceId = 0;
        _lastAnchoredSubOffset = 0.0;
        _activeMatchRowIndex = -1;
        _heights.Clear();
        _maxWidthWindow.Clear();
        _renderer.InvalidateLayouts();
        _scroll.Reset();
        SyncScrollBars();
        UpdateHoverCopyOverlay();
        RequestRender();
    }

    public bool CopySelection(bool includeMetadata, bool showTimestampsForFullRows)
    {
        if (!_selection.HasSelection)
        {
            return false;
        }

        var text = _selection.ExtractSelectedText(
            _buffer,
            includeMetadata,
            showTimestampsForFullRows,
            columnSliceExtractor: (item, minX, maxX) =>
                _renderer.ExtractColumnSlice(item, _metrics, _palette, minX, maxX));

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        CopyTextRequested?.Invoke(this, text);
        return true;
    }

    public void SelectAll()
    {
        _selection.SelectAll(_buffer);
        RaiseSelectionChangedAutomationEvent();
        RequestRender();
    }

    public void ClearSelection()
    {
        if (_selection.HasSelection)
        {
            _selection.Clear();
            RaiseSelectionChangedAutomationEvent();
            RequestRender();
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new LogCanvasAutomationPeer(this);

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _isLoaded = false;
        _renderScheduled = false;

        CancelPendingHeightRebuild();
        _renderer.DeviceLost -= OnRendererDeviceLost;
        _scroll.StateChanged -= OnScrollFollowStateChanged;

        if (DispatcherQueue is null || DispatcherQueue.HasThreadAccess)
        {
            Loaded -= OnControlLoaded;
            Unloaded -= OnControlUnloaded;
            ActualThemeChanged -= OnControlThemeChanged;
            SurfaceHost.SizeChanged -= OnSurfaceHostSizeChanged;
            PreviewKeyDown -= OnControlPreviewKeyDown;

            DisposeTimers();
            DetachXamlRoot();
            SwapChainPanel.SwapChain = null;
            _renderer.Dispose();
            _iBeamCursor.Dispose();
        }
        else
        {
            // Detach shared CanvasDevice.DeviceLost immediately, then unbind SwapChainPanel
            // before disposing the swap chain on the UI thread.
            _renderer.Detach();
            DispatcherQueue.TryEnqueue(() =>
            {
                DisposeTimers();
                DetachXamlRoot();
                SwapChainPanel.SwapChain = null;
                _renderer.Dispose();
                _iBeamCursor.Dispose();
            });
        }
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _isLoaded = true;
        _palette = LogCanvasThemePalette.Resolve(this);
        _renderer.DeviceLost -= OnRendererDeviceLost;
        _renderer.DeviceLost += OnRendererDeviceLost;
        AttachXamlRoot();
        EnsureTimers();

        SyncSurfaceGeometry(immediateSwapChain: true, deferWrappedRebuild: false);
        RequestRender();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _isPointerSelecting = false;
        _wasFollowingBeforePointerPress = false;
        _pointerPressDidDragScroll = false;
        _hasPendingWrappedHeightRebuild = false;
        _renderScheduled = false;
        CancelPendingHeightRebuild();
        StopTimers();
        DetachXamlRoot();
        ClearHoverState();

        // Re-entrantly detach GPU swap chain, cached layouts, formats, and the process-global
        // CanvasDevice.DeviceLost subscription so inactive or closed tabs hold zero strong refs.
        _renderer.DeviceLost -= OnRendererDeviceLost;
        SwapChainPanel.SwapChain = null;
        _renderer.Detach();
    }

    private void OnControlThemeChanged(FrameworkElement sender, object args)
    {
        if (_isDisposed)
        {
            return;
        }

        _palette = LogCanvasThemePalette.Resolve(this);
        _renderer.InvalidateLayouts();
        RequestRender();
    }

    private void OnRendererDeviceLost(object? sender, EventArgs e)
    {
        if (!_isLoaded || _isDisposed)
        {
            return;
        }

        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_isLoaded || _isDisposed)
            {
                return;
            }

            SwapChainPanel.SwapChain = null;
            SyncSurfaceGeometry(immediateSwapChain: true, deferWrappedRebuild: false);
            RequestRender();
        });
    }

    private void OnScrollFollowStateChanged(object? sender, EventArgs e) =>
        FollowStateChanged?.Invoke(this, EventArgs.Empty);

    private void OnHoverCopyClicked(object sender, RoutedEventArgs e)
    {
        var targetSeq = _hoveredSequenceId != 0 ? _hoveredSequenceId : _focusedActionSequenceId;
        if (targetSeq != 0 && _buffer.TryFindIndexBySequenceId(targetSeq, out var index))
        {
            CopyRowRequested?.Invoke(this, _buffer[index]);
        }
    }

    private void OnHoverCopyGotFocus(object sender, RoutedEventArgs e)
    {
        _isActionFocused = true;
        if (_focusedActionSequenceId == 0 && _hoveredSequenceId != 0)
        {
            _focusedActionSequenceId = _hoveredSequenceId;
        }
        else if (_focusedActionSequenceId == 0 && _buffer.Count > 0)
        {
            var topIdx = _heights.FindRowAtY(_scroll.VerticalOffset, out _);
            if (topIdx >= 0 && topIdx < _buffer.Count)
            {
                _focusedActionSequenceId = _buffer[topIdx].SequenceId;
            }
        }

        UpdateHoverCopyOverlay();
    }

    private void OnHoverCopyLostFocus(object sender, RoutedEventArgs e)
    {
        _isActionFocused = false;
        _focusedActionSequenceId = 0;
        UpdateHoverCopyOverlay();
    }

    private void RequestRender()
    {
        if (!_isLoaded || _isDisposed || _renderScheduled)
        {
            return;
        }

        _renderScheduled = true;
        if (DispatcherQueue is null || !DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, RenderNow))
        {
            _renderScheduled = false;
        }
    }

    private void RenderNow()
    {
        _renderScheduled = false;
        if (!_isLoaded || _isDisposed)
        {
            return;
        }

        var width = SurfaceHost.ActualWidth;
        var height = SurfaceHost.ActualHeight;
        if (width < 1.0 || height < 1.0)
        {
            return;
        }

        if (_renderer.SwapChain is null)
        {
            var scale = (float)(XamlRoot?.RasterizationScale ?? 1.0);
            if (_renderer.EnsureSwapChain((float)width, (float)height, 96f * Math.Clamp(scale, 0.5f, 5.0f))
                && !ReferenceEquals(SwapChainPanel.SwapChain, _renderer.SwapChain))
            {
                SwapChainPanel.SwapChain = _renderer.SwapChain;
            }
        }

        if (_heights.Count != _buffer.Count)
        {
            Trace.TraceWarning(
                $"[ChingSerials.App] Self-healing viewport height desync before draw: buffer={_buffer.Count}, heights={_heights.Count}.");
            RebuildAllRowHeights(preserveAnchor: false);
        }

        var refined = _renderer.DrawFrame(
            _buffer,
            _heights,
            _scroll,
            _selection,
            _metrics,
            _palette,
            _searchFilter,
            _hoveredSequenceId,
            _activeMatchRowIndex,
            out var maxObservedRowSeq,
            out var maxObservedWidth,
            out var needsFollowUpRender);

        CaptureViewportAnchor();

        var scrollBarsNeedSync = false;
        if (!_wrapsPayload && maxObservedRowSeq > 0 && maxObservedWidth > _maxWidthWindow.CurrentMaxWidth)
        {
            _maxWidthWindow.PromoteMeasuredWidth(maxObservedRowSeq, maxObservedWidth);
            _scroll.SetMaxContentWidth(_maxWidthWindow.CurrentMaxWidth);
            scrollBarsNeedSync = true;
        }

        if (refined)
        {
            scrollBarsNeedSync = true;
            UpdateHoverCopyOverlay();
        }

        if (scrollBarsNeedSync)
        {
            SyncScrollBars();
        }

        if (needsFollowUpRender)
        {
            RequestRender();
        }
    }
}
