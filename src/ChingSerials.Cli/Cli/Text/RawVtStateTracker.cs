using System.Buffers;

namespace ChingSerials.Cli.Cli.Text;

/// <summary>Active alternate-screen buffer state observed on <c>--vt raw</c> console output.</summary>
internal enum RawAltScreenMode : byte
{
    None = 0,
    Mode1049,
    Mode1047Or47,
}

/// <summary>
/// Lightweight, zero-allocation observer for <c>--vt raw</c> console output. Never mutates device
/// bytes; tracks only the host-terminal modes that need conditional teardown on exit (alternate
/// screen, scroll region, cursor style) plus whether the device itself enabled bracketed paste
/// (<c>CSI ?2004h</c>) so <c>InputRouter</c> can forward paste delimiters only when the remote TUI
/// requested them.
/// </summary>
/// <remarks>
/// Fast path: while in <c>Ground</c>, chunks without <c>ESC</c> skip the state machine in a single
/// vectorized <see cref="MemoryExtensions.IndexOf{T}(ReadOnlySpan{T}, T)"/> call. Keep CSI/private-
/// mode parsing conventions aligned with <see cref="VtStreamFilter"/> (which owns allow-list
/// sanitizing for <c>--vt safe</c> / <c>--vt strip</c>).
/// </remarks>
internal sealed class RawVtStateTracker
{
    private const int CsiBufferCap = 64;
    private const int DroppedStringCap = 4096;

    private static readonly SearchValues<char> _oscTerminatorOrEsc = SearchValues.Create("\u001b\u009c\u0018\u001a\u0007");
    private static readonly SearchValues<char> _stringTerminatorOrEsc = SearchValues.Create("\u001b\u009c\u0018\u001a");

    private readonly char[] _csiBuffer = new char[CsiBufferCap];

    private State _state = State.Ground;
    private int _csiLength;
    private bool _stringAllowsBel;
    private int _stringCount;
    private volatile bool _deviceBracketedPasteActive;

    public RawAltScreenMode AltScreen { get; private set; }

    public bool SawScrollRegion { get; private set; }

    public bool SawCursorStyle { get; private set; }

    /// <summary>
    /// Thread-safe indicator of whether the remote device currently has <c>CSI ?2004h</c> enabled
    /// (written on the <c>OutputPump</c> task, read on the console reader thread by <c>InputRouter</c>).
    /// </summary>
    public bool DeviceBracketedPasteActive => _deviceBracketedPasteActive;

    /// <summary>
    /// Resets only the in-flight escape parser after an RX drop; tracked host-terminal dirty flags
    /// stay sticky because bytes already written to the console remain active on the host terminal.
    /// </summary>
    public void ResetParser()
    {
        _state = State.Ground;
        _csiLength = 0;
        _stringAllowsBel = false;
        _stringCount = 0;
    }

    public void Observe(ReadOnlySpan<char> input)
    {
        if (input.IsEmpty)
        {
            return;
        }

        var index = 0;
        while (index < input.Length)
        {
            switch (_state)
            {
                case State.Ground:
                    var escOffset = input[index..].IndexOf('\u001B');
                    if (escOffset < 0)
                    {
                        return;
                    }

                    index += escOffset + 1;
                    _state = State.Esc;
                    break;

                case State.Esc:
                    ProcessEscape(input, ref index);
                    break;

                case State.Csi:
                    ProcessCsi(input, ref index);
                    break;

                case State.CsiOverflowDrain:
                    ProcessCsiOverflowDrain(input, ref index);
                    break;

                case State.StringSkip:
                    ProcessStringSkip(input, ref index);
                    break;

                case State.StringSkipEsc:
                    ProcessStringSkipEsc(input, ref index);
                    break;
            }
        }
    }

    private void ProcessEscape(ReadOnlySpan<char> input, ref int index)
    {
        var current = input[index];
        switch (current)
        {
            case '[':
                _state = State.Csi;
                _csiLength = 0;
                index++;
                return;

            case ']':
                EnterStringSkip(allowsBel: true);
                index++;
                return;

            case 'P':
            case '_':
            case '^':
            case 'X':
                EnterStringSkip(allowsBel: false);
                index++;
                return;

            case 'c':
                // Full terminal reset (RIS) resets alt screen, margins, cursor style, and paste mode.
                AltScreen = RawAltScreenMode.None;
                SawScrollRegion = false;
                SawCursorStyle = false;
                _deviceBracketedPasteActive = false;
                _state = State.Ground;
                index++;
                return;

            case '\u001B':
                index++;
                return;

            default:
                _state = State.Ground;
                index++;
                return;
        }
    }

    private void ProcessCsi(ReadOnlySpan<char> input, ref int index)
    {
        var current = input[index];
        if (current == '\u001B')
        {
            _state = State.Esc;
            _csiLength = 0;
            index++;
        }
        else if (current is '\u0018' or '\u001A')
        {
            _state = State.Ground;
            _csiLength = 0;
            index++;
        }
        else if (current is >= '@' and <= '~')
        {
            HandleCsiFinal(current);
            _state = State.Ground;
            _csiLength = 0;
            index++;
        }
        else if (current is >= ' ' and <= '?')
        {
            if (_csiLength >= CsiBufferCap)
            {
                _state = State.CsiOverflowDrain;
                _csiLength = 0;
            }
            else
            {
                _csiBuffer[_csiLength++] = current;
            }

            index++;
        }
        else
        {
            _state = State.Ground;
            _csiLength = 0;
        }
    }

