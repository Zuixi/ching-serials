using System.Text;

namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

public readonly record struct TextSpan(int Start, int Length);

public readonly record struct LogTextPoint(long SequenceId, int CharOffset) : IComparable<LogTextPoint>
{
    public int CompareTo(LogTextPoint other)
    {
        var seqCmp = SequenceId.CompareTo(other.SequenceId);
        return seqCmp != 0 ? seqCmp : CharOffset.CompareTo(other.CharOffset);
    }

    public static bool operator <(LogTextPoint left, LogTextPoint right) => left.CompareTo(right) < 0;

    public static bool operator <=(LogTextPoint left, LogTextPoint right) => left.CompareTo(right) <= 0;

    public static bool operator >(LogTextPoint left, LogTextPoint right) => left.CompareTo(right) > 0;

    public static bool operator >=(LogTextPoint left, LogTextPoint right) => left.CompareTo(right) >= 0;
}

public enum LogSelectionKind
{
    None,
    Stream,
    Column,
    FullRows,
}

public enum LogSelectionGranularity
{
    Character,
    Word,
    Line,
}

/// <summary>
/// UI-free, <c>SequenceId</c>-anchored logical text selection engine supporting arbitrary cross-row
/// stream selection, double-click word and triple-click line selection, <c>Shift+Click</c>,
/// <c>Ctrl+A</c>, <c>Alt+Drag</c> rectangular column block selection, gutter full-row selection,
/// ring-buffer head-eviction clamping, and WYSIWYG / metadata clipboard extraction.
/// </summary>
public sealed class LogTextSelectionModel
{
    private LogTextPoint _anchor;
    private LogTextPoint _active;
    private LogTextPoint _wordAnchorStart;
    private LogTextPoint _wordAnchorEnd;
    private double _columnAnchorX;
    private double _columnActiveX;
    private LogSelectionKind _kind = LogSelectionKind.None;
    private LogSelectionGranularity _granularity = LogSelectionGranularity.Character;

    public LogSelectionKind Kind => _kind;

    public LogSelectionGranularity Granularity => _granularity;

    public LogTextPoint Anchor => _anchor;

    public LogTextPoint Active => _active;

    public double ColumnMinX => Math.Min(_columnAnchorX, _columnActiveX);

    public double ColumnMaxX => Math.Max(_columnAnchorX, _columnActiveX);

    public bool HasSelection =>
        _kind switch
        {
            LogSelectionKind.None => false,
            LogSelectionKind.Stream => _anchor != _active,
            LogSelectionKind.Column => Math.Abs(_columnActiveX - _columnAnchorX) >= 1.0 || _anchor.SequenceId != _active.SequenceId,
            LogSelectionKind.FullRows => _anchor.SequenceId > 0 && _active.SequenceId > 0,
            _ => false,
        };

    public (LogTextPoint Start, LogTextPoint End) GetNormalizedEndpoints()
    {
        if (_anchor.CompareTo(_active) <= 0)
        {
            return (_anchor, _active);
        }

        return (_active, _anchor);
    }

    public (long StartSeq, long EndSeq) GetNormalizedSequenceRange() =>
        _anchor.SequenceId <= _active.SequenceId
            ? (_anchor.SequenceId, _active.SequenceId)
            : (_active.SequenceId, _anchor.SequenceId);

    public void BeginStreamSelection(LogTextPoint point)
    {
        _kind = LogSelectionKind.Stream;
        _granularity = LogSelectionGranularity.Character;
        _anchor = ClampOffset(point);
        _active = _anchor;
    }

    public void ExtendStreamSelection(LogTextPoint point, string? rowText = null)
    {
        var clamped = ClampOffset(point);
        if (_kind != LogSelectionKind.Stream)
        {
            _kind = LogSelectionKind.Stream;
            _granularity = LogSelectionGranularity.Character;
            _anchor = clamped;
            _active = clamped;
            return;
        }

        if (_granularity == LogSelectionGranularity.Word && rowText is not null)
        {
            var (wordStart, wordEnd) = FindWordBounds(rowText, clamped.CharOffset);
            var targetStart = new LogTextPoint(clamped.SequenceId, wordStart);
            var targetEnd = new LogTextPoint(clamped.SequenceId, wordEnd);

            if (targetStart.CompareTo(_wordAnchorStart) < 0)
            {
                _anchor = _wordAnchorEnd;
                _active = targetStart;
            }
            else
            {
                _anchor = _wordAnchorStart;
                _active = targetEnd;
            }

            return;
        }

        if (_granularity == LogSelectionGranularity.Line && rowText is not null)
        {
            if (clamped.SequenceId < _wordAnchorStart.SequenceId)
            {
                _anchor = _wordAnchorEnd;
                _active = new LogTextPoint(clamped.SequenceId, 0);
            }
            else
            {
                _anchor = _wordAnchorStart;
                _active = new LogTextPoint(clamped.SequenceId, rowText.Length);
            }

            return;
        }

        _active = clamped;
    }

