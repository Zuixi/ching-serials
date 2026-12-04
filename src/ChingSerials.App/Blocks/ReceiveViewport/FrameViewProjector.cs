using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed record SearchFilterOptions(
    string Query = "",
    bool IsFilterMode = false,
    bool CaseSensitive = false,
    bool UseRegex = false);

public sealed class RenderedFrameItem : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs _isSearchMatchChangedArgs = new(nameof(IsSearchMatch));
    private static readonly PropertyChangedEventArgs _isSelectedChangedArgs = new(nameof(IsSelected));
    private static readonly PropertyChangedEventArgs _isHoveredChangedArgs = new(nameof(IsHovered));
    private static readonly PropertyChangedEventArgs _showRowActionsChangedArgs = new(nameof(ShowRowActions));
    private static readonly PropertyChangedEventArgs _rxRuleChangedArgs = new(nameof(ShowRxSelectionRule));
    private static readonly PropertyChangedEventArgs _txRuleChangedArgs = new(nameof(ShowTxSelectionRule));
    private static readonly PropertyChangedEventArgs _markerRuleChangedArgs = new(nameof(ShowMarkerSelectionRule));

    private bool _isSearchMatch;
    private bool _isSelected;
    private bool _isHovered;
    private bool _isActionFocused;

    public event PropertyChangedEventHandler? PropertyChanged;

    public long SequenceId { get; init; }

    public FrameDirection Direction { get; init; }

    public byte ChannelId { get; init; }

    public string TimestampText { get; init; } = string.Empty;

    public bool ShowTimestamp { get; init; } = true;

    /// <summary>Agent-written note markers surface as <c>note: &lt;text&gt;</c> beside the [MCP] badge.</summary>
    public const string AgentNoteMarkerPrefix = "marker:agent_note:";

    public string DirectionBadge { get; init; } = string.Empty;

    /// <summary>
    /// True only for agent-originated TX frames and markers. RX never carries the badge, and no other
    /// <see cref="FrameOrigin"/> is badged in v2.1 (Spec 12 §8).
    /// </summary>
    public bool ShowMcpBadge { get; init; }

    public string PlainText { get; init; } = string.Empty;

    /// <summary>
    /// Text mode wraps prose payloads; HEX modes keep fixed columns and let the viewport scroll
    /// horizontally instead, so byte columns never shift as data arrives.
    /// </summary>
    public bool WrapsPayload { get; init; } = true;

    public IReadOnlyList<AnsiTextRun>? AnsiRuns { get; init; }

    public bool ShowRowActions => _isHovered || _isSelected || _isActionFocused;

    /// <summary>
    /// Selection reads as "what direction", not "act": the 2 px rule takes the direction signal color.
    /// </summary>
    public bool ShowRxSelectionRule => _isSelected && Direction == FrameDirection.Rx;

    public bool ShowTxSelectionRule => _isSelected && Direction == FrameDirection.Tx;

    public bool ShowMarkerSelectionRule => _isSelected && Direction == FrameDirection.Marker;

    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_isHovered != value)
            {
                _isHovered = value;
                PropertyChanged?.Invoke(this, _isHoveredChangedArgs);
                PropertyChanged?.Invoke(this, _showRowActionsChangedArgs);
            }
        }
    }

    /// <summary>
    /// Tracked apart from <see cref="IsHovered"/> so losing keyboard focus never clears a row the
    /// pointer is still inside.
    /// </summary>
    public bool IsActionFocused
    {
        get => _isActionFocused;
        set
        {
            if (_isActionFocused != value)
            {
                _isActionFocused = value;
                PropertyChanged?.Invoke(this, _showRowActionsChangedArgs);
            }
        }
    }

    public bool IsSearchMatch
    {
        get => _isSearchMatch;
        set
        {
            if (_isSearchMatch != value)
            {
                _isSearchMatch = value;
                PropertyChanged?.Invoke(this, _isSearchMatchChangedArgs);
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, _isSelectedChangedArgs);
                PropertyChanged?.Invoke(this, _showRowActionsChangedArgs);
                PropertyChanged?.Invoke(this, _rxRuleChangedArgs);
                PropertyChanged?.Invoke(this, _txRuleChangedArgs);
                PropertyChanged?.Invoke(this, _markerRuleChangedArgs);
            }
        }
    }

    // Serial frames carry ChannelId 0; bus frames are always Rx and get a channel badge instead.
    public bool IsRx => Direction == FrameDirection.Rx && ChannelId == BusChannelIds.Default;

    public bool IsTx => Direction == FrameDirection.Tx && ChannelId == BusChannelIds.Default;

    public bool IsMarker => Direction == FrameDirection.Marker && ChannelId == BusChannelIds.Default;

    public bool IsBusChannel => ChannelId != BusChannelIds.Default;

    public bool IsChannelA => ChannelId == BusChannelIds.ChannelA;

    public bool IsChannelB => ChannelId == BusChannelIds.ChannelB;

    public string FormatForCopy(bool includeTimestamp) =>
        includeTimestamp
            ? $"[{TimestampText}] [{DirectionBadge}] {PlainText}"
            : PlainText;
}

