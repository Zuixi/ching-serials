using SkiaSharp;

namespace ChingSerials.App.Blocks.Settings;

/// <summary>
/// Lazily enumerates installed Windows font families via <see cref="SKFontManager"/> so Settings
/// can offer monospace and CJK-capable fonts without adding new dependencies or impacting cold startup.
/// Lives strictly under <c>Blocks/Settings</c> (never linked into <c>ChingSerials.Core.Tests</c>).
/// </summary>
public static class FontFamilyCatalog
{
    private static readonly string[] _preferredMonospaceFamilies =
    [
        "Cascadia Mono",
        "Cascadia Code",
        "Consolas",
        "JetBrains Mono",
        "Sarasa Mono SC",
        "Sarasa Fixed SC",
        "Fira Code",
        "Fira Mono",
        "Source Code Pro",
        "Maple Mono",
        "Hack",
        "DejaVu Sans Mono",
        "Ubuntu Mono",
        "Inconsolata",
        "Courier New",
        "NSimSun",
        "SimSun",
    ];

    public static IReadOnlyList<FontFamilyDescriptor> EnumerateInstalled()
    {
        var manager = SKFontManager.Default;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installed = new List<string>();

        foreach (var family in manager.FontFamilies)
        {
            if (string.IsNullOrWhiteSpace(family))
            {
                continue;
            }

            var trimmed = family.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 128 || ContainsControlChar(trimmed))
            {
                continue;
            }

            if (seen.Add(trimmed))
            {
                installed.Add(trimmed);
            }
        }

        var preferredLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _preferredMonospaceFamilies.Length; i++)
        {
            preferredLookup[_preferredMonospaceFamilies[i]] = i;
        }

        var preferred = new List<(int Rank, FontFamilyDescriptor Item)>();
        var otherFixed = new List<FontFamilyDescriptor>();
        var proportional = new List<FontFamilyDescriptor>();

        for (var i = 0; i < installed.Count; i++)
        {
            var name = installed[i];
            if (preferredLookup.TryGetValue(name, out var rank))
            {
                preferred.Add((rank, new FontFamilyDescriptor(name)));
            }
            else if (IsFixedPitch(manager, name))
            {
                otherFixed.Add(new FontFamilyDescriptor(name));
            }
            else
            {
                proportional.Add(new FontFamilyDescriptor(name));
            }
        }

        preferred.Sort(static (a, b) => a.Rank.CompareTo(b.Rank));
        otherFixed.Sort(static (a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.FamilyName, b.FamilyName));
        proportional.Sort(static (a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.FamilyName, b.FamilyName));

        var result = new List<FontFamilyDescriptor>(preferred.Count + otherFixed.Count + proportional.Count);
        for (var i = 0; i < preferred.Count; i++)
        {
            result.Add(preferred[i].Item);
        }

        result.AddRange(otherFixed);
        result.AddRange(proportional);
        return result;
    }

    private static bool IsFixedPitch(SKFontManager manager, string familyName)
    {
        try
        {
            using var typeface = manager.MatchFamily(familyName);
            return typeface?.IsFixedPitch ?? false;
        }
        catch
        {
            return false;
        }
    }

    private static bool ContainsControlChar(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return true;
            }
        }

        return false;
    }
}

public readonly record struct FontFamilyDescriptor(string FamilyName);
