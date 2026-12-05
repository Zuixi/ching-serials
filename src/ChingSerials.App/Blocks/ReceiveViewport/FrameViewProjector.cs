using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;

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
                    var parsedRuns = AnsiSgrParser.Parse(decoded);
                    ansiRuns = TrimSingleTrailingLineBreak(parsedRuns, out plainText);
                }
                else
                {
                    plainText = TrimSingleTrailingLineBreak(AnsiSgrParser.Strip(decoded));
                }
            }
            else
            {
                plainText = TrimSingleTrailingLineBreak(decoded);
            }

            if (frame.Direction == FrameDirection.Tx)
            {
                if (ansiRuns is not null)
                {
                    ansiRuns = EscapeTxControlChars(ansiRuns, out plainText);
                }
                else
                {
                    plainText = EscapeTxControlChars(plainText);
                }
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

    private static int GetSingleTrailingLineBreakLength(ReadOnlySpan<char> text)
    {
        if (text.Length >= 2 && text[^2] == '\r' && text[^1] == '\n')
        {
            return 2;
        }

        if (text.Length >= 1 && (text[^1] == '\n' || text[^1] == '\r'))
        {
            return 1;
        }

        return 0;
    }

    private static string TrimSingleTrailingLineBreak(string text)
    {
        var trimLength = GetSingleTrailingLineBreakLength(text.AsSpan());
        return trimLength == 0 ? text : text[..^trimLength];
    }

    private static IReadOnlyList<AnsiTextRun>? TrimSingleTrailingLineBreak(
        IReadOnlyList<AnsiTextRun> runs,
        out string plainText)
    {
        var fullText = ConcatRunText(runs);
        var trimLength = GetSingleTrailingLineBreakLength(fullText.AsSpan());
        if (trimLength == 0)
        {
            plainText = fullText;
            return runs;
        }

        plainText = fullText[..^trimLength];
        if (plainText.Length == 0)
        {
            return null;
        }

        // Trim across trailing run boundaries (e.g. "\x1b[32mOK\r\x1b[0m\n") so neither '\r' nor '\n'
        // leaks into WinUI TextBlock as an extra blank line box.
        var remaining = trimLength;
        var lastKeptIndex = runs.Count - 1;
        string? trimmedLastText = null;

        while (lastKeptIndex >= 0 && remaining > 0)
        {
            var runText = runs[lastKeptIndex].Text;
            if (runText.Length <= remaining)
            {
                remaining -= runText.Length;
                lastKeptIndex--;
            }
            else
            {
                trimmedLastText = runText[..^remaining];
                remaining = 0;
            }
        }

        if (lastKeptIndex < 0)
        {
            return null;
        }

        var trimmed = new List<AnsiTextRun>(lastKeptIndex + 1);
        for (var i = 0; i < lastKeptIndex; i++)
        {
            trimmed.Add(runs[i]);
        }

        var lastRun = runs[lastKeptIndex];
        trimmed.Add(trimmedLastText is null ? lastRun : lastRun with { Text = trimmedLastText });
        return trimmed;
    }

    private static string EscapeTxControlChars(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var firstControl = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (IsNonPrintableTxControl(text[i]))
            {
                firstControl = i;
                break;
            }
        }

        if (firstControl < 0)
        {
            return text;
        }

        const string upperHex = "0123456789ABCDEF";
        var sb = new StringBuilder(text.Length + 8);
        sb.Append(text, 0, firstControl);
        for (var i = firstControl; i < text.Length; i++)
        {
            var c = text[i];
            if (IsNonPrintableTxControl(c))
            {
                var b = (byte)c;
                sb.Append(@"\x");
                sb.Append(upperHex[b >> 4]);
                sb.Append(upperHex[b & 0x0F]);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static IReadOnlyList<AnsiTextRun> EscapeTxControlChars(
        IReadOnlyList<AnsiTextRun> runs,
        out string plainText)
    {
        var anyChanged = false;
        List<AnsiTextRun>? updated = null;

        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            var escaped = EscapeTxControlChars(run.Text);
            if (!ReferenceEquals(escaped, run.Text))
            {
                if (!anyChanged)
                {
                    anyChanged = true;
                    updated = new List<AnsiTextRun>(runs.Count);
                    for (var j = 0; j < i; j++)
                    {
                        updated.Add(runs[j]);
                    }
                }

                updated!.Add(run with { Text = escaped });
            }
            else if (anyChanged)
            {
                updated!.Add(run);
            }
        }

        var finalRuns = anyChanged ? updated! : runs;
        plainText = ConcatRunText(finalRuns);
        return finalRuns;
    }

    private static bool IsNonPrintableTxControl(char c) =>
        (c < 0x20 && c is not ('\t' or '\r' or '\n')) || c == 0x7F;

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
