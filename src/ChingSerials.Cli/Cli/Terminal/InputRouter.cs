using System.Text;

namespace ChingSerials.Cli.Cli.Terminal;

/// <summary>Discriminator for <see cref="InputAction"/>.</summary>
internal enum InputActionKind : byte
{
    Forward = 0,
    Exit,
    Chord,
    ChordCancelled,
    ShowHelp,
}

/// <summary>
/// Ordered action emitted by <see cref="InputRouter"/>. Only <see cref="Kind"/> is normative;
/// payload members are meaningful only for their matching kind.
/// </summary>
internal readonly record struct InputAction(
    InputActionKind Kind,
    string? Text,
    char? Key,
    bool TimedOut)
{
    public static InputAction Forward(string text) => new(InputActionKind.Forward, text, null, false);

    public static InputAction Exit { get; } = new(InputActionKind.Exit, null, null, false);

    public static InputAction Chord(char key) => new(InputActionKind.Chord, null, key, false);

    public static InputAction ChordCancelled(char? key, bool timedOut) =>
        new(InputActionKind.ChordCancelled, null, key, timedOut);

    public static InputAction ShowHelp { get; } = new(InputActionKind.ShowHelp, null, null, false);
}

/// <summary>
/// Pure, sequence-aware translator from raw console input chunks to ordered
/// <see cref="InputAction"/> values (Spec 13 §5.2).
/// </summary>
/// <remarks>
/// Bracketed-paste delimiters are stripped, the exit key is scanned unconditionally outside a
/// bracketed paste, and partial VT sequences are held for at most 30 ms so a bare <c>Esc</c>
/// never stalls. Callers serialize <see cref="ProcessChunk"/> and <see cref="FlushPending"/>
/// under <see cref="SyncRoot"/> (the per-router lock shared with the flush timer); the methods
/// also take the same lock, which is reentrant on the same thread.
/// </remarks>
internal sealed class InputRouter
{
    private const int RawPasteCharacterThreshold = 32;
    private const char EscapeCharacter = '\x1B';

    private static readonly TimeSpan _pendingPrefixTimeout = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan _chordTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _pasteWatchdogTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _rawPasteWindow = TimeSpan.FromMilliseconds(100);

    private static readonly InputAction _exitAction = InputAction.Exit;

    private readonly char _escapeKey;
    private readonly char? _commandKey;
    private readonly TimeProvider _timeProvider;
    private readonly bool _filterNonKeyboardReports;
    private readonly Func<bool>? _forwardBracketedPasteDelimiters;
    private readonly StringBuilder _pending = new();
    private readonly List<RawPasteSegment> _rawPasteSegments = [];

    private DateTimeOffset? _pendingSinceUtc;
    private char? _carriedHighSurrogate;
    private bool _inBracketedPaste;
    private bool _forwardCurrentPasteDelimiters;
    private DateTimeOffset _lastNonEscapeInputUtc;
    private bool _chordArmed;
    private DateTimeOffset _chordArmedAtUtc;
    private int _rawPasteWindowCount;
    private int _chunkNonVtCount;

    public InputRouter(
        char escapeKey = '\x1D',
        char? commandKey = '\x1E',
        TimeProvider? timeProvider = null,
        bool filterNonKeyboardReports = true,
        Func<bool>? forwardBracketedPasteDelimiters = null)
    {
        _escapeKey = escapeKey;
        _commandKey = commandKey;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _filterNonKeyboardReports = filterNonKeyboardReports;
        _forwardBracketedPasteDelimiters = forwardBracketedPasteDelimiters;
        _lastNonEscapeInputUtc = _timeProvider.GetUtcNow();
    }

    /// <summary>Per-router lock shared by the reader thread and the 30 ms flush timer.</summary>
    public Lock SyncRoot { get; } = new();

    public bool HasPendingPrefix => _pending.Length > 0 || _carriedHighSurrogate.HasValue;

    public bool IsChordArmed => _chordArmed;

    public bool IsInBracketedPaste => _inBracketedPaste;

