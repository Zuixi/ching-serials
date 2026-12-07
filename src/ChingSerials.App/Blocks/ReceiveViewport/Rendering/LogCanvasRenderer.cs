using System.Diagnostics;
using System.Numerics;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using ChingSerials.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

/// <summary>
/// Direct2D / DirectWrite GPU renderer for the virtual log viewport.
/// Manages a re-entrant <see cref="CanvasDevice"/> / <see cref="CanvasSwapChain"/> lifecycle
/// (<see cref="Detach"/> releases GPU VRAM and unsubscribes from the shared device's <c>DeviceLost</c>
/// event so inactive or closed tabs hold zero strong references), coordinates <see cref="CanvasTypography"/>
/// and <see cref="CanvasTextLayoutCache"/>, and renders visible rows on demand.
/// </summary>
internal sealed partial class LogCanvasRenderer : IDisposable
{
    private const double MeasuredHeightEpsilon = 0.25;

    private readonly CanvasTypography _typography = new();
    private readonly CanvasTextLayoutCache _layoutCache = new();
    private readonly List<TextSpan> _searchSpanScratch = new(16);

    private CanvasDevice? _device;
    private CanvasSwapChain? _swapChain;
    private float _dpi = 96f;
    private float _swapChainWidthDip;
    private float _swapChainHeightDip;
    private float _lastWrapWidthDip = -1f;
    private bool _attached;
    private bool _loggedHeightMismatch;
    private bool _disposed;

    public event EventHandler? DeviceLost;

    public CanvasSwapChain? SwapChain => _swapChain;

    public double CharAdvance => _typography.CharAdvance;

    public double LineHeight => _typography.LineHeight;

    public string ResolvedFontFamily => _typography.ResolvedFontFamily;

    public bool UpdateTypography(double fontSize, string? configuredFamily)
    {
        if (!_typography.Update(fontSize, configuredFamily, _device))
        {
            return false;
        }

        _layoutCache.Invalidate();
        return true;
    }

    public bool EnsureSwapChain(float widthDip, float heightDip, float dpi)
    {
        if (_disposed || widthDip < 1f || heightDip < 1f)
        {
            return false;
        }

        var safeDpi = Math.Clamp(dpi, 48f, 480f);
        _attached = true;
        EnsureDevice();
        if (_device is null)
        {
            return false;
        }

        _typography.EnsureFormats(_device);
        _layoutCache.UpdateCapacityForViewport(_swapChainHeightDip, _typography.LineHeight);

        if (_swapChain is null)
        {
            _swapChain = new CanvasSwapChain(_device, widthDip, heightDip, safeDpi);
            _swapChainWidthDip = widthDip;
            _swapChainHeightDip = heightDip;
            _dpi = safeDpi;
            return true;
        }

        if (Math.Abs(_swapChainWidthDip - widthDip) >= 0.5f
            || Math.Abs(_swapChainHeightDip - heightDip) >= 0.5f
            || Math.Abs(_dpi - safeDpi) >= 0.5f)
        {
            try
            {
                _swapChain.ResizeBuffers(widthDip, heightDip, safeDpi);
                _swapChainWidthDip = widthDip;
                _swapChainHeightDip = heightDip;
                _dpi = safeDpi;
                return true;
            }
            catch (Exception ex) when (_device.IsDeviceLost(ex.HResult))
            {
                HandleDeviceLost();
                return false;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[ChingSerials.App] SwapChain resize failed; recreating on next frame: {ex.Message}");
                ReleaseSwapChain();
                return false;
            }
        }

        return false;
    }

    public void ReleaseSwapChain()
    {
        _layoutCache.Invalidate();
        _swapChain?.Dispose();
        _swapChain = null;
        _swapChainWidthDip = 0f;
        _swapChainHeightDip = 0f;
    }

    /// <summary>
    /// Re-entrantly detaches from the shared <see cref="CanvasDevice"/> and releases all GPU / DirectWrite
    /// resources (swap chain, cached layouts, text formats, and <c>DeviceLost</c> subscription).
    /// Safe to call on <c>Unloaded</c>; a subsequent <see cref="EnsureSwapChain"/> re-attaches cleanly.
    /// </summary>
    public void Detach()
    {
        _attached = false;
        ReleaseSwapChain();
        _typography.ReleaseFormats();
        DetachDevice();
    }

    public void InvalidateLayouts() => _layoutCache.Invalidate();

