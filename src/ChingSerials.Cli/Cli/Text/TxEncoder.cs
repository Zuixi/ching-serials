using System.Buffers;
using System.Text;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using ChingSerials.Core.Processing;

namespace ChingSerials.Cli.Cli.Text;

/// <summary>
/// Encodes typed UTF-16 input into the selected CLI text encoding, applying the
/// <c>--enter</c> and <c>--backspace</c> translations.
/// </summary>
/// <remarks>
/// Unmappable code points are replaced with <c>?</c> and counted per call so the caller can
/// emit a throttled notice instead of failing. A high surrogate is carried across calls and an
/// unmappable surrogate pair is replaced by exactly one <c>?</c> (one Unicode scalar), not two.
/// </remarks>
internal sealed class TxEncoder
{
    private const int CodePageUtf8 = 65001;
    private const int CodePageGbk = 936;
    private const int CodePageGb18030 = 54936;
    private const int CodePageAscii = 20127;
    private const int StackCharThreshold = 512;

    private readonly Encoding _encoding;
    private readonly Encoding _probeEncoding;
    private readonly Encoder _encoder;
    private readonly UnmappableCounter _counter = new();
    private readonly EnterKeyMode _enter;
    private readonly BackspaceMode _backspace;

    private char _pendingHighSurrogate;

    public TxEncoder(
        TextEncodingKind encoding,
        EnterKeyMode enter = EnterKeyMode.Cr,
        BackspaceMode backspace = BackspaceMode.Del)
    {
        EncodingRegistry.EnsureRegistered();
        _encoding = CreateEncoding(encoding, _counter, new EncoderReplacementFallback("?"));
        _probeEncoding = CreateEncoding(encoding, _counter, EncoderFallback.ExceptionFallback);
        _encoder = _encoding.GetEncoder();
        _enter = enter;
        _backspace = backspace;
    }

    /// <summary>Total number of characters replaced by <c>?</c> since construction or <see cref="Reset"/>.</summary>
    public long TotalUnmappableCount => _counter.Value;