    private void ProcessCsiOverflowDrain(ReadOnlySpan<char> input, ref int index)
    {
        var current = input[index];
        if (current == '\u001B')
        {
            _state = State.Esc;
            index++;
        }
        else if (current is '\u0018' or '\u001A' or (>= '@' and <= '~'))
        {
            _state = State.Ground;
            index++;
        }
        else if (current is >= ' ' and <= '?')
        {
            index++;
        }
        else
        {
            _state = State.Ground;
        }
    }

    private void ProcessStringSkip(ReadOnlySpan<char> input, ref int index)
    {
        var remaining = input[index..];
        var terminators = _stringAllowsBel ? _oscTerminatorOrEsc : _stringTerminatorOrEsc;
        var hit = remaining.IndexOfAny(terminators);
        if (hit < 0)
        {
            _stringCount += remaining.Length;
            if (_stringCount >= DroppedStringCap)
            {
                _state = State.Ground;
            }

            index = input.Length;
            return;
        }

        if (_stringCount + hit >= DroppedStringCap)
        {
            index += Math.Max(0, DroppedStringCap - _stringCount);
            _state = State.Ground;
            return;
        }

        _stringCount += hit;
        index += hit;
        var ch = input[index];
        index++;

        if (ch == '\u001B')
        {
            _state = State.StringSkipEsc;
        }
        else
        {
            _state = State.Ground;
        }
    }

    private void ProcessStringSkipEsc(ReadOnlySpan<char> input, ref int index)
    {
        var current = input[index];
        if (current == '\\'
            || current == '\u009C'
            || current is '\u0018' or '\u001A'
            || (current == '\u0007' && _stringAllowsBel))
        {
            _state = State.Ground;
            index++;
        }
        else if (current == '\u001B')
        {
            _stringCount++;
            if (_stringCount + 1 >= DroppedStringCap)
            {
                _state = State.Ground;
            }

            index++;
        }
        else
        {
            _stringCount++;
            if (_stringCount >= DroppedStringCap)
            {
                _state = State.Ground;
                return;
            }

            _state = State.StringSkip;
            _stringCount++;
            if (_stringCount >= DroppedStringCap)
            {
                _state = State.Ground;
            }

            index++;
        }
    }

    private void EnterStringSkip(bool allowsBel)
    {
        _state = State.StringSkip;
        _stringAllowsBel = allowsBel;
        _stringCount = 0;
    }

    private void HandleCsiFinal(char final)
    {
        var body = _csiBuffer.AsSpan(0, _csiLength);

        // DECSTR soft terminal reset: CSI ! p clears scroll margins.
        if (final == 'p' && body.SequenceEqual("!"))
        {
            SawScrollRegion = false;
            return;
        }

        if (final == 'r' && IsPlainDecimalParamList(body))
        {
            SawScrollRegion = true;
            return;
        }

        // DECSCUSR: CSI [Ps] SP q
        if (final == 'q'
            && body.Length >= 1
            && body[^1] == ' '
            && IsDigitsOnly(body[..^1]))
        {
            SawCursorStyle = true;
            return;
        }

        // DECSET / DECRST private modes: CSI ? Pn [; Pn ...] h|l
        if (final is 'h' or 'l' && body.Length >= 2 && body[0] == '?')
        {
            HandlePrivateModeSet(body[1..], enable: final == 'h');
        }
    }

    private void HandlePrivateModeSet(ReadOnlySpan<char> parameters, bool enable)
    {
        var start = 0;
        while (start <= parameters.Length)
        {
            var separator = parameters[start..].IndexOf(';');
            var token = separator < 0
                ? parameters[start..]
                : parameters.Slice(start, separator);

            if (token.SequenceEqual("1049"))
            {
                AltScreen = enable ? RawAltScreenMode.Mode1049 : RawAltScreenMode.None;
            }
            else if (token.SequenceEqual("1047") || token.SequenceEqual("47"))
            {
                if (enable)
                {
                    if (AltScreen == RawAltScreenMode.None)
                    {
                        AltScreen = RawAltScreenMode.Mode1047Or47;
                    }
                }
                else
                {
                    AltScreen = RawAltScreenMode.None;
                }
            }
            else if (token.SequenceEqual("2004"))
            {
                _deviceBracketedPasteActive = enable;
            }

            if (separator < 0)
            {
                break;
            }

            start += separator + 1;
        }
    }

    private static bool IsPlainDecimalParamList(ReadOnlySpan<char> body)
    {
        foreach (var ch in body)
        {
            if (ch is not ((>= '0' and <= '9') or ';'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDigitsOnly(ReadOnlySpan<char> span)
    {
        foreach (var ch in span)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private enum State : byte
    {
        Ground,
        Esc,
        Csi,
        CsiOverflowDrain,
        StringSkip,
        StringSkipEsc,
    }
}
