using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

public sealed partial class LogCanvasControl
{
    private void OnSurfaceHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isLoaded || _isDisposed)
        {
            return;
        }

        // Resize the GPU swap chain immediately so dragging splitters or windows stays crisp
        // with zero stretching; defer only large wrapped-buffer off-screen height re-estimation.
        SyncSurfaceGeometry(
            immediateSwapChain: true,
            deferWrappedRebuild: _wrapsPayload && _buffer.Count > DeferredWrapRebuildThreshold);

        RequestRender();
    }

    private void OnResizeSettleTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (!_isLoaded || _isDisposed || !_rebuildPolicy.HasPendingDeferredTimer)
        {
            return;
        }

        _rebuildPolicy.MarkDeferredTimerFired();
        if (_buffer.Count > DeferredWrapRebuildThreshold)
        {
            StartAsyncHeightRebuild();
        }
        else
        {
            RebuildAllRowHeights(preserveAnchor: true, invalidateLayouts: false);
            RequestRender();
        }
    }

    private void OnVerticalScrollBarScroll(object sender, ScrollEventArgs e)
    {
        if (_isSyncingScrollBars)
        {
            return;
        }

        if (e.ScrollEventType is ScrollEventType.EndScroll or ScrollEventType.ThumbPosition)
        {
            _scroll.OnThumbDragEnded(e.NewValue);
        }
        else
        {
            var isThumbTrack = e.ScrollEventType == ScrollEventType.ThumbTrack;
            _scroll.OnUserScrollVerticalTo(e.NewValue, isDraggingThumb: isThumbTrack);
        }

        SyncScrollBars();
        UpdateHoverCopyOverlay();
        RequestRender();
    }

    private void OnHorizontalScrollBarScroll(object sender, ScrollEventArgs e)
    {
        if (_isSyncingScrollBars)
        {
            return;
        }

        _scroll.OnUserScrollHorizontal(e.NewValue);
        SyncScrollBars();
        RequestRender();
    }

    private void SyncSurfaceGeometry(bool immediateSwapChain, bool deferWrappedRebuild)
    {
        var width = Math.Max(0.0, SurfaceHost.ActualWidth);
        var height = Math.Max(0.0, SurfaceHost.ActualHeight);
        var scale = (float)(XamlRoot?.RasterizationScale ?? 1.0);
        var dpi = 96f * Math.Clamp(scale, 0.5f, 5.0f);

        if (immediateSwapChain && width >= 1.0 && height >= 1.0)
        {
            if (_renderer.EnsureSwapChain((float)width, (float)height, dpi)
                && !ReferenceEquals(SwapChainPanel.SwapChain, _renderer.SwapChain))
            {
                SwapChainPanel.SwapChain = _renderer.SwapChain;
            }
        }

        _scroll.SetViewportSize(width, height);
        RecomputeColumnMetrics();

        if (_wrapsPayload && !_buffer.IsEmpty && _rebuildPolicy.HasWrapWidthChanged(_metrics.PayloadWrapWidth))
        {
            if (deferWrappedRebuild && _resizeSettleTimer is not null)
            {
                ScheduleDeferredHeightRebuild();
            }
            else
            {
                RebuildAllRowHeights(preserveAnchor: true, invalidateLayouts: false);
            }
        }

        SyncScrollBars();
        UpdateHoverCopyOverlay();
    }

    private void RecomputeColumnMetrics()
    {
        var maxBusWidth = 0.0;
        if (_isBusMonitor)
        {
            maxBusWidth = Math.Max(
                _renderer.MeasureBadgeWidth(_channelAAlias),
                _renderer.MeasureBadgeWidth(_channelBAlias));
        }

        _metrics = LogColumnLayoutMetrics.Compute(
            viewportWidth: Math.Max(120.0, SurfaceHost.ActualWidth),
            showTimestamps: _showTimestamps,
            isBusMonitor: _isBusMonitor,
            charAdvance: _renderer.CharAdvance,
            lineHeight: _renderer.LineHeight,
            maxBusBadgeWidth: maxBusWidth);
    }

    private void ScheduleDeferredHeightRebuild()
    {
        if (_resizeSettleTimer is not null)
        {
            _rebuildPolicy.MarkDeferredTimerArmed();
            _resizeSettleTimer.Start();
        }
        else
        {
            StartAsyncHeightRebuild();
        }
    }

    private void ApplyInstantAffineZoomScale(double previousLineHeight, double previousCharAdvance)
    {
        long anchorSeq = 0;
        var anchorFrac = 0.0;
        var shouldRestoreAnchor = !_scroll.IsFollowing && _heights.Count > 0 && _buffer.Count > 0;
        if (shouldRestoreAnchor)
        {
            var topIdx = _heights.FindRowAtY(_scroll.VerticalOffset, out var topY);
            if (topIdx >= 0 && topIdx < _buffer.Count)
            {
                anchorSeq = _buffer[topIdx].SequenceId;
                var h = Math.Max(1.0, _heights.GetHeight(topIdx));
                anchorFrac = Math.Clamp((_scroll.VerticalOffset - topY) / h, 0.0, 1.0);
            }
            else
            {
                shouldRestoreAnchor = false;
            }
        }

        _heights.ScaleByLineHeight(previousLineHeight, _renderer.LineHeight, _metrics.RowVerticalPadding);
        if (!_wrapsPayload && previousCharAdvance > 0.1)
        {
            var widthScale = _renderer.CharAdvance / previousCharAdvance;
            _maxWidthWindow.ScaleAll(widthScale);
            _scroll.SetMaxContentWidth(ComputeMaxContentWidth());
        }

        _scroll.OnContentChanged(_heights.TotalHeight);

        if (shouldRestoreAnchor && _buffer.TryFindIndexBySequenceId(anchorSeq, out var restoredIdx))
        {
            var newTop = _heights.GetRowTopY(restoredIdx);
            var newH = _heights.GetHeight(restoredIdx);
            _scroll.SetVerticalOffsetPreservingState(newTop + (anchorFrac * newH));
        }

        SyncScrollBars();
        UpdateHoverCopyOverlay();
    }

    private void StartAsyncHeightRebuild(long explicitAnchorSeq = 0, double explicitAnchorSubOffset = 0.0)
    {
        CancelPendingHeightRebuild();
        if (_buffer.IsEmpty)
        {
            return;
        }

        var generation = _rebuildPolicy.BeginAsyncRebuild();
        var cts = new CancellationTokenSource();
        // CancelPendingHeightRebuild above normally cleared _heightRebuildCts; exchange defensively.
        Interlocked.Exchange(ref _heightRebuildCts, cts)?.Dispose();

        var token = cts.Token;

        var count = _buffer.Count;
        var snapshot = new RenderedFrameItem[count];
        for (var i = 0; i < count; i++)
        {
            snapshot[i] = _buffer[i];
        }

        var metrics = _metrics;
        var wraps = _wrapsPayload;
        var dispatcher = DispatcherQueue;
        if (dispatcher is null)
        {
            ReleaseCtsIfCurrent(cts);
            RebuildAllRowHeights(
                preserveAnchor: true,
                explicitAnchorSeq: explicitAnchorSeq,
                explicitAnchorSubOffset: explicitAnchorSubOffset);
            return;
        }

        Task.Run(
            () =>
            {
                var enqueued = false;
                try
                {
                    var heights = new double[snapshot.Length];
                    var widths = wraps ? null : new double[snapshot.Length];
                    for (var i = 0; i < snapshot.Length; i++)
                    {
                        if ((i & 1023) == 0 && token.IsCancellationRequested)
                        {
                            return;
                        }

                        var item = snapshot[i];
                        var wrapWidth = Math.Max(40.0, metrics.PayloadWrapWidth - (item.ShowMcpBadge ? metrics.McpBadgeWidth : 0.0));
                        heights[i] = LogRowHeightIndex.EstimateRowHeight(
                            item.PlainText,
                            item.WrapsPayload,
                            wrapWidth,
                            metrics.CharAdvance,
                            metrics.LineHeight,
                            metrics.RowVerticalPadding);

                        if (widths is not null && !item.WrapsPayload)
                        {
                            widths[i] = (item.ShowMcpBadge ? metrics.McpBadgeWidth : 0.0)
                                + LogRowHeightIndex.EstimateUnwrappedWidth(item.PlainText, metrics.CharAdvance);
                        }
                    }

                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    enqueued = dispatcher.TryEnqueue(() =>
                    {
                        var cancelled = token.IsCancellationRequested;
                        ReleaseCtsIfCurrent(cts);
                        if (cancelled
                            || !_rebuildPolicy.TryCompleteAsyncRebuild(
                                generation,
                                _isDisposed,
                                _isLoaded,
                                hasRows: !_buffer.IsEmpty))
                        {
                            return;
                        }

                        ApplyAsyncComputedHeights(
                            snapshot,
                            heights,
                            widths,
                            metrics.PayloadWrapWidth,
                            explicitAnchorSeq,
                            explicitAnchorSubOffset);
                    });
                }
                finally
                {
                    if (!enqueued)
                    {
                        ReleaseCtsIfCurrent(cts);
                        _rebuildPolicy.AbortAsyncRebuild(generation);
                    }
                }
            },
            CancellationToken.None).Forget();
    }

    private void ApplyAsyncComputedHeights(
        RenderedFrameItem[] snapshot,
        double[] computedHeights,
        double[]? computedWidths,
        double builtWrapWidth,
        long explicitAnchorSeq,
        double explicitAnchorSubOffset)
    {
        if (_buffer.IsEmpty)
        {
            _heights.Clear();
            _maxWidthWindow.Clear();
            _rebuildPolicy.RecordEmptyOrCleared();
            return;
        }

        var anchorSeq = explicitAnchorSeq;
        var anchorSubOffset = explicitAnchorSubOffset;
        if (anchorSeq == 0 && !_scroll.IsFollowing && _heights.Count == _buffer.Count && _heights.Count > 0)
        {
            var topIdx = _heights.FindRowAtY(_scroll.VerticalOffset, out var topY);
            if (topIdx >= 0 && topIdx < _buffer.Count)
            {
                anchorSeq = _buffer[topIdx].SequenceId;
                anchorSubOffset = Math.Max(0.0, _scroll.VerticalOffset - topY);
            }
        }

        // Reconcile smoothly if live frames arrived or head rows evicted while Task.Run computed.
        var merged = new double[_buffer.Count];
        var snapFirstSeq = snapshot[0].SequenceId;
        var snapLastSeq = snapshot[^1].SequenceId;
        _maxWidthWindow.Clear();

        for (var i = 0; i < _buffer.Count; i++)
        {
            var item = _buffer[i];
            if (item.SequenceId >= snapFirstSeq && item.SequenceId <= snapLastSeq)
            {
                var idx = FindSnapshotIndex(snapshot, item.SequenceId, i);
                if (idx >= 0)
                {
                    merged[i] = computedHeights[idx];
                    if (!_wrapsPayload && !item.WrapsPayload)
                    {
                        var w = computedWidths is not null ? computedWidths[idx] : EstimatePayloadWidth(item);
                        _maxWidthWindow.Push(item.SequenceId, w);
                    }

                    continue;
                }
            }

            merged[i] = EstimateRowHeight(item);
            if (!_wrapsPayload && !item.WrapsPayload)
            {
                _maxWidthWindow.Push(item.SequenceId, EstimatePayloadWidth(item));
            }
        }

        _rebuildPolicy.RecordHeightsBuilt(builtWrapWidth);
        _heights.ReplaceAllFromHeights(merged);
        _scroll.SetMaxContentWidth(ComputeMaxContentWidth());
        _scroll.OnContentChanged(_heights.TotalHeight);

        if (!_scroll.IsFollowing && anchorSeq > 0)
        {
            RestoreScrollAnchorBySequenceId(anchorSeq, anchorSubOffset);
        }

        CaptureViewportAnchor();
        SyncScrollBars();
        UpdateHoverCopyOverlay();
        RequestRender();
    }

    private static int FindSnapshotIndex(RenderedFrameItem[] snapshot, long sequenceId, int hintIndex)
    {
        if ((uint)hintIndex < (uint)snapshot.Length && snapshot[hintIndex].SequenceId == sequenceId)
        {
            return hintIndex;
        }

        var lo = 0;
        var hi = snapshot.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var midSeq = snapshot[mid].SequenceId;
            if (midSeq == sequenceId)
            {
                return mid;
            }

            if (midSeq < sequenceId)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return -1;
    }

    private void CancelPendingHeightRebuild()
    {
        _rebuildPolicy.CancelInFlight();
        CancelHeightRebuildCts();
    }

    private void CancelHeightRebuildCts()
    {
        var previous = Interlocked.Exchange(ref _heightRebuildCts, null);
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

    private void ReleaseCtsIfCurrent(CancellationTokenSource cts)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _heightRebuildCts, null, cts), cts))
        {
            cts.Dispose();
        }
    }

    private void RebuildAllRowHeights(
        bool preserveAnchor,
        long explicitAnchorSeq = 0,
        double explicitAnchorSubOffset = 0.0,
        bool invalidateLayouts = true)
    {
        CancelPendingHeightRebuild();
        if (_buffer.IsEmpty)
        {
            _rebuildPolicy.RecordEmptyOrCleared();
            _heights.Clear();
            _maxWidthWindow.Clear();
            if (invalidateLayouts)
            {
                _renderer.InvalidateLayouts();
            }

            _scroll.SetMaxContentWidth(0.0);
            _scroll.OnContentChanged(0.0);
            CaptureViewportAnchor();
            SyncScrollBars();
            UpdateHoverCopyOverlay();
            return;
        }

        _rebuildPolicy.RecordHeightsBuilt(_metrics.PayloadWrapWidth);
        var anchorSeq = explicitAnchorSeq;
        var anchorSubOffset = explicitAnchorSubOffset;
        var shouldRestoreAnchor = preserveAnchor && !_scroll.IsFollowing && _buffer.Count > 0;
        if (shouldRestoreAnchor && anchorSeq == 0 && _heights.Count == _buffer.Count && _heights.Count > 0)
        {
            var topIdx = _heights.FindRowAtY(_scroll.VerticalOffset, out var topY);
            if (topIdx >= 0 && topIdx < _buffer.Count)
            {
                anchorSeq = _buffer[topIdx].SequenceId;
                anchorSubOffset = Math.Max(0.0, _scroll.VerticalOffset - topY);
            }
        }

        _heights.Clear();
        _maxWidthWindow.Clear();
        if (invalidateLayouts)
        {
            _renderer.InvalidateLayouts();
        }

        for (var i = 0; i < _buffer.Count; i++)
        {
            var item = _buffer[i];
            _heights.Append(EstimateRowHeight(item));
            if (!_wrapsPayload && !item.WrapsPayload)
            {
                _maxWidthWindow.Push(item.SequenceId, EstimatePayloadWidth(item));
            }
        }

        _scroll.SetMaxContentWidth(ComputeMaxContentWidth());
        _scroll.OnContentChanged(_heights.TotalHeight);

        if (shouldRestoreAnchor && anchorSeq > 0)
        {
            RestoreScrollAnchorBySequenceId(anchorSeq, anchorSubOffset);
        }

        CaptureViewportAnchor();
        SyncScrollBars();
        UpdateHoverCopyOverlay();
    }

    private void CaptureViewportAnchor()
    {
        if (_scroll.IsFollowing || _buffer.IsEmpty || _heights.Count != _buffer.Count)
        {
            _lastAnchoredSequenceId = 0;
            _lastAnchoredSubOffset = 0.0;
            return;
        }

        var topIdx = _heights.FindRowAtY(_scroll.VerticalOffset, out var topY);
        if (topIdx >= 0 && topIdx < _buffer.Count)
        {
            _lastAnchoredSequenceId = _buffer[topIdx].SequenceId;
            _lastAnchoredSubOffset = Math.Max(0.0, _scroll.VerticalOffset - topY);
        }
    }

    private void RestoreScrollAnchorBySequenceId(long anchorSeq, double anchorSubOffset)
    {
        if (anchorSeq <= 0 || _buffer.IsEmpty || _heights.Count != _buffer.Count)
        {
            return;
        }

        var restoredIdx = Math.Clamp(_buffer.FindLowerBoundIndex(anchorSeq), 0, _buffer.Count - 1);
        var newTop = _heights.GetRowTopY(restoredIdx);
        var sub = _buffer[restoredIdx].SequenceId == anchorSeq ? anchorSubOffset : 0.0;
        _scroll.SetVerticalOffsetPreservingState(newTop + sub);
    }

    private double EstimateRowHeight(RenderedFrameItem item)
    {
        var wrapWidth = Math.Max(40.0, _metrics.PayloadWrapWidth - (item.ShowMcpBadge ? _metrics.McpBadgeWidth : 0.0));
        return LogRowHeightIndex.EstimateRowHeight(
            item.PlainText,
            item.WrapsPayload,
            wrapWidth,
            _metrics.CharAdvance,
            _metrics.LineHeight,
            _metrics.RowVerticalPadding);
    }

    private double EstimatePayloadWidth(RenderedFrameItem item) =>
        (item.ShowMcpBadge ? _metrics.McpBadgeWidth : 0.0)
        + LogRowHeightIndex.EstimateUnwrappedWidth(item.PlainText, _metrics.CharAdvance);

    private double ComputeMaxContentWidth() =>
        _wrapsPayload || _maxWidthWindow.CurrentMaxWidth <= 0.0
            ? 0.0
            : _metrics.PayloadX + _maxWidthWindow.CurrentMaxWidth + _metrics.RightPadding + _metrics.CopyButtonWidth;

    private void SyncScrollBars()
    {
        _isSyncingScrollBars = true;
        try
        {
            var maxV = _scroll.MaxVerticalOffset;
            VerticalScrollBar.Maximum = maxV;
            VerticalScrollBar.ViewportSize = Math.Max(1.0, _scroll.ViewportHeight);
            VerticalScrollBar.LargeChange = Math.Max(24.0, _scroll.ViewportHeight * 0.85);
            VerticalScrollBar.SmallChange = Math.Max(16.0, _metrics.LineHeight * 2.0);
            VerticalScrollBar.Value = Math.Clamp(_scroll.VerticalOffset, 0.0, maxV);
            VerticalScrollBar.IsEnabled = maxV > 0.5;

            if (!_wrapsPayload)
            {
                var maxH = _scroll.MaxHorizontalOffset;
                HorizontalScrollBar.Maximum = maxH;
                HorizontalScrollBar.ViewportSize = Math.Max(1.0, _scroll.ViewportWidth);
                HorizontalScrollBar.LargeChange = Math.Max(24.0, _scroll.ViewportWidth * 0.8);
                HorizontalScrollBar.Value = Math.Clamp(_scroll.HorizontalOffset, 0.0, maxH);
                HorizontalScrollBar.IsEnabled = maxH > 0.5;
            }
        }
        finally
        {
            _isSyncingScrollBars = false;
        }
    }

    private void UpdateHoverCopyOverlay()
    {
        var targetSeq = _hoveredSequenceId != 0 ? _hoveredSequenceId : _focusedActionSequenceId;
        if (targetSeq == 0
            || _buffer.IsEmpty
            || SurfaceHost.ActualWidth < 60.0
            || !_buffer.TryFindIndexBySequenceId(targetSeq, out var rowIdx))
        {
            ShowRowActions = false;
            return;
        }

        var rowTop = _heights.GetRowTopY(rowIdx);
        var screenTop = rowTop - _scroll.VerticalOffset;
        if (screenTop + _metrics.CopyButtonHeight < 0.0 || screenTop > SurfaceHost.ActualHeight)
        {
            ShowRowActions = false;
            return;
        }

        var left = Math.Max(0.0, SurfaceHost.ActualWidth - _metrics.CopyButtonWidth - 6.0);
        Canvas.SetLeft(HoverCopyButton, left);
        Canvas.SetTop(HoverCopyButton, Math.Max(0.0, screenTop));
        ShowRowActions = _hoveredSequenceId != 0 || _isActionFocused;
    }

    private void ClearHoverState()
    {
        if (_hoveredSequenceId != 0)
        {
            _hoveredSequenceId = 0;
            UpdateHoverCopyOverlay();
            RequestRender();
        }

        ProtectedCursor = null;
    }

    private void AttachXamlRoot()
    {
        if (ReferenceEquals(_subscribedXamlRoot, XamlRoot))
        {
            return;
        }

        DetachXamlRoot();
        _subscribedXamlRoot = XamlRoot;
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed += OnXamlRootChanged;
        }
    }

    private void DetachXamlRoot()
    {
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= OnXamlRootChanged;
            _subscribedXamlRoot = null;
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_isLoaded && !_isDisposed)
        {
            SyncSurfaceGeometry(immediateSwapChain: true, deferWrappedRebuild: false);
            RequestRender();
        }
    }

    private void EnsureTimers()
    {
        if (_dragScrollTimer is null && DispatcherQueue is not null)
        {
            _dragScrollTimer = DispatcherQueue.CreateTimer();
            _dragScrollTimer.Interval = TimeSpan.FromMilliseconds(DragAutoScrollIntervalMs);
            _dragScrollTimer.Tick += OnDragScrollTimerTick;

            _resizeSettleTimer = DispatcherQueue.CreateTimer();
            _resizeSettleTimer.Interval = TimeSpan.FromMilliseconds(ResizeSettleMs);
            _resizeSettleTimer.IsRepeating = false;
            _resizeSettleTimer.Tick += OnResizeSettleTimerTick;
        }
    }

    private void StopTimers()
    {
        _dragScrollTimer?.Stop();
        _resizeSettleTimer?.Stop();
    }

    private void DisposeTimers()
    {
        if (_dragScrollTimer is not null)
        {
            _dragScrollTimer.Stop();
            _dragScrollTimer.Tick -= OnDragScrollTimerTick;
            _dragScrollTimer = null;
        }

        if (_resizeSettleTimer is not null)
        {
            _resizeSettleTimer.Stop();
            _resizeSettleTimer.Tick -= OnResizeSettleTimerTick;
            _resizeSettleTimer = null;
        }
    }
}