    /// <summary>Processes one console read chunk and returns its ordered actions.</summary>
    public IReadOnlyList<InputAction> ProcessChunk(ReadOnlySpan<char> chunk)
    {
        lock (SyncRoot)
        {
            var actions = new List<InputAction>();
            var text = new StringBuilder();
            var now = _timeProvider.GetUtcNow();
            _chunkNonVtCount = 0;
            BeginRawPasteSegment(now);

            // Anti-lockout: never let an unterminated paste make the exit key ineffective.
            if (_inBracketedPaste && now - _lastNonEscapeInputUtc >= _pasteWatchdogTimeout)
            {
                _inBracketedPaste = false;
                _forwardCurrentPasteDelimiters = false;
            }

            var index = ReleaseCarriedSurrogate(chunk, text, actions, now);
            while (index < chunk.Length)
            {
                var current = chunk[index];

                if (_pending.Length > 0)
                {
                    var continuation = ContinuePending(chunk, ref index, text, actions, now);
                    if (continuation == PendingContinuation.Stop)
                    {
                        return actions;
                    }

                    if (continuation == PendingContinuation.Advanced)
                    {
                        index++;
                        continue;
                    }
                }

                if (!_inBracketedPaste && current == _escapeKey)
                {
                    _chordArmed = false;
                    FlushText(text, actions);
                    actions.Add(_exitAction);
                    return actions;
                }

                if (!_inBracketedPaste && _commandKey is char commandKey && current == commandKey)
                {
                    ProcessCommandKey(text, actions, now);
                    index++;
                    continue;
                }

                if (current == EscapeCharacter)
                {
                    ExpireChordIfTimedOut(text, actions, now);
                    _pending.Append(current);
                    _pendingSinceUtc ??= now;
                    index++;
                    continue;
                }

                if (_chordArmed)
                {
                    if (char.IsHighSurrogate(current))
                    {
                        if (!ExpireChordIfTimedOut(text, actions, now))
                        {
                            if (index == chunk.Length - 1)
                            {
                                _carriedHighSurrogate = current;
                                _pendingSinceUtc ??= now;
                                index++;
                                continue;
                            }

                            _chordArmed = false;
                            FlushText(text, actions);
                            actions.Add(InputAction.ChordCancelled(null, timedOut: false));
                            index += char.IsLowSurrogate(chunk[index + 1]) ? 2 : 1;
                            continue;
                        }
                    }
                    else if (TryHandleChordCharacter(current, text, actions, now))
                    {
                        index++;
                        continue;
                    }
                }

                if (char.IsHighSurrogate(current))
                {
                    if (index == chunk.Length - 1)
                    {
                        _carriedHighSurrogate = current;
                        _pendingSinceUtc ??= now;
                        index++;
                        continue;
                    }

                    if (char.IsLowSurrogate(chunk[index + 1]))
                    {
                        AppendLiteral(text, current, now);
                        AppendLiteral(text, chunk[index + 1], now);
                        index += 2;
                        continue;
                    }
                }

                AppendLiteral(text, current, now);
                index++;
            }

            FlushText(text, actions);
            return actions;
        }
    }

    /// <summary>
    /// Releases a held bare <c>Esc</c>/partial VT prefix (and a held high surrogate) once the
    /// 30 ms disambiguation window elapsed, and cancels an armed chord after its 2 s window.
    /// </summary>
    public IReadOnlyList<InputAction> FlushPending()
    {
        lock (SyncRoot)
        {
            var actions = new List<InputAction>();
            var now = _timeProvider.GetUtcNow();

            if (_pendingSinceUtc is { } since && now - since >= _pendingPrefixTimeout)
            {
                if (_carriedHighSurrogate is char carried)
                {
                    _carriedHighSurrogate = null;
                    if (_chordArmed && since - _chordArmedAtUtc < _chordTimeout)
                    {
                        _chordArmed = false;
                        actions.Add(InputAction.ChordCancelled(null, timedOut: false));
                    }
                    else
                    {
                        if (_chordArmed)
                        {
                            _chordArmed = false;
                            actions.Add(InputAction.ChordCancelled(null, timedOut: true));
                        }

                        actions.Add(InputAction.Forward(carried.ToString()));
                        _lastNonEscapeInputUtc = now;
                    }
                }

                if (_pending.Length > 0)
                {
                    if (_chordArmed && since - _chordArmedAtUtc < _chordTimeout)
                    {
                        var key = _pending.Length == 1 ? EscapeCharacter : (char?)null;
                        _chordArmed = false;
                        _pending.Clear();
                        actions.Add(InputAction.ChordCancelled(key, timedOut: false));
                    }
                    else
                    {
                        if (_chordArmed)
                        {
                            _chordArmed = false;
                            actions.Add(InputAction.ChordCancelled(null, timedOut: true));
                        }

                        actions.Add(InputAction.Forward(_pending.ToString()));
                        _pending.Clear();
                        _lastNonEscapeInputUtc = now;
                    }
                }

                _pendingSinceUtc = null;
            }

            if (_chordArmed && now - _chordArmedAtUtc >= _chordTimeout)
            {
                _chordArmed = false;
                actions.Add(InputAction.ChordCancelled(null, timedOut: true));
            }

            return actions;
        }
    }