    /// <summary>
    /// Encodes one input chunk and appends the bytes to <paramref name="writer"/>.
    /// </summary>
    /// <returns>The number of unmappable characters encountered in this call.</returns>
    public int Encode(ReadOnlySpan<char> input, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (input.IsEmpty)
        {
            return 0;
        }

        var before = _counter.Value;
        var capacity = (input.Length * 2) + 2;

        char[]? rented = null;
        Span<char> prepared = capacity <= StackCharThreshold
            ? stackalloc char[capacity]
            : (rented = ArrayPool<char>.Shared.Rent(capacity));

        try
        {
            var preparedLength = Prepare(input, prepared);
            var remaining = prepared[..preparedLength];

            while (!remaining.IsEmpty)
            {
                var destination = writer.GetSpan(_encoding.GetMaxByteCount(remaining.Length));
                _encoder.Convert(
                    remaining,
                    destination,
                    flush: false,
                    out var charsUsed,
                    out var bytesUsed,
                    out _);

                writer.Advance(bytesUsed);
                remaining = remaining[charsUsed..];

                if (charsUsed == 0 && bytesUsed == 0)
                {
                    break;
                }
            }

            return (int)(_counter.Value - before);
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
    public byte[] Encode(ReadOnlySpan<char> input, out int unmappableCount)
    {
        var writer = new ArrayBufferWriter<byte>(Math.Max(4, input.Length));
        unmappableCount = Encode(input, writer);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>Resets the encoder state and the unmappable counter.</summary>
    public void Reset()
    {
        _encoder.Reset();
        _counter.Reset();
        _pendingHighSurrogate = '\0';
    }

    private int Prepare(ReadOnlySpan<char> input, Span<char> destination)
    {
        var index = 0;
        var count = 0;

        if (_pendingHighSurrogate != '\0')
        {
            if (!input.IsEmpty && char.IsLowSurrogate(input[0]))
            {
                EmitScalarPair(_pendingHighSurrogate, input[0], destination, ref count);
                _pendingHighSurrogate = '\0';
                index = 1;
            }
            else
            {
                EmitReplacement(destination, ref count);
                _pendingHighSurrogate = '\0';
            }
        }

        while (index < input.Length)
        {
            var current = input[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 < input.Length && char.IsLowSurrogate(input[index + 1]))
                {
                    EmitScalarPair(current, input[index + 1], destination, ref count);
                    index += 2;
                }
                else if (index + 1 < input.Length)
                {
                    EmitReplacement(destination, ref count);
                    index++;
                }
                else
                {
                    _pendingHighSurrogate = current;
                    index++;
                }

                continue;
            }

            if (char.IsLowSurrogate(current))
            {
                EmitReplacement(destination, ref count);
                index++;
                continue;
            }

            if (current == '\r')
            {
                switch (_enter)
                {
                    case EnterKeyMode.Cr:
                        destination[count++] = '\r';
                        break;
                    case EnterKeyMode.Lf:
                        destination[count++] = '\n';
                        break;
                    default:
                        destination[count++] = '\r';
                        destination[count++] = '\n';
                        break;
                }
            }
            else if (current == '\u007F' && _backspace == BackspaceMode.Bs)
            {
                destination[count++] = '\b';
            }
            else
            {
                destination[count++] = current;
            }

            index++;
        }

        return count;
    }

    private void EmitScalarPair(char high, char low, Span<char> destination, ref int count)
    {
        if (IsMappablePair(high, low))
        {
            destination[count++] = high;
            destination[count++] = low;
        }
        else
        {
            EmitReplacement(destination, ref count);
        }
    }

    private void EmitReplacement(Span<char> destination, ref int count)
    {
        destination[count++] = '?';
        _counter.Increment();
    }

    private bool IsMappablePair(char high, char low)
    {
        Span<char> pair = stackalloc char[2];
        pair[0] = high;
        pair[1] = low;

        try
        {
            _ = _probeEncoding.GetByteCount(pair);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static Encoding CreateEncoding(
        TextEncodingKind kind,
        UnmappableCounter counter,
        EncoderFallback fallback) => kind switch
        {
            TextEncodingKind.Utf8 => Encoding.GetEncoding(
                CodePageUtf8,
                Wrap(counter, fallback),
                DecoderFallback.ReplacementFallback),
            TextEncodingKind.Gbk => Encoding.GetEncoding(
                CodePageGbk,
                Wrap(counter, fallback),
                DecoderFallback.ReplacementFallback),
            TextEncodingKind.Gb18030 => Encoding.GetEncoding(
                CodePageGb18030,
                Wrap(counter, fallback),
                DecoderFallback.ReplacementFallback),
            TextEncodingKind.Ascii => Encoding.GetEncoding(
                CodePageAscii,
                Wrap(counter, fallback),
                DecoderFallback.ReplacementFallback),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported text encoding."),
        };

    private static EncoderFallback Wrap(UnmappableCounter counter, EncoderFallback fallback) =>
        fallback is EncoderReplacementFallback replacement
            ? new CountingEncoderFallback(counter, replacement)
            : fallback;

    private sealed class UnmappableCounter
    {
        private long _value;

        public long Value => _value;

        public void Increment() => _value++;

        public void Reset() => _value = 0;
    }

    private sealed class CountingEncoderFallback : EncoderFallback
    {
        private readonly EncoderReplacementFallback _replacement;
        private readonly UnmappableCounter _counter;

        public CountingEncoderFallback(UnmappableCounter counter, EncoderReplacementFallback replacement)
        {
            _counter = counter;
            _replacement = replacement;
        }

        public override int MaxCharCount => _replacement.MaxCharCount;

        public override EncoderFallbackBuffer CreateFallbackBuffer() =>
            new CountingFallbackBuffer(_replacement.CreateFallbackBuffer(), _counter);

        private sealed class CountingFallbackBuffer : EncoderFallbackBuffer
        {
            private readonly EncoderFallbackBuffer _inner;
            private readonly UnmappableCounter _counter;

            public CountingFallbackBuffer(EncoderFallbackBuffer inner, UnmappableCounter counter)
            {
                _inner = inner;
                _counter = counter;
            }

            public override int Remaining => _inner.Remaining;

            public override bool Fallback(char charUnknown, int index)
            {
                _counter.Increment();
                return _inner.Fallback(charUnknown, index);
            }

            public override bool Fallback(char charUnknownHigh, char charUnknownLow, int index)
            {
                _counter.Increment();
                return _inner.Fallback(charUnknownHigh, charUnknownLow, index);
            }

            public override char GetNextChar() => _inner.GetNextChar();

            public override bool MovePrevious() => _inner.MovePrevious();

            public override void Reset() => _inner.Reset();
        }
    }
}
