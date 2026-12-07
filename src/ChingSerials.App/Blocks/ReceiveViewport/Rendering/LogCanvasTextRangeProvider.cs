using System.Text;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Automation.Text;
using Windows.Foundation;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

/// <summary>
/// Virtualized UIA <see cref="ITextRangeProvider"/> backed directly by <see cref="LogFrameBuffer"/>
/// and <see cref="LogTextPoint"/> endpoints (sequence ID + UTF-16 character offset).
/// </summary>
internal sealed class LogCanvasTextRangeProvider : ITextRangeProvider
{
    private const int DefaultUnboundedMaxLength = 65_536;

    private readonly LogCanvasAutomationPeer _peer;
    private readonly LogCanvasControl _owner;
    private LogTextPoint _start;
    private LogTextPoint _end;

    public LogCanvasTextRangeProvider(
        LogCanvasAutomationPeer peer,
        LogCanvasControl owner,
        LogTextPoint start,
        LogTextPoint end)
    {
        _peer = peer;
        _owner = owner;
        if (start <= end)
        {
            _start = start;
            _end = end;
        }
        else
        {
            _start = end;
            _end = start;
        }
    }

    public ITextRangeProvider Clone() =>
        new LogCanvasTextRangeProvider(_peer, _owner, _start, _end);

    public bool Compare(ITextRangeProvider range) =>
        range is LogCanvasTextRangeProvider other
        && _start == other._start
        && _end == other._end;

    public int CompareEndpoints(
        TextPatternRangeEndpoint endpoint,
        ITextRangeProvider textRangeProvider,
        TextPatternRangeEndpoint targetEndpoint)
    {
        if (textRangeProvider is not LogCanvasTextRangeProvider other)
        {
            throw new ArgumentException("Target text range belongs to a different provider.", nameof(textRangeProvider));
        }

        var left = endpoint == TextPatternRangeEndpoint.Start ? _start : _end;
        var right = targetEndpoint == TextPatternRangeEndpoint.Start ? other._start : other._end;
        return left.CompareTo(right);
    }

    public void ExpandToEnclosingUnit(TextUnit unit)
    {
        var buffer = _owner.Buffer;
        if (buffer.IsEmpty)
        {
            _start = default;
            _end = default;
            return;
        }

        if (unit == TextUnit.Document)
        {
            _start = new LogTextPoint(buffer[0].SequenceId, 0);
            var last = buffer[buffer.Count - 1];
            _end = new LogTextPoint(last.SequenceId, last.PlainText.Length);
            return;
        }

        if (unit == TextUnit.Page)
        {
            var (firstIdx, lastIdx) = _owner.GetVisibleRowRange();
            if (firstIdx >= 0 && lastIdx >= firstIdx && lastIdx < buffer.Count)
            {
                _start = new LogTextPoint(buffer[firstIdx].SequenceId, 0);
                _end = new LogTextPoint(buffer[lastIdx].SequenceId, buffer[lastIdx].PlainText.Length);
            }

            return;
        }

        var rowIdx = ResolveClampedRowIndex(buffer, _start.SequenceId);
        var item = buffer[rowIdx];
        var len = item.PlainText.Length;

        switch (unit)
        {
            case TextUnit.Character:
                var cStart = Math.Clamp(_start.CharOffset, 0, len);
                var cEnd = Math.Min(len, cStart + 1);
                _start = new LogTextPoint(item.SequenceId, cStart);
                _end = new LogTextPoint(item.SequenceId, cEnd);
                break;

            case TextUnit.Word:
                var (wStart, wEnd) = LogTextSelectionModel.FindWordBounds(item.PlainText, _start.CharOffset);
                _start = new LogTextPoint(item.SequenceId, wStart);
                _end = new LogTextPoint(item.SequenceId, wEnd);
                break;

            default:
                // Line / Paragraph / Format: expand to the enclosing log frame.
                _start = new LogTextPoint(item.SequenceId, 0);
                _end = new LogTextPoint(item.SequenceId, len);
                break;
        }
    }

    public ITextRangeProvider? FindAttribute(int attributeId, object value, bool backward) => null;

