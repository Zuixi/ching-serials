using System.Buffers;

namespace ChingSerials.Core.Processing;

public readonly record struct MixedParseResult(
    bool IsSuccess,
    byte[] Bytes,
    int? ErrorPosition,
    string? ErrorCode);

public static class MixedPayloadCodec
{
    public const string ErrorInvalidEscape = "Error_MixedInvalidEscape";
    public const string ErrorInvalidHexEscape = "Error_MixedInvalidHexEscape";

    private const int StackAllocByteThreshold = 256;

    public static MixedParseResult TryParse(string? input, TextEncodingKind encodingKind = TextEncodingKind.Utf8)
    {
        if (string.IsNullOrEmpty(input))
        {
            return new MixedParseResult(true, [], null, null);
        }

        var encoding = EncodingRegistry.GetEncoding(encodingKind);
        var span = input.AsSpan();

        // Fast path: no escape characters at all -> single direct encode.
        if (span.IndexOf('\\') < 0)
        {
            return new MixedParseResult(true, encoding.GetBytes(input), null, null);
        }

        var maxCapacity = encoding.GetMaxByteCount(span.Length);
        byte[]? rented = null;
        var buffer = maxCapacity <= StackAllocByteThreshold
            ? stackalloc byte[StackAllocByteThreshold]
            : (rented = ArrayPool<byte>.Shared.Rent(maxCapacity));

        try
        {
            var written = 0;
            var segmentStart = 0;
            var index = 0;

            while (index < span.Length)
            {
                if (span[index] != '\\')
                {
                    index++;
                    continue;
                }

                if (index > segmentStart)
                {
                    written += encoding.GetBytes(span[segmentStart..index], buffer[written..]);
                }

                if (index + 1 >= span.Length)
                {
                    return new MixedParseResult(false, [], index, ErrorInvalidEscape);
                }

                var escape = span[index + 1];
                switch (escape)
                {
                    case 'r':
                        buffer[written++] = (byte)'\r';
                        index += 2;
                        break;
                    case 'n':
                        buffer[written++] = (byte)'\n';
                        index += 2;
                        break;
                    case 't':
                        buffer[written++] = (byte)'\t';
                        index += 2;
                        break;
                    case '0':
                        buffer[written++] = 0x00;
                        index += 2;
                        break;
                    case '\\':
                        buffer[written++] = (byte)'\\';
                        index += 2;
                        break;
                    case 'x':
                    case 'X':
                        if (index + 3 >= span.Length)
                        {
                            return new MixedParseResult(false, [], index, ErrorInvalidHexEscape);
                        }

                        var hi = HexValue(span[index + 2]);
                        var lo = HexValue(span[index + 3]);
                        if (hi < 0 || lo < 0)
                        {
                            var badPos = hi < 0 ? index + 2 : index + 3;
                            return new MixedParseResult(false, [], badPos, ErrorInvalidHexEscape);
                        }

                        buffer[written++] = (byte)((hi << 4) | lo);
                        index += 4;
                        break;
                    default:
                        return new MixedParseResult(false, [], index + 1, ErrorInvalidEscape);
                }

                segmentStart = index;
            }

            if (span.Length > segmentStart)
            {
                written += encoding.GetBytes(span[segmentStart..], buffer[written..]);
            }

            return new MixedParseResult(true, buffer[..written].ToArray(), null, null);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static int HexValue(char c) =>
        c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'A' and <= 'F' => c - 'A' + 10,
            >= 'a' and <= 'f' => c - 'a' + 10,
            _ => -1,
        };
}
