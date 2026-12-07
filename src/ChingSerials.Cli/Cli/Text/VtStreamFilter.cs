using System.Buffers;
using ChingSerials.Cli.Cli.Args;

namespace ChingSerials.Cli.Cli.Text;

/// <summary>
/// Post-decode UTF-16 streaming sanitizer for untrusted device output.
/// Implements the explicit <c>safe</c> allow-list, the <c>strip</c> policy, and the
/// <c>raw</c> passthrough defined by Spec 13 §6.3.
/// </summary>
/// <remarks>
/// The filter is stateful and not thread-safe; a single <c>OutputPump</c> owns an instance.
/// Surrogate pairs are carried across chunk boundaries so a decoded pair is never split
/// between two output writes. Keep CSI/private-mode parsing conventions aligned with
/// <see cref="RawVtStateTracker"/> (which observes <c>--vt raw</c> console output for exit teardown).
/// </remarks>
internal sealed class VtStreamFilter
{
    internal const int CsiBufferCap = 256;
    internal const int DroppedStringCap = 4096;
    internal const int QueryBurst = 16;
    internal const double QueryRatePerSecond = 30.0;

    private const int NfIntermediateCap = 16;
    private const int StackCharThreshold = 512;
    private const string RateLimitDroppedMessage = "terminal query rate limit exceeded; CSI 5n/6n dropped";

    private static readonly SearchValues<char> _allowedCsiFinals =
        SearchValues.Create("@ABCDEFGHJKLMPSTXdfmnrsu");

    private readonly VtPolicy _policy;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string>? _onRateLimitDropped;
    private readonly char[] _csiBuffer = new char[CsiBufferCap];

    private State _state = State.Ground;
    private int _csiLength;
    private char _pendingHighSurrogate;
    private bool _stringAllowsBel;
    private int _stringCount;
    private int _nfIntermediates;
    private double _queryTokens = QueryBurst;
    private long _lastQueryTimestamp;
    private long _rateLimitedDrops;
    private bool _sawScrollRegion;

    public VtStreamFilter(
        VtPolicy policy,
        TimeProvider? timeProvider = null,
        Action<string>? onRateLimitDropped = null)
    {
        _policy = policy;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onRateLimitDropped = onRateLimitDropped;
        _lastQueryTimestamp = _timeProvider.GetTimestamp();
    }

    /// <summary>Number of <c>CSI 5n</c>/<c>CSI 6n</c> queries dropped by the token bucket.</summary>
    public long RateLimitedDropCount => _rateLimitedDrops;

    /// <summary>
    /// <c>true</c> once <see cref="VtPolicy.Safe"/> has passed a <c>CSI ... r</c> (<c>DECSTBM</c>)
    /// scroll-region sequence to stdout during this session. Intentionally sticky across
    /// <see cref="Reset"/> because an RX drop resets only parser state, not margins already
    /// applied on the host terminal.
    /// </summary>
    public bool SawScrollRegion => _sawScrollRegion;

