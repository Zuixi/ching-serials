using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.UI.Xaml.Automation.Peers;
using Windows.Foundation;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

public sealed partial class LogCanvasControl
{
    internal string GetAccessibleSummary() =>
        $"Serial log viewport, {_buffer.Count} frames";

    internal (int FirstIndex, int LastIndex) GetVisibleRowRange()
    {
        if (_buffer.IsEmpty || _heights.Count != _buffer.Count)
        {
            return (-1, -1);
        }

        var topY = _scroll.VerticalOffset;
        var bottomY = topY + Math.Max(1.0, _scroll.ViewportHeight);
        var first = _heights.FindRowAtY(topY, out _);
        var last = _heights.FindRowAtY(bottomY, out _);
        if (first < 0)
        {
            return (-1, -1);
        }

        return (first, Math.Clamp(last, first, _buffer.Count - 1));
    }

    internal void SelectFromAutomation(LogTextPoint start, LogTextPoint end)
    {
        if (_buffer.IsEmpty)
        {
            return;
        }

        _selection.BeginStreamSelection(start);
        _selection.ExtendStreamSelection(end);
        RaiseSelectionChangedAutomationEvent();
        RequestRender();
    }

    internal void ScrollRowIntoViewFromAutomation(int rowIndex, bool alignToTop)
    {
        if (rowIndex < 0 || rowIndex >= _heights.Count)
        {
            return;
        }

        var rowTop = _heights.GetRowTopY(rowIndex);
        if (alignToTop)
        {
            _scroll.OnUserScrollVerticalTo(rowTop, isDraggingThumb: false);
        }
        else
        {
            var rowHeight = _heights.GetHeight(rowIndex);
            var target = Math.Max(0.0, rowTop + rowHeight - _scroll.ViewportHeight);
            _scroll.OnUserScrollVerticalTo(target, isDraggingThumb: false);
        }

        SyncScrollBars();
        UpdateHoverCopyOverlay();
        RequestRender();
    }

    internal LogTextPoint? HitTestForAutomation(Point surfaceLocalPoint)
    {
        var hit = HitTestSurfacePoint(surfaceLocalPoint);
        return hit is { } h ? new LogTextPoint(h.Item.SequenceId, h.CharOffset) : null;
    }

    internal void CollectVisibleRowRectsForAutomation(long startSeq, long endSeq, List<Rect> output)
    {
        output.Clear();
        if (_buffer.IsEmpty || _heights.Count != _buffer.Count || SurfaceHost.ActualWidth < 1.0 || SurfaceHost.ActualHeight < 1.0)
        {
            return;
        }

        var (firstVis, lastVis) = GetVisibleRowRange();
        if (firstVis < 0 || lastVis < firstVis)
        {
            return;
        }

        var rangeStart = Math.Max(firstVis, _buffer.FindLowerBoundIndex(startSeq));
        var scrollY = _scroll.VerticalOffset;
        var viewWidth = SurfaceHost.ActualWidth;
        var viewHeight = SurfaceHost.ActualHeight;

        for (var i = rangeStart; i <= lastVis && i < _buffer.Count; i++)
        {
            if (_buffer[i].SequenceId > endSeq)
            {
                break;
            }

            var top = _heights.GetRowTopY(i) - scrollY;
            var height = _heights.GetHeight(i);
            var clippedTop = Math.Max(0.0, top);
            var clippedBottom = Math.Min(viewHeight, top + height);
            if (clippedBottom > clippedTop)
            {
                output.Add(new Rect(0f, (float)clippedTop, (float)viewWidth, (float)(clippedBottom - clippedTop)));
            }
        }
    }

    internal (int StartOffset, int EndOffset) HitTestColumnCharSpanForAutomation(
        RenderedFrameItem item,
        double minX,
        double maxX)
    {
        if (string.IsNullOrEmpty(item.PlainText) || maxX <= minX)
        {
            return (0, 0);
        }

        var midY = (_metrics.LineHeight * 0.5) + (_metrics.RowVerticalPadding * 0.5);
        var start = _renderer.HitTestPayloadCharOffset(item, _metrics, _palette, minX, midY);
        var end = _renderer.HitTestPayloadCharOffset(item, _metrics, _palette, maxX, midY);
        return start <= end ? (start, end) : (end, start);
    }

    private void RaiseSelectionChangedAutomationEvent()
    {
        if (AutomationPeer.ListenerExists(AutomationEvents.TextPatternOnTextSelectionChanged))
        {
            FrameworkElementAutomationPeer.FromElement(this)
                ?.RaiseAutomationEvent(AutomationEvents.TextPatternOnTextSelectionChanged);
        }
    }
}
