using System.Globalization;

namespace ChingSerials.Core.Updates;

/// <summary>
/// UI-free SemVer 2.0 version value supporting precedence comparison (ignoring <c>+buildMetadata</c>),
/// overflow-safe numeric pre-release identifiers, and 4-part assembly-version fallback.
/// </summary>
public readonly record struct SemanticVersion(
    int Major,
    int Minor,
    int Patch,
    string? PreRelease = null) : IComparable<SemanticVersion>
{
    public bool IsPreRelease => !string.IsNullOrEmpty(PreRelease);

    public static bool operator <(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) < 0;

    public static bool operator <=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) > 0;

    public static bool operator >=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) >= 0;

    public static bool TryParse(string? raw, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var span = raw.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        if (span.IsEmpty || span.Length > 128)
        {
            return false;
        }

        // Strip +buildMetadata (validated for syntax, ignored for precedence).
        var plusIndex = span.IndexOf('+');
        if (plusIndex >= 0)
        {
            var buildMeta = span[(plusIndex + 1)..];
            if (!IsValidDotSeparatedIdentifiers(buildMeta, forbidNumericLeadingZeros: false))
            {
                return false;
            }

            span = span[..plusIndex];
        }

        string? preRelease = null;
        var dashIndex = span.IndexOf('-');
        if (dashIndex >= 0)
        {
            var preSpan = span[(dashIndex + 1)..];
            if (!IsValidDotSeparatedIdentifiers(preSpan, forbidNumericLeadingZeros: true))
            {
                return false;
            }

            preRelease = preSpan.ToString();
            span = span[..dashIndex];
        }

        var firstDot = span.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }

        var remainder = span[(firstDot + 1)..];
        var secondDot = remainder.IndexOf('.');
        if (secondDot <= 0)
        {
            return false;
        }

        var majorSpan = span[..firstDot];
        var minorSpan = remainder[..secondDot];
        var patchSpan = remainder[(secondDot + 1)..];
        if (patchSpan.IsEmpty || patchSpan.Contains('.'))
        {
            return false;
        }

        if (!TryParseCoreComponent(majorSpan, out var major)
            || !TryParseCoreComponent(minorSpan, out var minor)
            || !TryParseCoreComponent(patchSpan, out var patch))
        {
            return false;
        }

        version = new SemanticVersion(major, minor, patch, preRelease);
        return true;
    }

    public static bool TryParseAssemblyVersion(
        string? informationalVersion,
        Version? assemblyVersion,
        out SemanticVersion version)
    {
        if (TryParse(informationalVersion, out version))
        {
            return true;
        }

        // Handle 4-part informational versions (e.g. "2.3.0.0+sha") by truncating to 3 components.
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var cleaned = informationalVersion.Trim();
            if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
            {
                cleaned = cleaned[1..];
            }

            var plusIdx = cleaned.IndexOf('+', StringComparison.Ordinal);
            if (plusIdx >= 0)
            {
                cleaned = cleaned[..plusIdx];
            }

            if (Version.TryParse(cleaned, out var parsedFourPart)
                && parsedFourPart.Major >= 0
                && parsedFourPart.Minor >= 0)
            {
                version = new SemanticVersion(
                    parsedFourPart.Major,
                    parsedFourPart.Minor,
                    Math.Max(0, parsedFourPart.Build));
                return true;
            }
        }

        if (assemblyVersion is not null && assemblyVersion.Major >= 0 && assemblyVersion.Minor >= 0)
        {
            version = new SemanticVersion(
                assemblyVersion.Major,
                assemblyVersion.Minor,
                Math.Max(0, assemblyVersion.Build));
            return true;
        }

        version = default;
        return false;
    }

    public int CompareTo(SemanticVersion other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0)
        {
            return cmp;
        }

        if (!IsPreRelease && !other.IsPreRelease)
        {
            return 0;
        }

        if (!IsPreRelease)
        {
            return 1;
        }

        if (!other.IsPreRelease)
        {
            return -1;
        }

        return ComparePreRelease(PreRelease!, other.PreRelease!);
    }

    public override string ToString() =>
        IsPreRelease
            ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-{PreRelease}")
            : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    private static bool TryParseCoreComponent(ReadOnlySpan<char> span, out int value)
    {
        value = 0;
        if (span.IsEmpty || (span.Length > 1 && span[0] == '0'))
        {
            return false;
        }

        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0;
    }

    private static bool IsValidDotSeparatedIdentifiers(ReadOnlySpan<char> span, bool forbidNumericLeadingZeros)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        var start = 0;
        while (true)
        {
            var dotOffset = span[start..].IndexOf('.');
            var segment = dotOffset < 0 ? span[start..] : span.Slice(start, dotOffset);
            if (segment.IsEmpty)
            {
                return false;
            }

            var allDigits = true;
            for (var i = 0; i < segment.Length; i++)
            {
                var ch = segment[i];
                var isDigit = ch is >= '0' and <= '9';
                var isAllowed = isDigit
                    || (ch is >= 'A' and <= 'Z')
                    || (ch is >= 'a' and <= 'z')
                    || ch == '-';
                if (!isAllowed)
                {
                    return false;
                }

                if (!isDigit)
                {
                    allDigits = false;
                }
            }

            if (forbidNumericLeadingZeros && allDigits && segment.Length > 1 && segment[0] == '0')
            {
                return false;
            }

            if (dotOffset < 0)
            {
                return true;
            }

            start += dotOffset + 1;
        }
    }

    private static int ComparePreRelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var shared = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < shared; i++)
        {
            var a = leftParts[i];
            var b = rightParts[i];
            if (string.Equals(a, b, StringComparison.Ordinal))
            {
                continue;
            }

            var aNumeric = IsAllAsciiDigits(a);
            var bNumeric = IsAllAsciiDigits(b);
            if (aNumeric && bNumeric)
            {
                // SemVer 2.0 forbids leading zeros on numeric identifiers; compare length then ASCII digits
                // so arbitrarily large numeric identifiers never overflow int/long.
                var lenCmp = a.Length.CompareTo(b.Length);
                return lenCmp != 0 ? lenCmp : string.CompareOrdinal(a, b);
            }

            if (aNumeric != bNumeric)
            {
                // SemVer 2.0 §11.4.3: numeric identifiers always have lower precedence than non-numeric.
                return aNumeric ? -1 : 1;
            }

            return string.CompareOrdinal(a, b);
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static bool IsAllAsciiDigits(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