    private int ReleaseCarriedSurrogate(
        ReadOnlySpan<char> chunk,
        StringBuilder text,
        List<InputAction> actions,
        DateTimeOffset now)
    {
        if (_carriedHighSurrogate is not char carried || chunk.IsEmpty)
        {
            return 0;
        }

        _carriedHighSurrogate = null;
        if (_pending.Length == 0)
        {
            _pendingSinceUtc = null;
        }

        if (_chordArmed && !ExpireChordIfTimedOut(text, actions, now))
        {
            _chordArmed = false;
            FlushText(text, actions);
            actions.Add(InputAction.ChordCancelled(null, timedOut: false));
            return char.IsLowSurrogate(chunk[0]) ? 1 : 0;
        }

        if (char.IsLowSurrogate(chunk[0]))
        {
            AppendLiteral(text, carried, now);
            AppendLiteral(text, chunk[0], now);
            return 1;
        }

        AppendLiteral(text, carried, now);
        return 0;
    }

    private PendingContinuation ContinuePending(
        ReadOnlySpan<char> chunk,
        ref int index,
        StringBuilder text,
        List<InputAction> actions,
        DateTimeOffset now)
    {
        var current = chunk[index];
        if (!_inBracketedPaste && current == _escapeKey)
        {
            ClearPending();
            _chordArmed = false;
            FlushText(text, actions);
            actions.Add(_exitAction);
            return PendingContinuation.Stop;
        }

        if (!_inBracketedPaste && _commandKey is char commandKey && current == commandKey)
        {
            if (_chordArmed && !ExpireChordIfTimedOut(text, actions, now))
            {
                var key = _pending.Length == 1 ? EscapeCharacter : (char?)null;
                _chordArmed = false;
                ClearPending();
                FlushText(text, actions);
                actions.Add(InputAction.ChordCancelled(key, timedOut: false));
                return PendingContinuation.Reprocess;
            }

            ReleasePending(text, now);
            return PendingContinuation.Reprocess;
        }

        var extension = ExtendPending(current);
        switch (extension)
        {
            case PendingExtension.Incomplete:
                _pendingSinceUtc ??= now;
                return PendingContinuation.Advanced;

            case PendingExtension.CompleteToken:
                if (!_inBracketedPaste && _filterNonKeyboardReports)
                {
                    if (IsNonKeyboardReport(_pending))
                    {
                        // Drop terminal-generated mouse/focus reports without disarming an armed chord.
                        ClearPending();
                        return PendingContinuation.Advanced;
                    }

                    if (IsX10MousePrefix(_pending) && HasValidSameChunkX10Payload(chunk, index))
                    {
                        // X10 mouse reports arrive atomically as ESC[M followed by 3 code units >= 0x20.
                        // Requiring all 3 payload code units in the same read chunk prevents swallowing
                        // subsequent user keystrokes typed after a standalone ESC[M.
                        ClearPending();
                        index += 3;
                        return PendingContinuation.Advanced;
                    }
                }

                if (_chordArmed && !ExpireChordIfTimedOut(text, actions, now))
                {
                    if (IsTerminalReply(_pending))
                    {
                        FlushText(text, actions);
                        actions.Add(InputAction.Forward(_pending.ToString()));
                        ClearPending();
                        _lastNonEscapeInputUtc = now;
                        return PendingContinuation.Advanced;
                    }

                    _chordArmed = false;
                    ClearPending();
                    FlushText(text, actions);
                    actions.Add(InputAction.ChordCancelled(null, timedOut: false));
                    return PendingContinuation.Advanced;
                }

                FlushText(text, actions);
                actions.Add(InputAction.Forward(_pending.ToString()));
                ClearPending();
                _lastNonEscapeInputUtc = now;
                return PendingContinuation.Advanced;

            case PendingExtension.CompletePasteEnter:
                if (_chordArmed)
                {
                    var timedOut = now - _chordArmedAtUtc >= _chordTimeout;
                    _chordArmed = false;
                    FlushText(text, actions);
                    actions.Add(InputAction.ChordCancelled(null, timedOut));
                }

                if (_inBracketedPaste)
                {
                    // Anti-lockout: a second CSI 200~ without CSI 201~ returns to Ground.
                    _inBracketedPaste = false;
                    _forwardCurrentPasteDelimiters = false;
                }
                else
                {
                    _inBracketedPaste = true;
                    _forwardCurrentPasteDelimiters = _forwardBracketedPasteDelimiters?.Invoke() == true;
                    if (_forwardCurrentPasteDelimiters)
                    {
                        FlushText(text, actions);
                        actions.Add(InputAction.Forward(_pending.ToString()));
                    }
                }

                ClearPending();
                return PendingContinuation.Advanced;

            case PendingExtension.CompletePasteLeave:
                var shouldForwardLeave = _inBracketedPaste && _forwardCurrentPasteDelimiters;
                _inBracketedPaste = false;
                _forwardCurrentPasteDelimiters = false;
                if (shouldForwardLeave)
                {
                    FlushText(text, actions);
                    actions.Add(InputAction.Forward(_pending.ToString()));
                }

                ClearPending();
                return PendingContinuation.Advanced;

            default:
                if (_chordArmed && !ExpireChordIfTimedOut(text, actions, now))
                {
                    var key = _pending.Length == 1 ? EscapeCharacter : (char?)null;
                    _chordArmed = false;
                    ClearPending();
                    FlushText(text, actions);
                    actions.Add(InputAction.ChordCancelled(key, timedOut: false));
                    return PendingContinuation.Reprocess;
                }

                ReleasePending(text, now);
                return PendingContinuation.Reprocess;
        }
    }