public sealed class CompiledSearchFilter
{
    private static readonly TimeSpan _regexMatchTimeout = TimeSpan.FromMilliseconds(200);

    private readonly SearchFilterOptions _options;
    private readonly Regex? _regex;

    private CompiledSearchFilter(SearchFilterOptions options, Regex? regex, bool isValid, string? errorMessage)
    {
        _options = options;
        _regex = regex;
        IsValid = isValid;
        ErrorMessage = errorMessage;
    }

    public static CompiledSearchFilter Empty { get; } = new(new SearchFilterOptions(), null, true, null);

    public SearchFilterOptions Options => _options;

    public bool HasQuery => !string.IsNullOrEmpty(_options.Query);

    public bool IsFilterMode => _options.IsFilterMode && HasQuery && IsValid;

    public bool IsValid { get; }

    public string? ErrorMessage { get; }

    public static CompiledSearchFilter Compile(SearchFilterOptions? options)
    {
        if (options is null || string.IsNullOrEmpty(options.Query))
        {
            return Empty;
        }

        if (!options.UseRegex)
        {
            return new CompiledSearchFilter(options, null, true, null);
        }

        try
        {
            var regexOptions = RegexOptions.CultureInvariant;
            if (!options.CaseSensitive)
            {
                regexOptions |= RegexOptions.IgnoreCase;
            }

            var regex = new Regex(options.Query, regexOptions, _regexMatchTimeout);
            return new CompiledSearchFilter(options, regex, true, null);
        }
        catch (RegexParseException ex)
        {
            return new CompiledSearchFilter(options, null, false, ex.Message);
        }
    }

