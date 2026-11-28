using System.Text;

namespace ChingSerials.Core.Processing;

public enum AnsiStandardColor : byte
{
    Default = 0,
    Black,
    Red,
    Green,
    Yellow,
    Blue,
    Magenta,
    Cyan,
    White,
    BrightBlack,
    BrightRed,
    BrightGreen,
    BrightYellow,
    BrightBlue,
    BrightMagenta,
    BrightCyan,
    BrightWhite,
}

public readonly record struct AnsiTextRun(
    string Text,
    AnsiStandardColor Foreground,
    AnsiStandardColor Background,
    bool IsBold,
    bool IsDim,
    bool IsUnderline);

public static class AnsiSgrParser
{
    private const char Esc = '\x1b';

    public static IReadOnlyList<AnsiTextRun> Parse(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return [];
        }

        var runs = new List<AnsiTextRun>();
        var fg = AnsiStandardColor.Default;
        var bg = AnsiStandardColor.Default;
        var isBold = false;
        var isDim = false;
        var isUnderline = false;

        var span = input.AsSpan();
        var segmentStart = 0;
        var index = 0;

        while (index < span.Length)
        {
            if (span[index] != Esc)
            {
                index++;
                continue;
            }

            if (TryReadCsiSequence(span, index, out var paramStart, out var paramLength, out var finalByte, out var nextIndex))
            {
                if (index > segmentStart)
                {
                    runs.Add(new AnsiTextRun(
                        new string(span[segmentStart..index]),
                        fg,
                        bg,
                        isBold,
                        isDim,
                        isUnderline));
                }

                if (finalByte == 'm')
                {
                    ApplySgrParameters(
                        span.Slice(paramStart, paramLength),
                        ref fg,
                        ref bg,
                        ref isBold,
                        ref isDim,
                        ref isUnderline);
                }

                index = nextIndex;
                segmentStart = index;
                continue;
            }

            // Truncated or malformed ESC sequence: emit preceding text and stop/advance safely without looping.
            index++;
        }

        if (segmentStart < span.Length)
        {
            runs.Add(new AnsiTextRun(
                new string(span[segmentStart..]),
                fg,
                bg,
                isBold,
                isDim,
                isUnderline));
        }

        return runs;
    }

    public static string Strip(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var span = input.AsSpan();
        var firstEsc = span.IndexOf(Esc);
        if (firstEsc < 0)
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        sb.Append(span[..firstEsc]);

        var index = firstEsc;
        while (index < span.Length)
        {
            if (span[index] == Esc
                && TryReadCsiSequence(span, index, out _, out _, out _, out var nextIndex))
            {
                index = nextIndex;
                continue;
            }

            sb.Append(span[index]);
            index++;
        }

        return sb.ToString();
    }

    private static bool TryReadCsiSequence(
        ReadOnlySpan<char> span,
        int escIndex,
        out int paramStart,
        out int paramLength,
        out char finalByte,
        out int nextIndex)
    {
        paramStart = 0;
        paramLength = 0;
        finalByte = '\0';
        nextIndex = escIndex;

        if (escIndex + 1 >= span.Length || span[escIndex + 1] != '[')
        {
            return false;
        }

        var cursor = escIndex + 2;
        paramStart = cursor;

        // Parameter bytes: 0x30-0x3F ('0'-'?'); intermediate bytes: 0x20-0x2F.
        while (cursor < span.Length && span[cursor] is >= '\x30' and <= '\x3F')
        {
            cursor++;
        }

        paramLength = cursor - paramStart;

        while (cursor < span.Length && span[cursor] is >= '\x20' and <= '\x2F')
        {
            cursor++;
        }

        // Final byte: 0x40-0x7E ('@'-'~').
        if (cursor < span.Length && span[cursor] is >= '\x40' and <= '\x7E')
        {
            finalByte = span[cursor];
            nextIndex = cursor + 1;
            return true;
        }

        return false;
    }

    private static void ApplySgrParameters(
        ReadOnlySpan<char> parameters,
        ref AnsiStandardColor fg,
        ref AnsiStandardColor bg,
        ref bool isBold,
        ref bool isDim,
        ref bool isUnderline)
    {
        if (parameters.IsEmpty)
        {
            Reset(ref fg, ref bg, ref isBold, ref isDim, ref isUnderline);
            return;
        }

        Span<int> codes = stackalloc int[16];
        var codeCount = ParseSgrCodes(parameters, codes);
        if (codeCount < 0)
        {
            // Ignore unsupported SGR syntax (e.g., ITU T.416 colon subparameters like 38:2:r:g:b) without resetting style.
            return;
        }

        if (codeCount == 0)
        {
            Reset(ref fg, ref bg, ref isBold, ref isDim, ref isUnderline);
            return;
        }

        for (var i = 0; i < codeCount; i++)
        {
            var code = codes[i];
            switch (code)
            {
                case 0:
                    Reset(ref fg, ref bg, ref isBold, ref isDim, ref isUnderline);
                    break;
                case 1:
                    isBold = true;
                    break;
                case 2:
                    isDim = true;
                    break;
                case 4:
                    isUnderline = true;
                    break;
                case 22:
                    isBold = false;
                    isDim = false;
                    break;
                case 24:
                    isUnderline = false;
                    break;
                case >= 30 and <= 37:
                    fg = (AnsiStandardColor)((byte)AnsiStandardColor.Black + (code - 30));
                    break;
                case 38:
                case 48:
                    // Skip extended color arguments (38;5;n or 38;2;r;g;b) gracefully.
                    if (i + 1 < codeCount && codes[i + 1] == 5)
                    {
                        i += 2;
                    }
                    else if (i + 1 < codeCount && codes[i + 1] == 2)
                    {
                        i += 4;
                    }

                    break;
                case 39:
                    fg = AnsiStandardColor.Default;
                    break;
                case >= 40 and <= 47:
                    bg = (AnsiStandardColor)((byte)AnsiStandardColor.Black + (code - 40));
                    break;
                case 49:
                    bg = AnsiStandardColor.Default;
                    break;
                case >= 90 and <= 97:
                    fg = (AnsiStandardColor)((byte)AnsiStandardColor.BrightBlack + (code - 90));
                    break;
                case >= 100 and <= 107:
                    bg = (AnsiStandardColor)((byte)AnsiStandardColor.BrightBlack + (code - 100));
                    break;
            }
        }
    }

    private static int ParseSgrCodes(ReadOnlySpan<char> parameters, Span<int> destination)
    {
        var count = 0;
        var current = 0;
        var hasDigits = false;

        for (var i = 0; i < parameters.Length; i++)
        {
            var c = parameters[i];
            if (c is >= '0' and <= '9')
            {
                if (current < 10000)
                {
                    current = (current * 10) + (c - '0');
                }

                hasDigits = true;
            }
            else if (c == ';')
            {
                if (count < destination.Length)
                {
                    destination[count++] = hasDigits ? current : 0;
                }

                current = 0;
                hasDigits = false;
            }
            else
            {
                return -1;
            }
        }

        if (count < destination.Length)
        {
            destination[count++] = hasDigits ? current : 0;
        }

        return count;
    }

    private static void Reset(
        ref AnsiStandardColor fg,
        ref AnsiStandardColor bg,
        ref bool isBold,
        ref bool isDim,
        ref bool isUnderline)
    {
        fg = AnsiStandardColor.Default;
        bg = AnsiStandardColor.Default;
        isBold = false;
        isDim = false;
        isUnderline = false;
    }
}