    private bool ExpireChordIfTimedOut(StringBuilder text, List<InputAction> actions, DateTimeOffset now)
    {
        if (!_chordArmed || now - _chordArmedAtUtc < _chordTimeout)
        {
            return false;
        }

        _chordArmed = false;
        FlushText(text, actions);
        actions.Add(InputAction.ChordCancelled(null, timedOut: true));
        return true;
    }

    /// <summary>
    /// Recognizes host terminal replies to <c>CSI 6n</c> (CPR: <c>ESC[row;colR</c>) and
    /// <c>CSI 5n</c> (DSR: <c>ESC[0n</c>/<c>ESC[3n</c>) so an in-flight probe response never
    /// disrupts an armed chord or leaks split bytes.
    /// </summary>
    private static bool IsTerminalReply(StringBuilder pending)
    {
        if (pending.Length < 4 || pending[0] != EscapeCharacter || pending[1] != '[')
        {
            return false;
        }

        var final = pending[^1];
        if (final == 'n')
        {
            return pending.Length == 4 && pending[2] is '0' or '3';
        }

        if (final != 'R')
        {
            return false;
        }

        var semicolonIndex = -1;
        for (var i = 2; i < pending.Length - 1; i++)
        {
            var ch = pending[i];
            if (ch == ';')
            {
                if (semicolonIndex >= 0)
                {
                    return false;
                }

                semicolonIndex = i;
            }
            else if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return semicolonIndex > 2 && semicolonIndex < pending.Length - 2;
    }

    /// <summary>
    /// Recognizes non-keyboard host-terminal reports (SGR mouse <c>ESC[&lt;b;x;yM/m</c>, urxvt
    /// mouse <c>ESC[b;x;yM</c>, and focus events <c>ESC[I</c>/<c>ESC[O</c>) that must be dropped
    /// in non-raw VT modes as defense-in-depth against stale host mouse/focus tracking.
    /// </summary>
    private static bool IsNonKeyboardReport(StringBuilder pending)
    {
        if (pending.Length < 3 || pending[0] != EscapeCharacter || pending[1] != '[')
        {
            return false;
        }

        var final = pending[^1];
        if (pending.Length == 3 && final is 'I' or 'O')
        {
            return true;
        }

        if (pending[2] == '<' && final is 'M' or 'm')
        {
            return HasThreeDecimalParams(pending, startIndex: 3, endExclusive: pending.Length - 1);
        }

        if (final == 'M')
        {
            return HasThreeDecimalParams(pending, startIndex: 2, endExclusive: pending.Length - 1);
        }

        return false;
    }

    /// <summary>Recognizes the <c>ESC[M</c> prefix of an X10 mouse report (<c>ESC[M Cb Cx Cy</c>).</summary>
    private static bool IsX10MousePrefix(StringBuilder pending) =>
        pending.Length == 3
        && pending[0] == EscapeCharacter
        && pending[1] == '['
        && pending[2] == 'M';

    /// <summary>
    /// Verifies that 3 valid X10 payload code units (<c>&gt;= 0x20</c>, non-surrogate so an
    /// orphaned <c>ESC[M</c> before emoji never splits a UTF-16 pair) immediately follow <c>M</c>
    /// within the same read chunk.
    /// </summary>
    private static bool HasValidSameChunkX10Payload(ReadOnlySpan<char> chunk, int mIndex)
    {
        if (mIndex + 3 >= chunk.Length)
        {
            return false;
        }

        for (var offset = 1; offset <= 3; offset++)
        {
            var ch = chunk[mIndex + offset];
            if (ch < ' ' || char.IsSurrogate(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasThreeDecimalParams(StringBuilder pending, int startIndex, int endExclusive)
    {
        if (startIndex >= endExclusive)
        {
            return false;
        }

        var parts = 1;
        var currentDigits = 0;
        for (var i = startIndex; i < endExclusive; i++)
        {
            var ch = pending[i];
            if (ch == ';')
            {
                if (currentDigits == 0)
                {
                    return false;
                }

                parts++;
                if (parts > 3)
                {
                    return false;
                }

                currentDigits = 0;
            }
            else if (ch is >= '0' and <= '9')
            {
                currentDigits++;
            }
            else
            {
                return false;
            }
        }

        return parts == 3 && currentDigits > 0;
    }

    private PendingExtension ExtendPending(char current)
    {
        if (_pending.Length == 1)
        {
            return current is '[' or 'O'
                ? AppendAndContinue(current)
                : PendingExtension.Invalid;
        }

        if (_pending[1] == 'O')
        {
            return current is >= '\x40' and <= '\x7E'
                ? AppendAndCompleteToken(current)
                : PendingExtension.Invalid;
        }

        if (current is >= '\x30' and <= '\x3F' or >= '\x20' and <= '\x2F')
        {
            return AppendAndContinue(current);
        }

        if (current is >= '\x40' and <= '\x7E')
        {
            return AppendAndCompleteCsi(current);
        }

        return PendingExtension.Invalid;
    }

    private PendingExtension AppendAndContinue(char current)
    {
        _pending.Append(current);
        return PendingExtension.Incomplete;
    }

    private PendingExtension AppendAndCompleteToken(char current)
    {
        _pending.Append(current);
        return PendingExtension.CompleteToken;
    }

    private PendingExtension AppendAndCompleteCsi(char current)
    {
        _pending.Append(current);
        if (_pending.Length == 6
            && _pending[2] == '2'
            && _pending[3] == '0'
            && _pending[5] == '~')
        {
            if (_pending[4] == '0')
            {
                return PendingExtension.CompletePasteEnter;
            }

            if (_pending[4] == '1')
            {
                return PendingExtension.CompletePasteLeave;
            }
        }

        return PendingExtension.CompleteToken;
    }

    private void ProcessCommandKey(StringBuilder text, List<InputAction> actions, DateTimeOffset now)
    {
        if (_chordArmed)
        {
            if (now - _chordArmedAtUtc >= _chordTimeout)
            {
                _chordArmed = false;
                FlushText(text, actions);
                actions.Add(InputAction.ChordCancelled(null, timedOut: true));
            }
            else
            {
                _chordArmed = false;
                AppendCommandKeyLiteral(text, now);
                return;
            }
        }

        // A raw clipboard paste on hosts without bracketed paste is indistinguishable from typing;
        // forwarding the command key literally avoids arming chords from a pasted block.
        if (_chunkNonVtCount >= RawPasteCharacterThreshold
            || _rawPasteWindowCount >= RawPasteCharacterThreshold)
        {
            AppendCommandKeyLiteral(text, now);
            return;
        }

        _chordArmed = true;
        _chordArmedAtUtc = now;
    }

    private bool TryHandleChordCharacter(
        char current,
        StringBuilder text,
        List<InputAction> actions,
        DateTimeOffset now)
    {
        if (now - _chordArmedAtUtc >= _chordTimeout)
        {
            _chordArmed = false;
            FlushText(text, actions);
            actions.Add(InputAction.ChordCancelled(null, timedOut: true));
            return false;
        }

        _chordArmed = false;
        FlushText(text, actions);

        var lower = char.ToLowerInvariant(current);
        if (lower is 'b' or 'd' or 'r' or 'c' or 's' or 'x')
        {
            actions.Add(InputAction.Chord(lower));
        }
        else if (current == '?')
        {
            actions.Add(InputAction.ShowHelp);
        }
        else
        {
            actions.Add(InputAction.ChordCancelled(current, timedOut: false));
        }

        return true;
    }

    private void AppendLiteral(StringBuilder text, char value, DateTimeOffset now)
    {
        text.Append(value);

        // Isolated exit-key presses while an unterminated paste is open must never refresh the
        // watchdog, otherwise frantic Ctrl+] taps could starve it forever.
        if (value != _escapeKey)
        {
            CountNonVtInput(now);
        }
    }

    private void AppendCommandKeyLiteral(StringBuilder text, DateTimeOffset now)
    {
        if (_commandKey is char commandKey)
        {
            text.Append(commandKey);
            CountNonVtInput(now);
        }
    }

    private void CountNonVtInput(DateTimeOffset now)
    {
        _chunkNonVtCount++;

        var last = _rawPasteSegments.Count - 1;
        var segment = _rawPasteSegments[last];
        _rawPasteSegments[last] = segment with { Count = segment.Count + 1 };
        _rawPasteWindowCount++;
        _lastNonEscapeInputUtc = now;
    }

    private void BeginRawPasteSegment(DateTimeOffset now)
    {
        var removeCount = 0;
        while (removeCount < _rawPasteSegments.Count
               && now - _rawPasteSegments[removeCount].Timestamp > _rawPasteWindow)
        {
            _rawPasteWindowCount -= _rawPasteSegments[removeCount].Count;
            removeCount++;
        }

        if (removeCount > 0)
        {
            _rawPasteSegments.RemoveRange(0, removeCount);
        }

        _rawPasteSegments.Add(new RawPasteSegment(now, 0));
    }

    private void ReleasePending(StringBuilder text, DateTimeOffset now)
    {
        for (var i = 0; i < _pending.Length; i++)
        {
            AppendLiteral(text, _pending[i], now);
        }

        ClearPending();
    }

    private void ClearPending()
    {
        _pending.Clear();
        _pendingSinceUtc = null;
    }

    private static void FlushText(StringBuilder text, List<InputAction> actions)
    {
        if (text.Length == 0)
        {
            return;
        }

        actions.Add(InputAction.Forward(text.ToString()));
        text.Clear();
    }

    private enum PendingContinuation : byte
    {
        Advanced = 0,
        Reprocess,
        Stop,
    }

    private enum PendingExtension : byte
    {
        Incomplete = 0,
        CompleteToken,
        CompletePasteEnter,
        CompletePasteLeave,
        Invalid,
    }

    private readonly record struct RawPasteSegment(DateTimeOffset Timestamp, int Count);
}