    public bool DrawFrame(
        LogFrameBuffer buffer,
        LogRowHeightIndex heights,
        LogViewportScrollState scroll,
        LogTextSelectionModel selection,
        LogColumnLayoutMetrics metrics,
        LogCanvasThemePalette palette,
        CompiledSearchFilter searchFilter,
        long hoveredSequenceId,
        int activeMatchRowIndex,
        out long maxObservedRowSequenceId,
        out double maxObservedRowWidth,
        out bool needsFollowUpRender)
    {
        maxObservedRowSequenceId = 0;
        maxObservedRowWidth = 0.0;
        needsFollowUpRender = false;
        if (_disposed || _swapChain is null || _device is null)
        {
            return false;
        }

        _typography.EnsureFormats(_device);
        _layoutCache.UpdateCapacityForViewport(_swapChainHeightDip, _typography.LineHeight);

        var wrapWidthDip = (float)metrics.PayloadWrapWidth;
        if (Math.Abs(wrapWidthDip - _lastWrapWidthDip) >= 0.5f)
        {
            _lastWrapWidthDip = wrapWidthDip;
            _layoutCache.Invalidate();
        }

        var anyHeightRefined = false;

        try
        {
            using (var ds = _swapChain.CreateDrawingSession(palette.Surface))
            {
                ds.TextAntialiasing = CanvasTextAntialiasing.ClearType;

                if (buffer.Count > 0 && heights.Count != buffer.Count)
                {
                    if (!_loggedHeightMismatch)
                    {
                        _loggedHeightMismatch = true;
                        Trace.TraceWarning(
                            $"[ChingSerials.App] Skipping log draw due to buffer/height desync: buffer={buffer.Count}, heights={heights.Count}.");
                    }
                }
                else
                {
                    _loggedHeightMismatch = false;
                    if (buffer.Count > 0)
                    {
                        anyHeightRefined = DrawVisibleRows(
                            ds,
                            buffer,
                            heights,
                            scroll,
                            selection,
                            metrics,
                            palette,
                            searchFilter,
                            hoveredSequenceId,
                            activeMatchRowIndex,
                            out maxObservedRowSequenceId,
                            out maxObservedRowWidth,
                            out needsFollowUpRender);
                    }
                }
            }

            _swapChain.Present();
        }
        catch (Exception ex) when (_device is not null && _device.IsDeviceLost(ex.HResult))
        {
            HandleDeviceLost();
        }
        catch (Exception ex)
        {
            // Never allow a passive log renderer fault to terminate the host process.
            Trace.TraceWarning($"[ChingSerials.App] Skipping log frame due to render error: {ex}");
            _layoutCache.Invalidate();
        }

        return anyHeightRefined;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Detach();
        _typography.Dispose();
        _layoutCache.Dispose();
        DeviceLost = null;
    }

