namespace ChingSerials.Core.Processing;

/// <summary>
/// Allocation-free O(1) detector that spots duplicate shell prompts caused by transmitting
/// CRLF (<c>\r\n</c>) to POSIX / embedded TTY shells:
/// <list type="bullet">
/// <item><description>Line-editing shells (<c>mksh</c>/<c>ash</c>/<c>bash</c> + <c>ONLCR</c>): delimited <c># \r\r\n</c> followed by timeout-flushed <c># </c> (either across two frames or bundled in one idle-timeout chunk).</description></item>
/// <item><description>Bare canonical TTY (<c>ICRNL</c> without echoing newline between prompts): concatenated unterminated prompts such as <c># # </c> or <c># \r# </c>.</description></item>
/// </list>
/// </summary>
public sealed class LineEndingMismatchDetector
{
    public const int MaxPromptBytes = 64;

    private readonly byte[] _candidateBuffer = new byte[MaxPromptBytes];
    private int _candidateLength;
    private bool _hasCandidate;
    private bool _armed;

    public bool IsArmed => _armed;

    public void Reset()
    {
        _armed = false;
        _hasCandidate = false;
        _candidateLength = 0;
    }

    public bool Observe(in DataFrame frame)
    {
        switch (frame.Direction)
        {
            case FrameDirection.Tx:
                HandleTx(frame.Payload.Span);
                return false;

            case FrameDirection.Rx:
                return _armed && HandleRx(frame.Payload.Span);

            case FrameDirection.Marker:
                Reset();
                return false;

            default:
                return false;
        }
    }

    private void HandleTx(ReadOnlySpan<byte> payload)
    {
        if (payload.Length >= 2
            && payload[^2] == (byte)'\r'
            && payload[^1] == (byte)'\n'
            && payload[..^2].IndexOf((byte)'\n') < 0)
        {
            _armed = true;
            _hasCandidate = false;
            _candidateLength = 0;
            return;
        }

        Reset();
    }

    private bool HandleRx(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return false;
        }

        if (payload[^1] == (byte)'\n')
        {
            var withoutFinalLf = payload[..^1];
            var prevLf = withoutFinalLf.LastIndexOf((byte)'\n');
            var lastLine = prevLf >= 0 ? withoutFinalLf[(prevLf + 1)..] : withoutFinalLf;
            var normalized = TrimEdgeLineBreaks(lastLine);

            if (IsValidPromptCandidate(normalized))
            {
                normalized.CopyTo(_candidateBuffer);
                _candidateLength = normalized.Length;
                _hasCandidate = true;
            }
            else
            {
                _hasCandidate = false;
                _candidateLength = 0;
            }

            return false;
        }

        var lastLf = payload.LastIndexOf((byte)'\n');
        if (lastLf >= 0)
        {
            var tail = TrimEdgeLineBreaks(payload[(lastLf + 1)..]);
            var beforeLastLf = payload[..lastLf];
            var prevLf = beforeLastLf.LastIndexOf((byte)'\n');
            var prevLine = TrimEdgeLineBreaks(prevLf >= 0 ? beforeLastLf[(prevLf + 1)..] : beforeLastLf);

            _hasCandidate = false;
            _candidateLength = 0;

            if ((LooksLikeShellPrompt(tail) && tail.SequenceEqual(prevLine))
                || IsDoubledBarePrompt(tail))
            {
                _armed = false;
                return true;
            }

            return false;
        }

        var partial = TrimEdgeLineBreaks(payload);

        var matchedPrevious = _hasCandidate
            && partial.Length == _candidateLength
            && LooksLikeShellPrompt(partial)
            && partial.SequenceEqual(_candidateBuffer.AsSpan(0, _candidateLength));

        _hasCandidate = false;
        _candidateLength = 0;

        if (matchedPrevious || IsDoubledBarePrompt(partial))
        {
            _armed = false;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Detects two identical shell prompts concatenated in a single unterminated frame
    /// (e.g. <c># # </c>, <c># \r# </c>, <c>root@dev:~# root@dev:~# </c>) on bare canonical TTYs.
    /// Requires a classic prompt terminator (<c>#</c>, <c>$</c>, <c>&gt;</c>, <c>%</c>)
    /// so repeated data bytes like <c>00</c>, <c>OKOK</c>, or <c>12:12:</c> never false-positive.
    /// </summary>
    private static bool IsDoubledBarePrompt(ReadOnlySpan<byte> span)
    {
        if (span.Length < 2 || span.Length > MaxPromptBytes * 2)
        {
            return false;
        }

        // Case 1: Separated by standalone CR inside the partial frame (e.g. "# \r# ").
        var lastCr = span.LastIndexOf((byte)'\r');
        if (lastCr > 0)
        {
            var right = TrimEdgeLineBreaks(span[(lastCr + 1)..]);
            var left = TrimEdgeLineBreaks(span[..lastCr]);
            var prevCr = left.LastIndexOf((byte)'\r');
            if (prevCr >= 0)
            {
                left = TrimEdgeLineBreaks(left[(prevCr + 1)..]);
            }

            if (LooksLikeShellPrompt(right) && right.SequenceEqual(left))
            {
                return true;
            }
        }

        // Case 2: Directly concatenated (e.g. "# # ", "$ $ ", "=> => ").
        if ((span.Length & 1) != 0)
        {
            return false;
        }

        var half = span.Length >> 1;
        var firstHalf = span[..half];
        var secondHalf = span[half..];
        return LooksLikeShellPrompt(firstHalf) && firstHalf.SequenceEqual(secondHalf);
    }

    private static bool LooksLikeShellPrompt(ReadOnlySpan<byte> span)
    {
        if (!IsValidPromptCandidate(span))
        {
            return false;
        }

        var end = span.Length;
        while (end > 0 && span[end - 1] == (byte)' ')
        {
            end--;
        }

        if (end == 0)
        {
            return false;
        }

        return span[end - 1] is (byte)'#' or (byte)'$' or (byte)'>' or (byte)'%';
    }

    private static ReadOnlySpan<byte> TrimEdgeLineBreaks(ReadOnlySpan<byte> span)
    {
        var start = 0;
        while (start < span.Length && span[start] == (byte)'\r')
        {
            start++;
        }

        var end = span.Length;
        while (end > start && (span[end - 1] == (byte)'\r' || span[end - 1] == (byte)'\n'))
        {
            end--;
        }

        return span[start..end];
    }

    private static bool IsValidPromptCandidate(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty || span.Length > MaxPromptBytes)
        {
            return false;
        }

        for (var i = 0; i < span.Length; i++)
        {
            var b = span[i];
            if (b > 0x20 && b != 0x7F)
            {
                return true;
            }
        }

        return false;
    }
}
