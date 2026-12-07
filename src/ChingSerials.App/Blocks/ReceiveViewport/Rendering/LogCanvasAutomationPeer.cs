using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Windows.Foundation;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

/// <summary>
/// UI Automation peer for <see cref="LogCanvasControl"/> exposing <see cref="ITextProvider"/>
/// so screen readers (Narrator, NVDA) and UIA tools can read visible log lines, document text,
/// and active text selections directly from the virtualized buffer without per-row XAML trees.
/// </summary>
internal sealed class LogCanvasAutomationPeer : FrameworkElementAutomationPeer, ITextProvider
{
    private readonly LogCanvasControl _owner;

    public LogCanvasAutomationPeer(LogCanvasControl owner)
        : base(owner)
    {
        _owner = owner;
    }

    public ITextRangeProvider DocumentRange
    {
        get
        {
            var buffer = _owner.Buffer;
            if (buffer.IsEmpty)
            {
                return new LogCanvasTextRangeProvider(this, _owner, default, default);
            }

            var first = buffer[0];
            var last = buffer[buffer.Count - 1];
            return new LogCanvasTextRangeProvider(
                this,
                _owner,
                new LogTextPoint(first.SequenceId, 0),
                new LogTextPoint(last.SequenceId, last.PlainText.Length));
        }
    }

    public SupportedTextSelection SupportedTextSelection => SupportedTextSelection.Single;

    public ITextRangeProvider[] GetSelection()
    {
        var selection = _owner.Selection;
        var buffer = _owner.Buffer;
        if (!selection.HasSelection || buffer.IsEmpty)
        {
            return [];
        }

        if (selection.Kind == LogSelectionKind.Stream)
        {
            var (start, end) = selection.GetNormalizedEndpoints();
            return [new LogCanvasTextRangeProvider(this, _owner, start, end)];
        }

        var (startSeq, endSeq) = selection.GetNormalizedSequenceRange();
        var startIdx = buffer.FindLowerBoundIndex(startSeq);
        if (startIdx >= buffer.Count)
        {
            return [];
        }

        var endIdx = buffer.FindLowerBoundIndex(endSeq);
        if (endIdx >= buffer.Count || buffer[endIdx].SequenceId > endSeq)
        {
            endIdx = Math.Max(startIdx, endIdx - 1);
        }

        if (selection.Kind == LogSelectionKind.Column)
        {
            const int maxAutomationColumnRanges = 64;
            var colMinX = selection.ColumnMinX;
            var colMaxX = selection.ColumnMaxX;
            var count = Math.Min(endIdx - startIdx + 1, maxAutomationColumnRanges);
            var ranges = new List<ITextRangeProvider>(count);
            for (var i = 0; i < count; i++)
            {
                var row = buffer[startIdx + i];
                var (cStart, cEnd) = _owner.HitTestColumnCharSpanForAutomation(row, colMinX, colMaxX);
                if (cEnd > cStart)
                {
                    ranges.Add(new LogCanvasTextRangeProvider(
                        this,
                        _owner,
                        new LogTextPoint(row.SequenceId, cStart),
                        new LogTextPoint(row.SequenceId, cEnd)));
                }
            }

            return ranges.Count > 0 ? [.. ranges] : [];
        }

        var startItem = buffer[startIdx];
        var endItem = buffer[endIdx];
        return
        [
            new LogCanvasTextRangeProvider(
                this,
                _owner,
                new LogTextPoint(startItem.SequenceId, 0),
                new LogTextPoint(endItem.SequenceId, endItem.PlainText.Length)),
        ];
    }

    public ITextRangeProvider[] GetVisibleRanges()
    {
        var buffer = _owner.Buffer;
        var (firstIdx, lastIdx) = _owner.GetVisibleRowRange();
        if (firstIdx < 0 || lastIdx < firstIdx || lastIdx >= buffer.Count)
        {
            return [];
        }

        var first = buffer[firstIdx];
        var last = buffer[lastIdx];
        return
        [
            new LogCanvasTextRangeProvider(
                this,
                _owner,
                new LogTextPoint(first.SequenceId, 0),
                new LogTextPoint(last.SequenceId, last.PlainText.Length)),
        ];
    }

    public ITextRangeProvider RangeFromChild(IRawElementProviderSimple childElement) =>
        DocumentRange;

    public ITextRangeProvider RangeFromPoint(Point screenLocation)
    {
        var buffer = _owner.Buffer;
        if (buffer.IsEmpty)
        {
            return new LogCanvasTextRangeProvider(this, _owner, default, default);
        }

        var bounds = GetBoundingRectangle();
        var scale = Math.Max(0.5, _owner.XamlRoot?.RasterizationScale ?? 1.0);
        var localPoint = new Point(
            (screenLocation.X - bounds.X) / scale,
            (screenLocation.Y - bounds.Y) / scale);

        if (_owner.HitTestForAutomation(localPoint) is { } hitPoint)
        {
            return new LogCanvasTextRangeProvider(this, _owner, hitPoint, hitPoint);
        }

        var (firstIdx, _) = _owner.GetVisibleRowRange();
        var idx = firstIdx >= 0 && firstIdx < buffer.Count ? firstIdx : 0;
        var point = new LogTextPoint(buffer[idx].SequenceId, 0);
        return new LogCanvasTextRangeProvider(this, _owner, point, point);
    }

    internal IRawElementProviderSimple GetProviderForSelf() => ProviderFromPeer(this);

    internal double[] ToScreenBoundingRectangles(List<Rect> localRects)
    {
        if (localRects.Count == 0)
        {
            return [];
        }

        var bounds = GetBoundingRectangle();
        var scale = Math.Max(0.5, _owner.XamlRoot?.RasterizationScale ?? 1.0);
        var result = new double[localRects.Count * 4];
        for (var i = 0; i < localRects.Count; i++)
        {
            var r = localRects[i];
            var o = i * 4;
            result[o] = bounds.X + (r.X * scale);
            result[o + 1] = bounds.Y + (r.Y * scale);
            result[o + 2] = r.Width * scale;
            result[o + 3] = r.Height * scale;
        }

        return result;
    }

    protected override object? GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Text
            ? this
            : base.GetPatternCore(patternInterface);

    protected override AutomationControlType GetAutomationControlTypeCore() =>
        AutomationControlType.Document;

    protected override string GetClassNameCore() => nameof(LogCanvasControl);

    protected override string GetNameCore()
    {
        var baseName = base.GetNameCore();
        return string.IsNullOrWhiteSpace(baseName)
            ? _owner.GetAccessibleSummary()
            : baseName;
    }
}