    public ITextRangeProvider? FindText(string text, bool backward, bool ignoreCase)
    {
        var buffer = _owner.Buffer;
        if (string.IsNullOrEmpty(text) || buffer.IsEmpty)
        {
            return null;
        }

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var startIdx = ResolveClampedRowIndex(buffer, _start.SequenceId);
        var endIdx = ResolveClampedRowIndex(buffer, _end.SequenceId);
        if (endIdx < startIdx)
        {
            return null;
        }

        var step = backward ? -1 : 1;
        var row = backward ? endIdx : startIdx;
        while (row >= startIdx && row <= endIdx)
        {
            var item = buffer[row];
            var sliceStart = row == startIdx ? Math.Clamp(_start.CharOffset, 0, item.PlainText.Length) : 0;
            var sliceEnd = row == endIdx ? Math.Clamp(_end.CharOffset, sliceStart, item.PlainText.Length) : item.PlainText.Length;
            var sliceLen = sliceEnd - sliceStart;
            if (sliceLen >= text.Length)
            {
                var found = backward
                    ? item.PlainText.LastIndexOf(text, sliceEnd - 1, sliceLen, comparison)
                    : item.PlainText.IndexOf(text, sliceStart, sliceLen, comparison);
                if (found >= 0)
                {
                    return new LogCanvasTextRangeProvider(
                        _peer,
                        _owner,
                        new LogTextPoint(item.SequenceId, found),
                        new LogTextPoint(item.SequenceId, found + text.Length));
                }
            }

            row += step;
        }

        return null;
    }

    public object? GetAttributeValue(int attributeId) => null;

    public void GetBoundingRectangles(out double[] returnValue)
    {
        if (_owner.Buffer.IsEmpty || _start == _end)
        {
            returnValue = [];
            return;
        }

        var localRects = new List<Rect>(32);
        _owner.CollectVisibleRowRectsForAutomation(_start.SequenceId, _end.SequenceId, localRects);
        returnValue = _peer.ToScreenBoundingRectangles(localRects);
    }

    public IRawElementProviderSimple GetEnclosingElement() =>
        _peer.GetProviderForSelf();

    public string GetText(int maxLength)
    {
        var buffer = _owner.Buffer;
        if (buffer.IsEmpty || _start == _end)
        {
            return string.Empty;
        }

        var limit = maxLength < 0 ? DefaultUnboundedMaxLength : maxLength;
        if (limit == 0)
        {
            return string.Empty;
        }

        var startIdx = buffer.FindLowerBoundIndex(_start.SequenceId);
        if (startIdx >= buffer.Count)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(limit, 4096));
        for (var i = startIdx; i < buffer.Count; i++)
        {
            var item = buffer[i];
            if (item.SequenceId > _end.SequenceId)
            {
                break;
            }

            if (i > startIdx)
            {
                if (sb.Length >= limit)
                {
                    break;
                }

                sb.Append('\n');
            }

            var text = item.PlainText;
            var sliceStart = item.SequenceId == _start.SequenceId ? Math.Clamp(_start.CharOffset, 0, text.Length) : 0;
            var sliceEnd = item.SequenceId == _end.SequenceId ? Math.Clamp(_end.CharOffset, sliceStart, text.Length) : text.Length;
            var count = Math.Min(sliceEnd - sliceStart, limit - sb.Length);
            if (count > 0)
            {
                sb.Append(text, sliceStart, count);
            }

            if (sb.Length >= limit)
            {
                break;
            }
        }