    private bool DrawVisibleRows(
        CanvasDrawingSession ds,
        LogFrameBuffer buffer,
        LogRowHeightIndex heights,
        LogViewportScrollState scroll,
        LogTextSelectionModel selection,
        LogColumnLayoutMetrics metrics,
        LogCanvasThemePalette palette,
        CompiledSearchFilter searchFilter,
        long hoveredSequenceId,
        int activeMatchRowIndex,
        out long maxObservedRowSequenceId,
        out double maxObservedRowWidth,
        out bool needsFollowUpRender)
    {
        maxObservedRowSequenceId = 0;
        maxObservedRowWidth = 0.0;
        needsFollowUpRender = false;
        var anyHeightRefined = false;
        var viewportWidth = _swapChainWidthDip;
        var viewportHeight = _swapChainHeightDip;
        var scrollY = scroll.VerticalOffset;
        var scrollX = scroll.HorizontalOffset;

        var firstIndex = heights.FindRowAtY(scrollY, out var rowTopY);
        if (firstIndex < 0)
        {
            return false;
        }

        var y = rowTopY;
        for (var rowIndex = firstIndex; rowIndex < buffer.Count; rowIndex++)
        {
            var screenTopY = y - scrollY;
            if (screenTopY > viewportHeight)
            {
                break;
            }

            var item = buffer[rowIndex];
            var payloadLayout = _layoutCache.GetOrCreate(_device!, _typography, item, metrics, palette);

            var exactHeight = Math.Max(
                metrics.LineHeight + metrics.RowVerticalPadding,
                Math.Ceiling(payloadLayout.LayoutBounds.Height) + metrics.RowVerticalPadding);
            var oldRowHeight = heights.GetHeight(rowIndex);
            var rowHeight = oldRowHeight;

            if (Math.Abs(exactHeight - oldRowHeight) > MeasuredHeightEpsilon)
            {
                var delta = heights.UpdateHeight(rowIndex, exactHeight);
                rowHeight = exactHeight;
                anyHeightRefined = true;

                if (!scroll.IsFollowing && (y + oldRowHeight <= scrollY || (rowIndex == firstIndex && y < scrollY)))
                {
                    scroll.AdjustOffsetForAboveViewportDelta(delta);
                    scrollY = scroll.VerticalOffset;
                    screenTopY = y - scrollY;
                }
                else
                {
                    scroll.OnContentChanged(heights.TotalHeight);
                    if (Math.Abs(scroll.VerticalOffset - scrollY) > 0.5)
                    {
                        needsFollowUpRender = true;
                    }
                }
            }

            if (!item.WrapsPayload)
            {
                var rowTotalWidth = metrics.PayloadX
                    + (item.ShowMcpBadge ? metrics.McpBadgeWidth : 0.0)
                    + payloadLayout.LayoutBounds.Width
                    + metrics.RightPadding
                    + metrics.CopyButtonWidth;
                if (rowTotalWidth > maxObservedRowWidth)
                {
                    maxObservedRowWidth = rowTotalWidth;
                    maxObservedRowSequenceId = item.SequenceId;
                }
            }

            DrawRow(
                ds,
                item,
                rowIndex,
                payloadLayout,
                (float)screenTopY,
                (float)rowHeight,
                viewportWidth,
                (float)scrollX,
                metrics,
                palette,
                selection,
                searchFilter,
                hoveredSequenceId,
                activeMatchRowIndex);

            y += rowHeight;
        }

        return anyHeightRefined;
    }

    private void DrawRow(
        CanvasDrawingSession ds,
        RenderedFrameItem item,
        int rowIndex,
        CanvasTextLayout payloadLayout,
        float screenTopY,
        float rowHeight,
        float viewportWidth,
        float scrollX,
        LogColumnLayoutMetrics metrics,
        LogCanvasThemePalette palette,
        LogTextSelectionModel selection,
        CompiledSearchFilter searchFilter,
        long hoveredSequenceId,
        int activeMatchRowIndex)
    {
        var isHovered = item.SequenceId == hoveredSequenceId;
        var isFullRowSelected = selection.Kind == LogSelectionKind.FullRows && selection.IsRowInRange(item.SequenceId);
        var isActiveSearchMatch = rowIndex == activeMatchRowIndex;

        if (isHovered)
        {
            ds.FillRectangle(0f, screenTopY, viewportWidth, rowHeight, palette.HoverRow);
        }

        if (item.IsSearchMatch)
        {
            ds.FillRectangle(0f, screenTopY, viewportWidth, rowHeight, palette.SearchRowHighlight);
        }

        if (isFullRowSelected)
        {
            ds.FillRectangle(0f, screenTopY, viewportWidth, rowHeight, palette.SelectedRow);
        }

        if (isFullRowSelected || isActiveSearchMatch)
        {
            ds.FillRectangle(0f, screenTopY, 2f, rowHeight, GetDirectionColor(item, palette));
        }

        var textTopY = screenTopY + (float)(metrics.RowVerticalPadding * 0.5);
        var payloadOriginX = (float)(metrics.PayloadX + (item.ShowMcpBadge ? metrics.McpBadgeWidth : 0.0) - scrollX);

        if (item.IsSearchMatch && searchFilter.HasQuery && searchFilter.IsValid)
        {
            searchFilter.FindMatchSpans(item.PlainText, _searchSpanScratch);
            for (var i = 0; i < _searchSpanScratch.Count; i++)
            {
                var span = _searchSpanScratch[i];
                var regions = payloadLayout.GetCharacterRegions(span.Start, span.Length);
                for (var r = 0; r < regions.Length; r++)
                {
                    var b = regions[r].LayoutBounds;
                    ds.FillRectangle(
                        payloadOriginX + (float)b.X,
                        textTopY + (float)b.Y,
                        Math.Max(2f, (float)b.Width),
                        (float)b.Height,
                        palette.SearchInlineHighlight);
                }
            }
        }

        DrawSelectionForRow(ds, item, payloadLayout, payloadOriginX, textTopY, screenTopY, rowHeight, viewportWidth, metrics, palette, selection);

        if (item.ShowTimestamp && !string.IsNullOrEmpty(item.TimestampText))
        {
            ds.DrawText(
                item.TimestampText,
                (float)(metrics.TimestampX - scrollX),
                textTopY,
                palette.TimestampText,
                _typography.GutterFormat!);
        }

        if (!string.IsNullOrEmpty(item.DirectionBadge))
        {
            var badgeColor = GetDirectionColor(item, palette);
            if (_typography.TryGetStandardBadgeLayout(item.DirectionBadge) is { } cachedBadge)
            {
                ds.DrawTextLayout(cachedBadge, new Vector2((float)(metrics.BadgeX - scrollX), textTopY), badgeColor);
            }
            else
            {
                ds.DrawText(
                    item.DirectionBadge,
                    new Rect(metrics.BadgeX - scrollX, textTopY, metrics.BadgeWidth, rowHeight),
                    badgeColor,
                    _typography.BadgeFormat!);
            }
        }

        if (item.ShowMcpBadge)
        {
            if (_typography.McpBadgeLayout is { } mcpLayout)
            {
                ds.DrawTextLayout(mcpLayout, new Vector2((float)(metrics.PayloadX - scrollX), textTopY), palette.MarkerBadge);
            }
            else
            {
                ds.DrawText(
                    "[MCP]",
                    (float)(metrics.PayloadX - scrollX),
                    textTopY,
                    palette.MarkerBadge,
                    _typography.BadgeFormat!);
            }
        }

        ds.DrawTextLayout(payloadLayout, new Vector2(payloadOriginX, textTopY), palette.PrimaryText);
    }