    /// <summary>
    /// Filters one decoded UTF-16 chunk, appending accepted code units to <paramref name="output"/>.
    /// </summary>
    /// <returns>The number of code units appended.</returns>
    public int Write(ReadOnlySpan<char> input, IBufferWriter<char> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (input.IsEmpty)
        {
            return 0;
        }

        if (_policy == VtPolicy.Raw)
        {
            output.Write(input);
            return input.Length;
        }

        char[]? rented = null;

        // A sequence may have buffered up to CsiBufferCap body code units in an earlier chunk;
        // emitting it here can therefore produce more output than this chunk's input length.
        var capacity = input.Length + CsiBufferCap + 4;
        Span<char> buffer = capacity <= StackCharThreshold
            ? stackalloc char[capacity]
            : (rented = ArrayPool<char>.Shared.Rent(capacity));

        try
        {
            var written = ProcessInto(input, buffer);
            if (written > 0)
            {
                output.Write(buffer[..written]);
            }

            return written;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Convenience overload used by tests and one-shot callers.</summary>
    public string Process(ReadOnlySpan<char> input)
    {
        var writer = new ArrayBufferWriter<char>(Math.Max(4, input.Length + 2));
        Write(input, writer);
        return new string(writer.WrittenSpan);
    }

    /// <summary>
    /// Returns to <see cref="State.Ground"/> and clears all sequence and surrogate state.
    /// Called after an RX drop so a truncated sequence can never wedge the filter.
    /// </summary>
    public void Reset()
    {
        _state = State.Ground;
        _csiLength = 0;
        _pendingHighSurrogate = '\0';
        _stringAllowsBel = false;
        _stringCount = 0;
        _nfIntermediates = 0;
    }

    private int ProcessInto(ReadOnlySpan<char> input, Span<char> buffer)
    {
        var count = 0;
        var index = 0;

        if (_pendingHighSurrogate != '\0')
        {
            if (char.IsLowSurrogate(input[0]))
            {
                buffer[count++] = _pendingHighSurrogate;
                buffer[count++] = input[0];
                _pendingHighSurrogate = '\0';
                index = 1;
            }
            else
            {
                buffer[count++] = '�';
                _pendingHighSurrogate = '\0';
            }
        }

        while (index < input.Length)
        {
            var current = input[index];
            switch (_state)
            {
                case State.Ground:
                    ProcessGround(input, ref index, buffer, ref count);
                    break;

                case State.Esc:
                    ProcessEscape(input, ref index, buffer, ref count);
                    break;

                case State.EscSs3Drop:
                    ProcessSs3Drop(input, ref index);
                    break;

                case State.EscNfDrop:
                    ProcessNfDrop(input, ref index);
                    break;

                case State.CsiParam:
                    ProcessCsi(input, ref index, buffer, ref count);
                    break;

                case State.CsiOverflowDrain:
                    ProcessCsiOverflowDrain(input, ref index);
                    break;

                case State.StringDrop:
                    ProcessStringDrop(input, ref index);
                    break;

                case State.StringDropEsc:
                    ProcessStringDropEsc(input, ref index);
                    break;

                default:
                    throw new InvalidOperationException($"Unhandled VT filter state: {_state}.");
            }
        }

        return count;
    }

    private void ProcessGround(ReadOnlySpan<char> input, ref int index, Span<char> buffer, ref int count)
    {
        var current = input[index];
        if (current == '\u001B')
        {
            _state = State.Esc;
            index++;
        }
        else if (current < ' ')
        {
            if (PassesGroundControl(current))
            {
                buffer[count++] = current;
            }

            index++;
        }
        else if (current == '\u007F' || current is >= '\u0080' and <= '\u009F')
        {
            index++;
        }
        else if (char.IsHighSurrogate(current))
        {
            if (index + 1 < input.Length)
            {
                if (char.IsLowSurrogate(input[index + 1]))
                {
                    buffer[count++] = current;
                    buffer[count++] = input[index + 1];
                    index += 2;
                }
                else
                {
                    buffer[count++] = '�';
                    index++;
                }
            }
            else
            {
                _pendingHighSurrogate = current;
                index++;
            }
        }
        else if (char.IsLowSurrogate(current))
        {
            buffer[count++] = '�';
            index++;
        }
        else
        {
            buffer[count++] = current;
            index++;
        }
    }

    private void ProcessEscape(ReadOnlySpan<char> input, ref int index, Span<char> buffer, ref int count)
    {
        var current = input[index];
        switch (current)
        {
            case '[':
                _state = State.CsiParam;
                _csiLength = 0;
                index++;
                return;
            case 'O':
                _state = State.EscSs3Drop;
                index++;
                return;
            case ']':
                EnterStringDrop(allowsBel: true);
                index++;
                return;
            case 'P':
            case '_':
            case '^':
            case 'X':
                EnterStringDrop(allowsBel: false);
                index++;
                return;
            case '\u001B':
                index++;
                return;
            case '\u0018':
            case '\u001A':
                _state = State.Ground;
                index++;
                return;
            default:
                break;
        }

        if (current is >= ' ' and <= '/')
        {
            _state = State.EscNfDrop;
            _nfIntermediates = 1;
            index++;
        }
        else if (current is >= '0' and <= '~')
        {
            if (_policy == VtPolicy.Safe && current is '7' or '8' or 'D' or 'E' or 'M')
            {
                buffer[count++] = '\u001B';
                buffer[count++] = current;
            }

            _state = State.Ground;
            index++;
        }
        else
        {
            _state = State.Ground;
        }
    }

    private void ProcessSs3Drop(ReadOnlySpan<char> input, ref int index)
    {
        var current = input[index];
        if (current == '\u001B')
        {
            _state = State.Esc;
            index++;
        }
        else if (current is '\u0018' or '\u001A')
        {
            _state = State.Ground;
            index++;
        }
        else if (current is >= '@' and <= '~')
        {
            _state = State.Ground;
            index++;
        }
        else if (current is >= ' ' and < '@')
        {
            index++;
        }
        else
        {
            _state = State.Ground;
        }
    }

    private void ProcessNfDrop(ReadOnlySpan<char> input, ref int index)
    {
        var current = input[index];
        if (current == '\u001B')
        {
            _state = State.Esc;
            index++;
        }
        else if (current is '\u0018' or '\u001A')
        {
            _state = State.Ground;
            index++;
        }
        else if (current is >= ' ' and <= '/')
        {
            _nfIntermediates++;
            if (_nfIntermediates > NfIntermediateCap)
            {
                _state = State.Ground;
            }

            index++;
        }
        else if (current is >= '0' and <= '~')
        {
            _state = State.Ground;
            index++;
        }
        else
        {
            _state = State.Ground;
        }
    }

    private void ProcessCsi(ReadOnlySpan<char> input, ref int index, Span<char> buffer, ref int count)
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
            HandleCsiFinal(current, buffer, ref count);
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
            _csiLength = 0;
            index++;
        }
        else if (current is '\u0018' or '\u001A')
        {
            _state = State.Ground;
            index++;
        }
        else if (current is >= '@' and <= '~')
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

    private void ProcessStringDrop(ReadOnlySpan<char> input, ref int index)
    {
        var current = input[index];
        if (current == '\u001B')
        {
            _state = State.StringDropEsc;
            index++;
        }
        else if (current == '\u009C')
        {
            _state = State.Ground;
            index++;
        }
        else if (current is '\u0018' or '\u001A')
        {
            _state = State.Ground;
            index++;
        }
        else if (current == '\u0007' && _stringAllowsBel)
        {
            _state = State.Ground;
            index++;
        }
        else
        {
            CountDroppedStringPayload();
            index++;
        }
    }

    private void ProcessStringDropEsc(ReadOnlySpan<char> input, ref int index)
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
            // Confirm the pending ESC as dropped payload; if this ESC itself reaches the cap,
            // recover immediately so exact DroppedStringCap runs of ESC abort cleanly.
            _stringCount++;
            if (_stringCount + 1 >= DroppedStringCap)
            {
                _state = State.Ground;
            }

            index++;
        }
        else
        {
            // Confirm the pending ESC first; if it hits the cap, recover without consuming current.
            _stringCount++;
            if (_stringCount >= DroppedStringCap)
            {
                _state = State.Ground;
                return;
            }

            _state = State.StringDrop;
            CountDroppedStringPayload();
            index++;
        }
    }

    private void CountDroppedStringPayload()
    {
        _stringCount++;
        if (_stringCount >= DroppedStringCap)
        {
            _state = State.Ground;
        }
    }

    private void EnterStringDrop(bool allowsBel)
    {
        _state = State.StringDrop;
        _stringAllowsBel = allowsBel;
        _stringCount = 0;
    }

    private void HandleCsiFinal(char final, Span<char> buffer, ref int count)
    {
        if (_policy != VtPolicy.Safe)
        {
            return;
        }

        var body = _csiBuffer.AsSpan(0, _csiLength);
        if (!ValidateCsi(body, final))
        {
            return;
        }

        if (final == 'n' && !TryConsumeQueryToken())
        {
            return;
        }

        if (final == 'r')
        {
            _sawScrollRegion = true;
        }

        buffer[count++] = '\u001B';
        buffer[count++] = '[';
        body.CopyTo(buffer[count..]);
        count += body.Length;
        buffer[count++] = final;
    }

    private static bool ValidateCsi(ReadOnlySpan<char> body, char final)
    {
        var isPrivate = body.Length > 0 && body[0] is '<' or '=' or '>' or '?';
        if (isPrivate)
        {
            if (body[0] != '?' || final is not ('h' or 'l'))
            {
                return false;
            }

            var parameters = body[1..];
            if (parameters.IsEmpty)
            {
                return false;
            }

            var start = 0;
            while (true)
            {
                var separator = parameters[start..].IndexOf(';');
                if (separator < 0)
                {
                    return IsAllowedPrivateParameter(parameters[start..]);
                }

                if (!IsAllowedPrivateParameter(parameters.Slice(start, separator)))
                {
                    return false;
                }

                start += separator + 1;
            }
        }

        if (!_allowedCsiFinals.Contains(final))
        {
            return false;
        }

        foreach (var current in body)
        {
            var isParameterCharacter = current is >= '0' and <= '9' or ';';
            if (!isParameterCharacter && !(final == 'm' && current == ':'))
            {
                return false;
            }
        }

        return final switch
        {
            'J' => body.IsEmpty || body.SequenceEqual("0") || body.SequenceEqual("1") || body.SequenceEqual("2"),
            'n' => body.SequenceEqual("5") || body.SequenceEqual("6"),
            _ => true,
        };
    }

    private static bool IsAllowedPrivateParameter(ReadOnlySpan<char> parameter) =>
        parameter.SequenceEqual("7") || parameter.SequenceEqual("25");

    private bool TryConsumeQueryToken()
    {
        var now = _timeProvider.GetTimestamp();
        var elapsedSeconds = _timeProvider.GetElapsedTime(_lastQueryTimestamp, now).TotalSeconds;
        _lastQueryTimestamp = now;
        _queryTokens = Math.Min(QueryBurst, _queryTokens + (elapsedSeconds * QueryRatePerSecond));

        if (_queryTokens >= 1.0)
        {
            _queryTokens -= 1.0;
            return true;
        }

        _rateLimitedDrops++;
        _onRateLimitDropped?.Invoke(RateLimitDroppedMessage);
        return false;
    }

    private bool PassesGroundControl(char current) => _policy == VtPolicy.Safe
        ? current is '\a' or '\b' or '\t' or '\n' or '\v' or '\f' or '\r'
        : current is '\b' or '\t' or '\n' or '\r';

    private enum State : byte
    {
        Ground,
        Esc,
        EscSs3Drop,
        EscNfDrop,
        CsiParam,
        CsiOverflowDrain,
        StringDrop,
        StringDropEsc,
    }
}