    public void SelectWordAt(long sequenceId, string rowText, int charOffset)
    {
        ArgumentNullException.ThrowIfNull(rowText);
        var (start, end) = FindWordBounds(rowText, charOffset);
        _kind = LogSelectionKind.Stream;
        _granularity = LogSelectionGranularity.Word;
        _wordAnchorStart = new LogTextPoint(sequenceId, start);
        _wordAnchorEnd = new LogTextPoint(sequenceId, end);
        _anchor = _wordAnchorStart;
        _active = _wordAnchorEnd;
    }

    public void SelectLineAt(long sequenceId, string rowText)
    {
        ArgumentNullException.ThrowIfNull(rowText);
        _kind = LogSelectionKind.Stream;
        _granularity = LogSelectionGranularity.Line;
        _wordAnchorStart = new LogTextPoint(sequenceId, 0);
        _wordAnchorEnd = new LogTextPoint(sequenceId, rowText.Length);
        _anchor = _wordAnchorStart;
        _active = _wordAnchorEnd;
    }

    public void BeginColumnSelection(long sequenceId, double payloadLocalX)
    {
        _kind = LogSelectionKind.Column;
        _granularity = LogSelectionGranularity.Character;
        _anchor = new LogTextPoint(sequenceId, 0);
        _active = _anchor;
        _columnAnchorX = Math.Max(0.0, payloadLocalX);
        _columnActiveX = _columnAnchorX;
    }

    public void ExtendColumnSelection(long sequenceId, double payloadLocalX)
    {
        if (_kind != LogSelectionKind.Column)
        {
            BeginColumnSelection(sequenceId, payloadLocalX);
            return;
        }

        _active = new LogTextPoint(sequenceId, 0);
        _columnActiveX = Math.Max(0.0, payloadLocalX);
    }

    public void BeginFullRowSelection(long sequenceId, bool extendRange)
    {
        if (extendRange && _kind != LogSelectionKind.None && _anchor.SequenceId > 0)
        {
            _kind = LogSelectionKind.FullRows;
            _active = new LogTextPoint(sequenceId, 0);
            return;
        }

        _kind = LogSelectionKind.FullRows;
        _granularity = LogSelectionGranularity.Line;
        _anchor = new LogTextPoint(sequenceId, 0);
        _active = _anchor;
    }

    public void ExtendFullRowSelection(long sequenceId)
    {
        if (_kind != LogSelectionKind.FullRows)
        {
            BeginFullRowSelection(sequenceId, extendRange: false);
            return;
        }

        _active = new LogTextPoint(sequenceId, 0);
    }

    public void SelectAll(LogFrameBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (buffer.IsEmpty)
        {
            Clear();
            return;
        }

        var first = buffer[0];
        var last = buffer[buffer.Count - 1];
        _kind = LogSelectionKind.Stream;
        _granularity = LogSelectionGranularity.Character;
        _anchor = new LogTextPoint(first.SequenceId, 0);
        _active = new LogTextPoint(last.SequenceId, last.PlainText.Length);
    }

    public void Clear()
    {
        _kind = LogSelectionKind.None;
        _granularity = LogSelectionGranularity.Character;
        _anchor = default;
        _active = default;
        _wordAnchorStart = default;
        _wordAnchorEnd = default;
        _columnAnchorX = 0.0;
        _columnActiveX = 0.0;
    }

    /// <summary>
    /// Keeps selection pinned cleanly when ring-buffer head eviction removes old frames.
    /// </summary>
    public void OnHeadEvicted(long firstRemainingSeqId, bool bufferIsEmpty)
    {
        if (_kind == LogSelectionKind.None)
        {
            return;
        }

        if (bufferIsEmpty)
        {
            Clear();
            return;
        }

        var (startSeq, endSeq) = GetNormalizedSequenceRange();
        if (endSeq < firstRemainingSeqId)
        {
            Clear();
            return;
        }

        if (_anchor.SequenceId < firstRemainingSeqId)
        {
            _anchor = new LogTextPoint(firstRemainingSeqId, 0);
        }

        if (_active.SequenceId < firstRemainingSeqId)
        {
            _active = new LogTextPoint(firstRemainingSeqId, 0);
        }

        if (startSeq < firstRemainingSeqId && _wordAnchorStart.SequenceId < firstRemainingSeqId)
        {
            _wordAnchorStart = new LogTextPoint(firstRemainingSeqId, 0);
        }
    }

    /// <summary>
    /// Returns whether <paramref name="sequenceId"/> lies within the selected sequence range.
    /// </summary>
    public bool IsRowInRange(long sequenceId)
    {
        if (!HasSelection)
        {
            return false;
        }

        var (startSeq, endSeq) = GetNormalizedSequenceRange();
        return sequenceId >= startSeq && sequenceId <= endSeq;
    }