    private static void DrawSelectionForRow(
        CanvasDrawingSession ds,
        RenderedFrameItem item,
        CanvasTextLayout payloadLayout,
        float payloadOriginX,
        float textTopY,
        float screenTopY,
        float rowHeight,
        float viewportWidth,
        LogColumnLayoutMetrics metrics,
        LogCanvasThemePalette palette,
        LogTextSelectionModel selection)
    {
        if (!selection.HasSelection || selection.Kind == LogSelectionKind.FullRows)
        {
            return;
        }

        if (selection.Kind == LogSelectionKind.Column)
        {
            if (!selection.IsRowInRange(item.SequenceId))
            {
                return;
            }

            var colMinX = (float)selection.ColumnMinX;
            var width = Math.Max(2f, (float)selection.ColumnMaxX - colMinX);
            ds.FillRectangle(payloadOriginX + colMinX, screenTopY, width, rowHeight, palette.SelectionFill);
            return;
        }

        if (!selection.TryGetRowStreamSpan(item.SequenceId, item.PlainText.Length, out var span))
        {
            return;
        }

        if (span.Length > 0)
        {
            var regions = payloadLayout.GetCharacterRegions(span.Start, span.Length);
            for (var i = 0; i < regions.Length; i++)
            {
                var b = regions[i].LayoutBounds;
                ds.FillRectangle(
                    payloadOriginX + (float)b.X,
                    textTopY + (float)b.Y,
                    Math.Max(2f, (float)b.Width),
                    (float)b.Height,
                    palette.SelectionFill);
            }
        }
        else
        {
            var capX = Math.Clamp(payloadOriginX, 0f, viewportWidth - 6f);
            ds.FillRectangle(capX, textTopY, 6f, (float)metrics.LineHeight, palette.SelectionFill);
        }
    }

    private static Color GetDirectionColor(RenderedFrameItem item, LogCanvasThemePalette palette)
    {
        if (item.IsChannelA)
        {
            return palette.ChannelABadge;
        }

        if (item.IsChannelB)
        {
            return palette.ChannelBBadge;
        }

        return item.Direction switch
        {
            FrameDirection.Tx => palette.TxBadge,
            FrameDirection.Marker => palette.MarkerBadge,
            _ => palette.RxBadge,
        };
    }

    private void EnsureDevice()
    {
        if (_device is not null || _disposed || !_attached)
        {
            return;
        }

        _device = CanvasDevice.GetSharedDevice();
        _device.DeviceLost += OnCanvasDeviceLost;
    }

    private void DetachDevice()
    {
        if (_device is not null)
        {
            _device.DeviceLost -= OnCanvasDeviceLost;
            _device = null;
        }
    }

    private void OnCanvasDeviceLost(CanvasDevice sender, object args) =>
        HandleDeviceLost();

    private void HandleDeviceLost()
    {
        Detach();
        if (!_disposed)
        {
            DeviceLost?.Invoke(this, EventArgs.Empty);
        }
    }
}
