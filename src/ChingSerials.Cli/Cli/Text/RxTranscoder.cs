using System.Buffers;
using System.Text;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using ChingSerials.Core.Processing;

namespace ChingSerials.Cli.Cli.Text;

/// <summary>
/// Stateful RX byte-to-UTF-16 transcoder for the CLI stdout path.
/// Every encoding uses an explicit <see cref="DecoderReplacementFallback"/> of <c>U+FFFD</c>
/// so invalid bytes decode uniformly instead of producing <c>?</c> or C1 scalars.
/// </summary>
/// <remarks>
/// Incomplete multi-byte sequences are held by the stateful <see cref="Decoder"/> across
/// chunks and are flushed by <see cref="FlushIdle(IBufferWriter{char})"/>. A decoded chunk that ends with a lone
/// high surrogate is held until the matching low surrogate (or a replacement) is available,
/// so a surrogate pair is never split between two output writes.
/// </remarks>
internal sealed class RxTranscoder
{
    private const int CodePageUtf8 = 65001;
    private const int CodePageGbk = 936;
    private const int CodePageGb18030 = 54936;
    private const int CodePageAscii = 20127;
    private const int StackCharThreshold = 512;

    private static readonly DecoderReplacementFallback _replacementFallback = new("�");
    private static readonly UTF8Encoding _utf8NoBom = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: false);

    private readonly Decoder _decoder;

    private char _pendingHighSurrogate;

    public RxTranscoder(TextEncodingKind encoding)
    {
        EncodingRegistry.EnsureRegistered();
        _decoder = CreateEncoding(encoding).GetDecoder();
    }

    /// <summary>
    /// True only for the one combination where device bytes may be written verbatim:
    /// <see cref="VtPolicy.Raw"/> (either explicit <c>--vt raw</c> or implicit disk-file
    /// redirection) with UTF-8 on redirected (non-console) stdout.
    /// </summary>
    public static bool IsRawBytePassthrough(VtPolicy policy, TextEncodingKind encoding, bool stdoutIsConsole) =>
        !stdoutIsConsole && policy == VtPolicy.Raw && encoding == TextEncodingKind.Utf8;

    /// <summary>Encodes filtered UTF-16 text as UTF-8 without a byte-order mark.</summary>
    public static byte[] EncodeUtf8(ReadOnlySpan<char> chars)
    {
        var byteCount = _utf8NoBom.GetByteCount(chars);
        var bytes = new byte[byteCount];
        _utf8NoBom.GetBytes(chars, bytes);
        return bytes;
    }

    /// <summary>
    /// Decodes raw bytes into <paramref name="writer"/>, returning the number of code units appended.
    /// </summary>
    public int Decode(ReadOnlySpan<byte> bytes, IBufferWriter<char> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (bytes.IsEmpty)
        {
            return 0;
        }

        var capacity = Math.Max(2, bytes.Length * 2);

        char[]? rented = null;
        Span<char> decoded = capacity <= StackCharThreshold
            ? stackalloc char[capacity]
            : (rented = ArrayPool<char>.Shared.Rent(capacity));

        try
        {
            var written = 0;
            var remaining = bytes;
            while (true)
            {
                _decoder.Convert(
                    remaining,
                    decoded,
                    flush: false,
                    out var bytesUsed,
                    out var charsUsed,
                    out _);

                remaining = remaining[bytesUsed..];
                written += WriteDecoded(decoded[..charsUsed], writer);

                // A decoded pair can leave the low surrogate pending after the input is consumed
                // when the destination was exactly full; keep converting with empty input to drain it.
                if (remaining.IsEmpty && charsUsed < decoded.Length)
                {
                    break;
                }

                if (bytesUsed == 0 && charsUsed == 0)
                {
                    break;
                }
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
    public string Decode(ReadOnlySpan<byte> bytes)
    {
        var writer = new ArrayBufferWriter<char>(Math.Max(4, bytes.Length));
        Decode(bytes, writer);
        return new string(writer.WrittenSpan);
    }

    /// <summary>
    /// Flushes incomplete decoder bytes and any held high surrogate as <c>U+FFFD</c>,
    /// then resets the decoder so the next chunk starts cleanly.
    /// </summary>
    public int FlushIdle(IBufferWriter<char> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        var written = 0;
        Span<char> decoded = stackalloc char[16];
        _decoder.Convert(
            ReadOnlySpan<byte>.Empty,
            decoded,
            flush: true,
            out _,
            out var charsUsed,
            out _);

        if (charsUsed > 0)
        {
            written += WriteDecoded(decoded[..charsUsed], writer);
        }

        if (_pendingHighSurrogate != '\0')
        {
            writer.Write("�");
            written++;
            _pendingHighSurrogate = '\0';
        }

        _decoder.Reset();
        return written;
    }

    /// <summary>Convenience overload used by tests and one-shot callers.</summary>
    public string FlushIdle()
    {
        var writer = new ArrayBufferWriter<char>(4);
        FlushIdle(writer);
        return new string(writer.WrittenSpan);
    }

    /// <summary>Resets the decoder and clears any carried high surrogate (RX drop recovery).</summary>
    public void Reset()
    {
        _decoder.Reset();
        _pendingHighSurrogate = '\0';
    }

    /// <summary>
    /// Appends one already-decoded char span, carrying a trailing high surrogate across calls.
    /// Exposed for the surrogate-carry tests; <see cref="Decode(ReadOnlySpan{byte}, IBufferWriter{char})"/> is the production entry point.
    /// </summary>
    internal int WriteDecoded(ReadOnlySpan<char> decoded, IBufferWriter<char> writer)
    {
        var written = 0;
        var index = 0;

        if (_pendingHighSurrogate != '\0')
        {
            if (decoded.IsEmpty)
            {
                return 0;
            }

            if (char.IsLowSurrogate(decoded[0]))
            {
                var pair = writer.GetSpan(2);
                pair[0] = _pendingHighSurrogate;
                pair[1] = decoded[0];
                writer.Advance(2);
                written += 2;
                index = 1;
            }
            else
            {
                writer.Write("�");
                written++;
            }

            _pendingHighSurrogate = '\0';
        }

        var tailIsHighSurrogate = index < decoded.Length && char.IsHighSurrogate(decoded[^1]);
        var end = tailIsHighSurrogate ? decoded.Length - 1 : decoded.Length;
        if (end > index)
        {
            var destination = writer.GetSpan(end - index);
            decoded[index..end].CopyTo(destination);
            writer.Advance(end - index);
            written += end - index;
        }

        if (tailIsHighSurrogate)
        {
            _pendingHighSurrogate = decoded[^1];
        }

        return written;
    }

    private static Encoding CreateEncoding(TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Utf8 => Encoding.GetEncoding(
            CodePageUtf8,
            EncoderFallback.ReplacementFallback,
            _replacementFallback),
        TextEncodingKind.Gbk => Encoding.GetEncoding(
            CodePageGbk,
            EncoderFallback.ReplacementFallback,
            _replacementFallback),
        TextEncodingKind.Gb18030 => Encoding.GetEncoding(
            CodePageGb18030,
            EncoderFallback.ReplacementFallback,
            _replacementFallback),
        TextEncodingKind.Ascii => Encoding.GetEncoding(
            CodePageAscii,
            EncoderFallback.ReplacementFallback,
            _replacementFallback),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported text encoding."),
    };
}