    public bool IsMatch(string text)
    {
        if (!HasQuery || !IsValid || string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (_regex is not null)
        {
            try
            {
                return _regex.IsMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        var comparison = _options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return text.Contains(_options.Query, comparison);
    }
}

public static class FrameViewProjector
{
    public static RenderedFrameItem? Project(
        in DataFrame frame,
        DisplayOptions display,
        CompiledSearchFilter filter,
        out int rawByteCount,
        out int escapedByteCount,
        out int controlByteCount,
        string? channelAAlias = null,
        string? channelBAlias = null)
    {
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(filter);

        rawByteCount = 0;
        escapedByteCount = 0;
        controlByteCount = 0;

        // Bus Monitor channel filter: hide frames from the other channel. SequenceId ordering is
        // preserved because filtering only drops rows; it never sorts or reorders them.
        if (display.BusChannelFilter != 0 && frame.ChannelId != display.BusChannelFilter)
        {
            return null;
        }

        if (!display.ShowTxFrames && frame.Direction == FrameDirection.Tx)
        {
            return null;
        }

        var span = frame.Payload.Span;
        string plainText;
        IReadOnlyList<AnsiTextRun>? ansiRuns = null;

        if (frame.Direction == FrameDirection.Marker)
        {
            plainText = FormatMarkerPayload(span);
            if (frame.Origin == FrameOrigin.Mcp
                && plainText.StartsWith(RenderedFrameItem.AgentNoteMarkerPrefix, StringComparison.Ordinal))
            {
                var note = plainText[RenderedFrameItem.AgentNoteMarkerPrefix.Length..].TrimStart();
                plainText = $"note: {note}";
            }
        }
        else if (display.ViewMode == ReceiveViewMode.Hex)
        {
            plainText = HexCodec.FormatHex(span);
        }
        else if (display.ViewMode == ReceiveViewMode.HexAscii)
        {
            plainText = HexCodec.FormatHexAscii(span);
        }
        else
        {
            var decoded = EncodingRegistry.DecodeWithHexEscape(span, display.Encoding, out escapedByteCount);
            if (frame.Direction == FrameDirection.Rx)
            {
                rawByteCount = span.Length;
                controlByteCount = GarbledDataDetector.CountUnexpectedControlBytes(span);
            }

            var hasEsc = decoded.Contains('\x1b', StringComparison.Ordinal);
            if (hasEsc)
            {
                if (display.ParseAnsiColors)
                {
                    ansiRuns = AnsiSgrParser.Parse(decoded);
                    plainText = ConcatRunText(ansiRuns);
                }
                else
                {
                    plainText = AnsiSgrParser.Strip(decoded);
                }
            }
            else
            {
                plainText = decoded;
            }
        }

        var isMatch = filter.HasQuery && filter.IsValid && filter.IsMatch(plainText);
        if (filter.IsFilterMode && !isMatch)
        {
            return null;
        }

        var badge = frame.ChannelId switch
        {
            BusChannelIds.ChannelA => string.IsNullOrWhiteSpace(channelAAlias) ? "A" : channelAAlias,
            BusChannelIds.ChannelB => string.IsNullOrWhiteSpace(channelBAlias) ? "B" : channelBAlias,
            _ => frame.Direction switch
            {
                FrameDirection.Rx => "RX",
                FrameDirection.Tx => "TX",
                FrameDirection.Marker => "SYS",
                _ => "UNK",
            },
        };

        return new RenderedFrameItem
        {
            SequenceId = frame.SequenceId,
            Direction = frame.Direction,
            ChannelId = frame.ChannelId,
            TimestampText = frame.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            ShowTimestamp = display.ShowTimestamps,
            DirectionBadge = badge,
            PlainText = plainText,
            ShowMcpBadge = frame.Origin == FrameOrigin.Mcp
                && frame.Direction is FrameDirection.Tx or FrameDirection.Marker,
            AnsiRuns = ansiRuns,
            IsSearchMatch = isMatch,
            WrapsPayload = display.ViewMode == ReceiveViewMode.Text,
        };
    }

    public static List<RenderedFrameItem> ProjectAll(
        IReadOnlyList<DataFrame> frames,
        DisplayOptions display,
        CompiledSearchFilter filter,
        CancellationToken ct = default) =>
        ProjectAll(frames, display, filter, channelAAlias: null, channelBAlias: null, ct);

    public static List<RenderedFrameItem> ProjectAll(
        IReadOnlyList<DataFrame> frames,
        DisplayOptions display,
        CompiledSearchFilter filter,
        string? channelAAlias,
        string? channelBAlias,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(filter);

        var result = new List<RenderedFrameItem>(frames.Count);
        for (var i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var frame = frames[i];
            var projected = Project(
                in frame,
                display,
                filter,
                out _,
                out _,
                out _,
                channelAAlias,
                channelBAlias);
            if (projected is not null)
            {
                result.Add(projected);
            }
        }

        return result;
    }

    private static string FormatMarkerPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(payload);
    }

    private static string ConcatRunText(IReadOnlyList<AnsiTextRun> runs)
    {
        if (runs.Count == 0)
        {
            return string.Empty;
        }

        if (runs.Count == 1)
        {
            return runs[0].Text;
        }

        var totalLength = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            totalLength += runs[i].Text.Length;
        }

        var sb = new StringBuilder(totalLength);
        for (var i = 0; i < runs.Count; i++)
        {
            sb.Append(runs[i].Text);
        }

        return sb.ToString();
    }
}

public readonly record struct FrameBatchTickResult(
    bool WasReset,
    int AddedCount,
    int RawRxBytes,
    int EscapedRxBytes,
    int UnexpectedControlBytes);

public sealed class FrameBatchPumpEngine
{
    public const int DefaultMaxPullPerTick = 500;

