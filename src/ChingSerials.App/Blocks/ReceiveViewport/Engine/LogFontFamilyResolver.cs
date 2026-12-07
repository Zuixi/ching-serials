namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

/// <summary>
/// Resolves a user-configured font family into a single installed family name accepted by DirectWrite
/// (<c>CanvasTextFormat.FontFamily</c>). DirectWrite does not parse XAML comma-separated font lists;
/// passing one silently falls back to a proportional UI font.
/// </summary>
public static class LogFontFamilyResolver
{
    private static readonly string[] _fallbackCandidates =
    [
        "Cascadia Mono",
        "Consolas",
        "Courier New",
        "Segoe UI",
    ];

    public static string ResolveDirectWriteFamily(string? configuredFamily, IReadOnlyList<string> installedFamilies)
    {
        ArgumentNullException.ThrowIfNull(installedFamilies);

        if (!string.IsNullOrWhiteSpace(configuredFamily))
        {
            var parts = configuredFamily.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                if (TryFindInstalled(parts[i], installedFamilies, out var matched))
                {
                    return matched;
                }
            }
        }

        for (var i = 0; i < _fallbackCandidates.Length; i++)
        {
            if (TryFindInstalled(_fallbackCandidates[i], installedFamilies, out var matched))
            {
                return matched;
            }
        }

        return installedFamilies.Count > 0 ? installedFamilies[0] : "Consolas";
    }

    private static bool TryFindInstalled(string candidate, IReadOnlyList<string> installedFamilies, out string matched)
    {
        for (var i = 0; i < installedFamilies.Count; i++)
        {
            if (string.Equals(installedFamilies[i], candidate, StringComparison.OrdinalIgnoreCase))
            {
                matched = installedFamilies[i];
                return true;
            }
        }

        matched = string.Empty;
        return false;
    }
}
