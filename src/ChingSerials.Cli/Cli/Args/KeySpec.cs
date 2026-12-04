using System.Globalization;

namespace ChingSerials.Cli.Cli.Args;

/// <summary>
/// A single-key specification for the <c>--escape</c> and <c>--command-key</c> options.
/// Accepted grammar: <c>ctrl+&lt;char&gt;</c> where <c>&lt;char&gt;</c> is <c>a</c>-<c>z</c> or one of
/// <c>[ \ ] ^ _</c>, or a hexadecimal control byte <c>0x01</c>-<c>0x1F</c>.
/// Grammar/range rejection (<c>ctrl+@</c>, <c>0x00</c>, bytes &gt;= <c>0x20</c>) is reported by
/// <see cref="TryParse"/>; the device-reserved keys are reported separately by <see cref="IsForbidden"/>
/// so callers can emit a specific diagnostic.
/// </summary>
internal readonly record struct KeySpec(byte Value)
{
    /// <summary>The default exit key, <c>Ctrl+]</c> (<c>0x1D</c>).</summary>
    public static KeySpec DefaultEscape { get; } = new(0x1D);

    /// <summary>The default chord prefix, <c>Ctrl+^</c> (<c>0x1E</c>).</summary>
    public static KeySpec DefaultCommandKey { get; } = new(0x1E);

    /// <summary>Human-readable form used by the banner and help text, e.g. <c>Ctrl+]</c>.</summary>
    public string DisplayName => $"Ctrl+{DisplayCharacter(Value)}";

    /// <summary>
    /// True for keys that must always reach the device and therefore can never be an escape or
    /// command key: <c>Ctrl+C</c>, <c>BS</c>, <c>TAB</c>, <c>LF</c>, <c>CR</c>, <c>ESC</c>, <c>DEL</c>.
    /// </summary>
    public bool IsForbidden => Value is 0x03 or 0x08 or 0x09 or 0x0A or 0x0D or 0x1B or 0x7F;

    /// <summary>
    /// Parses the key grammar and validates the control-byte range. Does not reject
    /// <see cref="IsForbidden"/> keys; callers that need a usable escape/command key must check both.
    /// </summary>
    public static bool TryParse(string? text, out KeySpec keySpec)
    {
        keySpec = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        if (trimmed.StartsWith("ctrl+", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Length != 6)
            {
                return false;
            }

            var character = char.ToLowerInvariant(trimmed[5]);
            if (character is >= 'a' and <= 'z')
            {
                keySpec = new KeySpec((byte)(character - 'a' + 1));
                return true;
            }

            var mapped = character switch
            {
                '[' => 0x1B,
                '\\' => 0x1C,
                ']' => 0x1D,
                '^' => 0x1E,
                '_' => 0x1F,
                _ => -1,
            };

            if (mapped < 0)
            {
                return false;
            }

            keySpec = new KeySpec((byte)mapped);
            return true;
        }

        if (trimmed.Length == 4 && trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!byte.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                return false;
            }

            if (value is < 0x01 or > 0x1F)
            {
                return false;
            }

            keySpec = new KeySpec(value);
            return true;
        }

        return false;
    }

    private static char DisplayCharacter(byte value) => value switch
    {
        >= 0x01 and <= 0x1A => (char)('A' + (value - 1)),
        0x1B => '[',
        0x1C => '\\',
        0x1D => ']',
        0x1E => '^',
        0x1F => '_',
        _ => '?',
    };
}