    private readonly List<DataFrame> _scratch = new(DefaultMaxPullPerTick);
    private long _lastRenderedSequenceId;
    private int _lastKnownStoreCount;

    public long LastRenderedSequenceId => _lastRenderedSequenceId;

    public void ResetCursor(long sequenceId, int storeCount)
    {
        _lastRenderedSequenceId = sequenceId;
        _lastKnownStoreCount = storeCount;
    }

    public FrameBatchTickResult PullDelta(
        IRawFrameStore store,
        DisplayOptions display,
        CompiledSearchFilter filter,
        List<RenderedFrameItem> outItems,
        int maxPullPerTick = DefaultMaxPullPerTick,
        string? channelAAlias = null,
        string? channelBAlias = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(outItems);

        outItems.Clear();

        var latest = store.LatestSequenceId;
        var count = store.Count;
        var oldest = store.OldestSequenceId;

        if (count == 0)
        {
            var wasCleared = _lastKnownStoreCount > 0;
            _lastKnownStoreCount = 0;
            _lastRenderedSequenceId = latest;
            return new FrameBatchTickResult(WasReset: wasCleared, 0, 0, 0, 0);
        }

        if (latest == _lastRenderedSequenceId && _lastKnownStoreCount > 0)
        {
            return default;
        }

        var wrappedOrFirst = _lastRenderedSequenceId > 0 && oldest > _lastRenderedSequenceId + 1;
        if (wrappedOrFirst)
        {
            var all = store.SnapshotAll();
            var rawTotal = 0;
            var escapedTotal = 0;
            var controlTotal = 0;

            for (var i = 0; i < all.Count; i++)
            {
                var frame = all[i];
                var projected = FrameViewProjector.Project(
                    in frame,
                    display,
                    filter,
                    out var raw,
                    out var escaped,
                    out var ctrl,
                    channelAAlias,
                    channelBAlias);
                rawTotal += raw;
                escapedTotal += escaped;
                controlTotal += ctrl;
                if (projected is not null)
                {
                    outItems.Add(projected);
                }
            }

            _lastRenderedSequenceId = all.Count > 0 ? all[^1].SequenceId : latest;
            _lastKnownStoreCount = count;
            return new FrameBatchTickResult(WasReset: true, outItems.Count, rawTotal, escapedTotal, controlTotal);
        }

        _scratch.Clear();
        var pulled = store.CopySince(_lastRenderedSequenceId, _scratch, maxPullPerTick);
        if (pulled == 0)
        {
            return default;
        }

        var rawBytes = 0;
        var escapedBytes = 0;
        var controlBytes = 0;

        for (var i = 0; i < _scratch.Count; i++)
        {
            var frame = _scratch[i];
            var projected = FrameViewProjector.Project(
                in frame,
                display,
                filter,
                out var raw,
                out var escaped,
                out var ctrl,
                channelAAlias,
                channelBAlias);
            rawBytes += raw;
            escapedBytes += escaped;
            controlBytes += ctrl;
            if (projected is not null)
            {
                outItems.Add(projected);
            }
        }

        _lastRenderedSequenceId = _scratch[^1].SequenceId;
        _lastKnownStoreCount = count;

        return new FrameBatchTickResult(WasReset: false, outItems.Count, rawBytes, escapedBytes, controlBytes);
    }
}