        return sb.ToString();
    }

    public int Move(TextUnit unit, int count)
    {
        if (count == 0)
        {
            return 0;
        }

        var moved = MovePoint(_start, unit, count, out var next);
        _start = next;
        _end = next;
        if (moved != 0 && unit != TextUnit.Character)
        {
            ExpandToEnclosingUnit(unit);
        }

        return moved;
    }

    public int MoveEndpointByUnit(TextPatternRangeEndpoint endpoint, TextUnit unit, int count)
    {
        if (count == 0)
        {
            return 0;
        }

        var current = endpoint == TextPatternRangeEndpoint.Start ? _start : _end;
        var moved = MovePoint(current, unit, count, out var next);
        if (endpoint == TextPatternRangeEndpoint.Start)
        {
            _start = next;
            if (_end < _start)
            {
                _end = _start;
            }
        }
        else
        {
            _end = next;
            if (_start > _end)
            {
                _start = _end;
            }
        }

        return moved;
    }

    public void MoveEndpointByRange(
        TextPatternRangeEndpoint endpoint,
        ITextRangeProvider textRangeProvider,
        TextPatternRangeEndpoint targetEndpoint)
    {
        if (textRangeProvider is not LogCanvasTextRangeProvider other)
        {
            return;
        }

        var target = targetEndpoint == TextPatternRangeEndpoint.Start ? other._start : other._end;
        if (endpoint == TextPatternRangeEndpoint.Start)
        {
            _start = target;
            if (_end < _start)
            {
                _end = _start;
            }
        }
        else
        {
            _end = target;
            if (_start > _end)
            {
                _start = _end;
            }
        }
    }

    public void Select() =>
        _owner.SelectFromAutomation(_start, _end);

    public void AddToSelection() => Select();

    public void RemoveFromSelection() => _owner.ClearSelection();

    public void ScrollIntoView(bool alignToTop)
    {
        var buffer = _owner.Buffer;
        if (buffer.IsEmpty)
        {
            return;
        }

        var rowIdx = ResolveClampedRowIndex(buffer, _start.SequenceId);
        _owner.ScrollRowIntoViewFromAutomation(rowIdx, alignToTop);
    }

    public IRawElementProviderSimple[] GetChildren() => [];

    private int MovePoint(LogTextPoint point, TextUnit unit, int count, out LogTextPoint result)
    {
        var buffer = _owner.Buffer;
        if (buffer.IsEmpty)
        {
            result = default;
            return 0;
        }

        var rowIdx = ResolveClampedRowIndex(buffer, point.SequenceId);
        if (unit == TextUnit.Document)
        {
            if (count > 0)
            {
                var last = buffer[buffer.Count - 1];
                result = new LogTextPoint(last.SequenceId, last.PlainText.Length);
                return point < result ? 1 : 0;
            }

            result = new LogTextPoint(buffer[0].SequenceId, 0);
            return point > result ? -1 : 0;
        }

        if (unit == TextUnit.Character)
        {
            var remaining = count;
            var offset = Math.Clamp(point.CharOffset, 0, buffer[rowIdx].PlainText.Length);
            var moved = 0;

            while (remaining > 0)
            {
                var len = buffer[rowIdx].PlainText.Length;
                if (offset < len)
                {
                    var step = Math.Min(remaining, len - offset);
                    offset += step;
                    remaining -= step;
                    moved += step;
                }
                else if (rowIdx + 1 < buffer.Count)
                {
                    rowIdx++;
                    offset = 0;
                    remaining--;
                    moved++;
                }
                else
                {
                    break;
                }
            }

            while (remaining < 0)
            {
                if (offset > 0)
                {
                    var step = Math.Min(-remaining, offset);
                    offset -= step;
                    remaining += step;
                    moved -= step;
                }
                else if (rowIdx > 0)
                {
                    rowIdx--;
                    offset = buffer[rowIdx].PlainText.Length;
                    remaining++;
                    moved--;
                }
                else
                {
                    break;
                }
            }

            result = new LogTextPoint(buffer[rowIdx].SequenceId, offset);
            return moved;
        }

        if (unit == TextUnit.Word)
        {
            return MovePointByWord(buffer, rowIdx, point.CharOffset, count, out result);
        }

        // Line / Paragraph / Page: move by row granularity (or page size for Page).
        var stride = unit == TextUnit.Page ? Math.Max(1, GetVisibleLineCount()) : 1;
        var targetIdx = Math.Clamp(rowIdx + (count * stride), 0, buffer.Count - 1);
        var actualUnits = (targetIdx - rowIdx) / stride;
        result = new LogTextPoint(buffer[targetIdx].SequenceId, 0);
        return actualUnits;
    }

    private static int MovePointByWord(
        LogFrameBuffer buffer,
        int rowIdx,
        int charOffset,
        int count,
        out LogTextPoint result)
    {
        var remaining = count;
        var moved = 0;
        var offset = Math.Clamp(charOffset, 0, buffer[rowIdx].PlainText.Length);

        while (remaining > 0)
        {
            var text = buffer[rowIdx].PlainText;
            if (offset < text.Length)
            {
                var (_, wordEnd) = LogTextSelectionModel.FindWordBounds(text, offset);
                var next = wordEnd;
                while (next < text.Length && char.IsWhiteSpace(text[next]))
                {
                    next++;
                }

                offset = next;
                remaining--;
                moved++;
            }
            else if (rowIdx + 1 < buffer.Count)
            {
                rowIdx++;
                offset = 0;
                remaining--;
                moved++;
            }
            else
            {
                break;
            }
        }

        while (remaining < 0)
        {
            var text = buffer[rowIdx].PlainText;
            if (offset > 0)
            {
                var probe = offset - 1;
                while (probe > 0 && char.IsWhiteSpace(text[probe]))
                {
                    probe--;
                }

                var (wordStart, _) = LogTextSelectionModel.FindWordBounds(text, probe);
                offset = wordStart;
                remaining++;
                moved--;
            }
            else if (rowIdx > 0)
            {
                rowIdx--;
                offset = buffer[rowIdx].PlainText.Length;
                remaining++;
                moved--;
            }
            else
            {
                break;
            }
        }

        result = new LogTextPoint(buffer[rowIdx].SequenceId, offset);
        return moved;
    }

    private int GetVisibleLineCount()
    {
        var (first, last) = _owner.GetVisibleRowRange();
        return first >= 0 && last >= first ? (last - first + 1) : 20;
    }

    private static int ResolveClampedRowIndex(LogFrameBuffer buffer, long sequenceId)
    {
        var idx = buffer.FindLowerBoundIndex(sequenceId);
        return Math.Clamp(idx, 0, buffer.Count - 1);
    }
}
