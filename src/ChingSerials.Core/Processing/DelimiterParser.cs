using System.Globalization;

namespace ChingSerials.Core.Processing;

/// <summary>
/// Parses and formats single-byte frame delimiters for <see cref="FramingMode.Delimiter"/> UI controls.
/// Supports C-style escapes (<c>\n</c>, <c>\r</c>, <c>\0</c>, <c>\t</c>), hex literals (<c>0x7E</c>, <c>\x7E</c>),
/// and single ASCII characters (<c>;</c>, <c>,</c>, <c>|</c>, space).
/// </summary>
public static class DelimiterParser
{
    public static bool TryParseDelimiterByte(string? input, out byte value)
    {
        value = 0;
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        if (input == " ")
        {
            value = (byte)' ';
            return true;
        }

        var trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed.Equals("\\n", StringComparison.OrdinalIgnoreCase))
        {
            value = (byte)'\n';
            return true;
        }

        if (trimmed.Equals("\\r", StringComparison.OrdinalIgnoreCase))
        {
            value = (byte)'\r';
            return true;
        }

        if (trimmed.Equals("\\0", StringComparison.OrdinalIgnoreCase))
        {
            value = 0x00;
            return true;
        }

        if (trimmed.Equals("\\t", StringComparison.OrdinalIgnoreCase))
        {
            value = (byte)'\t';
            return true;
        }

        if ((trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("\\x", StringComparison.OrdinalIgnoreCase))
            && trimmed.Length is 3 or 4)
        {
            return byte.TryParse(
                trimmed.AsSpan(2),
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out value);
        }

        if (trimmed.Length == 1 && trimmed[0] <= 0x7F)
        {
            value = (byte)trimmed[0];
            return true;
        }

        return false;
    }

    public static string FormatDelimiterByte(byte value) => value switch
    {
        (byte)'\n' => "\\n",
        (byte)'\r' => "\\r",
        0x00 => "\\0",
        (byte)'\t' => "\\t",
        >= 0x21 and <= 0x7E => ((char)value).ToString(),
        _ => string.Create(CultureInfo.InvariantCulture, $"0x{value:X2}"),
    };
}
