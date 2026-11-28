using System.Text;

namespace ChingSerials.Core.Processing;

public readonly record struct HexParseResult(
    bool IsSuccess,
    byte[] Bytes,
    int? ErrorPosition,
    string? ErrorCode);

public static class HexCodec
{
    public const string ErrorInvalidChar = "Error_HexInvalidChar";
    public const string ErrorOddLength = "Error_HexOddLength";

    private const string UpperHexChars = "0123456789ABCDEF";
    private const string LowerHexChars = "0123456789abcdef";

    public static HexParseResult TryParse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new HexParseResult(true, [], null, null);
        }

        var result = new List<byte>(input.Length / 2);
        var span = input.AsSpan();
        var index = 0;

        while (index < span.Length)
        {
            while (index < span.Length && IsSeparator(span[index]))
            {
                index++;
            }

            if (index >= span.Length)
            {
                break;
            }

            var tokenStart = index;
            while (index < span.Length && !IsSeparator(span[index]))
            {
                index++;
            }

            var tokenLength = index - tokenStart;
            var hexStart = tokenStart;

            if (tokenLength >= 2 && span[hexStart] == '0' && (span[hexStart + 1] == 'x' || span[hexStart + 1] == 'X'))
            {
                hexStart += 2;
                tokenLength -= 2;
                if (tokenLength == 0)
                {
                    return new HexParseResult(false, [], tokenStart, ErrorOddLength);
                }
            }

            // Validate every character before checking odd length so invalid chars report exact position first.
            for (var i = 0; i < tokenLength; i++)
            {
                if (HexValue(span[hexStart + i]) < 0)
                {
                    return new HexParseResult(false, [], hexStart + i, ErrorInvalidChar);
                }
            }

            if ((tokenLength & 1) != 0)
            {
                return new HexParseResult(false, [], hexStart + tokenLength - 1, ErrorOddLength);
            }

            for (var i = 0; i < tokenLength; i += 2)
            {
                var hi = HexValue(span[hexStart + i]);
                var lo = HexValue(span[hexStart + i + 1]);
                result.Add((byte)((hi << 4) | lo));
            }
        }

        return new HexParseResult(true, [.. result], null, null);
    }

    public static unsafe string FormatHex(ReadOnlySpan<byte> bytes, bool uppercase = true)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        var alphabet = uppercase ? UpperHexChars : LowerHexChars;
        fixed (byte* ptr = bytes)
        {
            return string.Create((bytes.Length * 3) - 1, ((nint)ptr, bytes.Length, alphabet), static (dest, state) =>
            {
                var (address, length, chars) = state;
                var data = new ReadOnlySpan<byte>((void*)address, length);
                var pos = 0;
                for (var i = 0; i < data.Length; i++)
                {
                    if (i > 0)
                    {
                        dest[pos++] = ' ';
                    }

                    var b = data[i];
                    dest[pos++] = chars[b >> 4];
                    dest[pos++] = chars[b & 0x0F];
                }
            });
        }
    }

    public static string FormatHexAscii(ReadOnlySpan<byte> bytes, int bytesPerRow = 16)
    {
        if (bytesPerRow <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesPerRow), "Bytes per row must be positive.");
        }

        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        var rowCount = (bytes.Length + bytesPerRow - 1) / bytesPerRow;
        var sb = new StringBuilder(rowCount * (bytesPerRow * 4 + 12));

        for (var offset = 0; offset < bytes.Length; offset += bytesPerRow)
        {
            if (offset > 0)
            {
                sb.Append('\n');
            }

            var count = Math.Min(bytesPerRow, bytes.Length - offset);
            sb.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, "{0:X4}  ", offset);

            for (var i = 0; i < bytesPerRow; i++)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }

                if (i < count)
                {
                    var b = bytes[offset + i];
                    sb.Append(UpperHexChars[b >> 4]);
                    sb.Append(UpperHexChars[b & 0x0F]);
                }
                else
                {
                    sb.Append("  ");
                }
            }

            sb.Append("  |");
            for (var i = 0; i < count; i++)
            {
                var b = bytes[offset + i];
                sb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
            }

            sb.Append('|');
        }

        return sb.ToString();
    }

    private static bool IsSeparator(char c) =>
        c is ' ' or '\t' or '\r' or '\n' or ',' or ';' or '-';

    private static int HexValue(char c) =>
        c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'A' and <= 'F' => c - 'A' + 10,
            >= 'a' and <= 'f' => c - 'a' + 10,
            _ => -1,
        };
}
