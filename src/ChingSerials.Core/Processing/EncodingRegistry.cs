using System.Buffers;
using System.Text;

namespace ChingSerials.Core.Processing;

public static class EncodingRegistry
{
    private const int CodePageUtf8 = 65001;
    private const int CodePageGbk = 936;
    private const int CodePageGb18030 = 54936;
    private const int CodePageAscii = 20127;
    private const int StackAllocCharThreshold = 512;

    private static readonly Encoding _utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static int _registered;
    private static Encoding? _utf8Escape;
    private static Encoding? _gbkEscape;
    private static Encoding? _gb18030Escape;
    private static Encoding? _asciiEscape;

    public static void EnsureRegistered()
    {
        if (Interlocked.CompareExchange(ref _registered, 1, 0) == 0)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }

    public static Encoding GetEncoding(TextEncodingKind kind)
    {
        EnsureRegistered();

        return kind switch
        {
            TextEncodingKind.Utf8 => _utf8NoBom,
            TextEncodingKind.Gbk => Encoding.GetEncoding(CodePageGbk),
            TextEncodingKind.Gb18030 => Encoding.GetEncoding(CodePageGb18030),
            TextEncodingKind.Ascii => Encoding.ASCII,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), $"Unsupported text encoding: {kind}."),
        };
    }

    public static string DecodeWithHexEscape(ReadOnlySpan<byte> bytes, TextEncodingKind kind, out int escapedByteCount)
    {
        escapedByteCount = 0;
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        var encoding = GetEscapeEncoding(kind);
        var decoder = encoding.GetDecoder();
        HexEscapeDecoderFallback.ResetCurrentThreadCount();
        var charCount = decoder.GetCharCount(bytes, flush: true);
        decoder.Reset();
        HexEscapeDecoderFallback.ResetCurrentThreadCount();

        char[]? rented = null;
        var chars = charCount <= StackAllocCharThreshold
            ? stackalloc char[StackAllocCharThreshold]
            : (rented = ArrayPool<char>.Shared.Rent(charCount));

        try
        {
            var written = decoder.GetChars(bytes, chars, flush: true);
            escapedByteCount = HexEscapeDecoderFallback.GetCurrentThreadCount();
            var decodedSpan = chars[..written];

            // Escape embedded NUL characters so WinUI TextBlock never truncates rendered text.
            if (decodedSpan.IndexOf('\0') >= 0)
            {
                return new string(decodedSpan).Replace("\0", @"\x00", StringComparison.Ordinal);
            }

            return new string(decodedSpan);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static Encoding GetEscapeEncoding(TextEncodingKind kind)
    {
        EnsureRegistered();

        return kind switch
        {
            TextEncodingKind.Utf8 => _utf8Escape ??= Encoding.GetEncoding(CodePageUtf8, EncoderFallback.ReplacementFallback, HexEscapeDecoderFallback.Instance),
            TextEncodingKind.Gbk => _gbkEscape ??= Encoding.GetEncoding(CodePageGbk, EncoderFallback.ReplacementFallback, HexEscapeDecoderFallback.Instance),
            TextEncodingKind.Gb18030 => _gb18030Escape ??= Encoding.GetEncoding(CodePageGb18030, EncoderFallback.ReplacementFallback, HexEscapeDecoderFallback.Instance),
            TextEncodingKind.Ascii => _asciiEscape ??= Encoding.GetEncoding(CodePageAscii, EncoderFallback.ReplacementFallback, HexEscapeDecoderFallback.Instance),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), $"Unsupported text encoding: {kind}."),
        };
    }

    private sealed class HexEscapeDecoderFallback : DecoderFallback
    {
        public static readonly HexEscapeDecoderFallback Instance = new();

        [ThreadStatic]
        private static int _threadEscapedByteCount;

        public override int MaxCharCount => 16;

        public static void ResetCurrentThreadCount() => _threadEscapedByteCount = 0;

        public static int GetCurrentThreadCount() => _threadEscapedByteCount;

        public static void AddCurrentThreadEscapedBytes(int count) => _threadEscapedByteCount += count;

        public override DecoderFallbackBuffer CreateFallbackBuffer() => new HexEscapeDecoderFallbackBuffer();
    }

    private sealed class HexEscapeDecoderFallbackBuffer : DecoderFallbackBuffer
    {
        private const string UpperHex = "0123456789ABCDEF";
        private string _current = string.Empty;
        private int _position;

        public override int Remaining => _current.Length - _position;

        public override bool Fallback(byte[] bytesUnknown, int index)
        {
            if (bytesUnknown.Length == 0)
            {
                _current = string.Empty;
                _position = 0;
                return false;
            }

            HexEscapeDecoderFallback.AddCurrentThreadEscapedBytes(bytesUnknown.Length);
            var chars = new char[bytesUnknown.Length * 4];
            for (var i = 0; i < bytesUnknown.Length; i++)
            {
                var b = bytesUnknown[i];
                var offset = i * 4;
                chars[offset] = '\\';
                chars[offset + 1] = 'x';
                chars[offset + 2] = UpperHex[b >> 4];
                chars[offset + 3] = UpperHex[b & 0x0F];
            }

            _current = new string(chars);
            _position = 0;
            return true;
        }

        public override char GetNextChar() =>
            _position < _current.Length ? _current[_position++] : '\0';

        public override bool MovePrevious()
        {
            if (_position <= 0)
            {
                return false;
            }

            _position--;
            return true;
        }

        public override void Reset()
        {
            _current = string.Empty;
            _position = 0;
        }
    }
}

public static class GarbledDataDetector
{
    public const int MinimumSampleBytes = 8;
    public const double GarbledRatioThreshold = 0.25;

    public static bool LooksLikeBaudMismatch(int totalBytes, int escapedBytes, int unexpectedControlBytes)
    {
        if (totalBytes < MinimumSampleBytes)
        {
            return false;
        }

        var suspicious = Math.Max(0, escapedBytes) + Math.Max(0, unexpectedControlBytes);
        return (double)suspicious / totalBytes > GarbledRatioThreshold;
    }

    public static int CountUnexpectedControlBytes(ReadOnlySpan<byte> bytes)
    {
        var count = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            if ((b < 0x20 && b is not (0x09 or 0x0A or 0x0D or 0x1B)) || b == 0x7F)
            {
                count++;
            }
        }

        return count;
    }
}