    /// <summary>
    /// Computes the selected UTF-16 character span within <paramref name="sequenceId"/> for
    /// <see cref="LogSelectionKind.Stream"/> and <see cref="LogSelectionKind.FullRows"/> modes.
    /// </summary>
    public bool TryGetRowStreamSpan(long sequenceId, int rowTextLength, out TextSpan span)
    {
        span = default;
        if (!HasSelection || _kind is LogSelectionKind.None or LogSelectionKind.Column)
        {
            return false;
        }

        if (_kind == LogSelectionKind.FullRows)
        {
            var (startSeq, endSeq) = GetNormalizedSequenceRange();
            if (sequenceId < startSeq || sequenceId > endSeq)
            {
                return false;
            }

            span = new TextSpan(0, Math.Max(0, rowTextLength));
            return true;
        }

        var (start, end) = GetNormalizedEndpoints();
        if (sequenceId < start.SequenceId || sequenceId > end.SequenceId)
        {
            return false;
        }

        var safeLen = Math.Max(0, rowTextLength);
        var charStart = sequenceId == start.SequenceId ? Math.Clamp(start.CharOffset, 0, safeLen) : 0;
        var charEnd = sequenceId == end.SequenceId ? Math.Clamp(end.CharOffset, 0, safeLen) : safeLen;
        if (charEnd < charStart)
        {
            (charStart, charEnd) = (charEnd, charStart);
        }

        span = new TextSpan(charStart, charEnd - charStart);
        return span.Length > 0 || (start.SequenceId != end.SequenceId && sequenceId > start.SequenceId && sequenceId < end.SequenceId);
    }

    /// <summary>
    /// Extracts the selected text from <paramref name="buffer"/>.
    /// When <paramref name="includeMetadata"/> is <c>false</c>, uses WYSIWYG semantics:
    /// Stream copies exact selected text, Column copies column slices, and FullRows respects
    /// <paramref name="showTimestampsForFullRows"/>.
    /// </summary>
    public string ExtractSelectedText(
        LogFrameBuffer buffer,
        bool includeMetadata,
        bool showTimestampsForFullRows,
        Func<RenderedFrameItem, double, double, string>? columnSliceExtractor = null)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (!HasSelection || buffer.IsEmpty)
        {
            return string.Empty;
        }

        var (startSeq, endSeq) = GetNormalizedSequenceRange();
        var startIdx = buffer.FindLowerBoundIndex(startSeq);
        if (startIdx >= buffer.Count)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        var first = true;

        for (var i = startIdx; i < buffer.Count; i++)
        {
            var item = buffer[i];
            if (item.SequenceId > endSeq)
            {
                break;
            }

            string piece;
            if (_kind == LogSelectionKind.FullRows)
            {
                piece = item.FormatForCopy(includeMetadata || showTimestampsForFullRows);
            }
            else if (_kind == LogSelectionKind.Column)
            {
                var colText = columnSliceExtractor is not null
                    ? columnSliceExtractor(item, ColumnMinX, ColumnMaxX)
                    : item.PlainText;
                piece = includeMetadata
                    ? FormatWithMetadata(item, colText)
                    : colText;
            }
            else
            {
                var (start, end) = GetNormalizedEndpoints();
                var text = item.PlainText;
                var charStart = item.SequenceId == start.SequenceId ? Math.Clamp(start.CharOffset, 0, text.Length) : 0;
                var charEnd = item.SequenceId == end.SequenceId ? Math.Clamp(end.CharOffset, 0, text.Length) : text.Length;
                if (charEnd < charStart)
                {
                    (charStart, charEnd) = (charEnd, charStart);
                }

                var slice = text[charStart..charEnd];
                piece = includeMetadata
                    ? FormatWithMetadata(item, slice)
                    : slice;
            }

            if (!first)
            {
                sb.AppendLine();
            }

            sb.Append(piece);
            first = false;
        }

        return sb.ToString();
    }

    public static (int Start, int End) FindWordBounds(string text, int offset)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (0, 0);
        }

        var idx = Math.Clamp(offset, 0, text.Length - 1);
        var cls = ClassifyChar(text[idx]);

        var start = idx;
        while (start > 0 && ClassifyChar(text[start - 1]) == cls)
        {
            start--;
        }

        var end = idx + 1;
        while (end < text.Length && ClassifyChar(text[end]) == cls)
        {
            end++;
        }

        return (start, end);
    }

    private static int ClassifyChar(char c)
    {
        if (char.IsWhiteSpace(c))
        {
            return 0;
        }

        if (char.IsLetterOrDigit(c) || c == '_')
        {
            return c >= 0x2E80 ? 3 : 1;
        }

        return 2;
    }

    private static string FormatWithMetadata(RenderedFrameItem item, string text) =>
        $"[{item.TimestampText}] [{item.DirectionBadge}] {text}";

    private static LogTextPoint ClampOffset(LogTextPoint point) =>
        new(point.SequenceId, Math.Max(0, point.CharOffset));
}
