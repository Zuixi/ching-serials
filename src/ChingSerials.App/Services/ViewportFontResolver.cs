using Microsoft.UI.Xaml.Media;

namespace ChingSerials.App.Services;

/// <summary>
/// Resolves user-configured viewport font family names into WinUI <see cref="FontFamily"/> values
/// that always fall back cleanly to the built-in monospace stack when a font or glyph is unavailable.
/// </summary>
public static class ViewportFontResolver
{
    public const string DefaultFallbackStack = "Cascadia Mono, Consolas, Courier New";
    private const string FallbackSuffix = ", " + DefaultFallbackStack;

    public static string BuildFontFamilySource(string? configuredFamily)
    {
        if (string.IsNullOrWhiteSpace(configuredFamily))
        {
            return DefaultFallbackStack;
        }

        var trimmed = configuredFamily.Trim().Trim(',').Trim();
        if (trimmed.Length == 0
            || string.Equals(trimmed, DefaultFallbackStack, StringComparison.OrdinalIgnoreCase))
        {
            return DefaultFallbackStack;
        }

        if (trimmed.Length > FallbackSuffix.Length
            && trimmed.EndsWith(FallbackSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return $"{trimmed}{FallbackSuffix}";
    }

    public static FontFamily CreateFontFamily(string? configuredFamily)
    {
        var source = BuildFontFamilySource(configuredFamily);
        try
        {
            return new FontFamily(source);
        }
        catch (ArgumentException)
        {
            return new FontFamily(DefaultFallbackStack);
        }
    }
}
