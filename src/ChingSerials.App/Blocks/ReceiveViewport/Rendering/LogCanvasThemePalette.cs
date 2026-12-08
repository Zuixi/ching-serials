using ChingSerials.Core.Processing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

/// <summary>
/// Theme-aware color snapshot consumed by <see cref="LogCanvasRenderer"/> on GPU draws.
/// Resolved from <c>ThemeTokens.xaml</c> whenever <c>ActualThemeChanged</c> or High Contrast changes.
/// </summary>
internal sealed class LogCanvasThemePalette
{
    private static readonly Dictionary<AnsiStandardColor, Color> _darkAnsi = new()
    {
        [AnsiStandardColor.Black] = Color.FromArgb(255, 82, 82, 91),
        [AnsiStandardColor.Red] = Color.FromArgb(255, 248, 113, 113),
        [AnsiStandardColor.Green] = Color.FromArgb(255, 74, 222, 128),
        [AnsiStandardColor.Yellow] = Color.FromArgb(255, 250, 204, 21),
        [AnsiStandardColor.Blue] = Color.FromArgb(255, 96, 165, 250),
        [AnsiStandardColor.Magenta] = Color.FromArgb(255, 232, 121, 249),
        [AnsiStandardColor.Cyan] = Color.FromArgb(255, 34, 211, 238),
        [AnsiStandardColor.White] = Color.FromArgb(255, 229, 231, 235),
        [AnsiStandardColor.BrightBlack] = Color.FromArgb(255, 161, 161, 170),
        [AnsiStandardColor.BrightRed] = Color.FromArgb(255, 252, 165, 165),
        [AnsiStandardColor.BrightGreen] = Color.FromArgb(255, 134, 239, 172),
        [AnsiStandardColor.BrightYellow] = Color.FromArgb(255, 254, 240, 138),
        [AnsiStandardColor.BrightBlue] = Color.FromArgb(255, 147, 197, 253),
        [AnsiStandardColor.BrightMagenta] = Color.FromArgb(255, 240, 171, 252),
        [AnsiStandardColor.BrightCyan] = Color.FromArgb(255, 103, 232, 249),
        [AnsiStandardColor.BrightWhite] = Color.FromArgb(255, 255, 255, 255),
    };

    private static readonly Dictionary<AnsiStandardColor, Color> _lightAnsi = new()
    {
        [AnsiStandardColor.Black] = Color.FromArgb(255, 15, 23, 42),
        [AnsiStandardColor.Red] = Color.FromArgb(255, 185, 28, 28),
        [AnsiStandardColor.Green] = Color.FromArgb(255, 21, 128, 61),
        [AnsiStandardColor.Yellow] = Color.FromArgb(255, 161, 98, 7),
        [AnsiStandardColor.Blue] = Color.FromArgb(255, 29, 78, 216),
        [AnsiStandardColor.Magenta] = Color.FromArgb(255, 162, 28, 175),
        [AnsiStandardColor.Cyan] = Color.FromArgb(255, 14, 116, 144),
        [AnsiStandardColor.White] = Color.FromArgb(255, 71, 85, 105),
        [AnsiStandardColor.BrightBlack] = Color.FromArgb(255, 100, 116, 139),
        [AnsiStandardColor.BrightRed] = Color.FromArgb(255, 220, 38, 38),
        [AnsiStandardColor.BrightGreen] = Color.FromArgb(255, 22, 163, 74),
        [AnsiStandardColor.BrightYellow] = Color.FromArgb(255, 202, 138, 4),
        [AnsiStandardColor.BrightBlue] = Color.FromArgb(255, 37, 99, 235),
        [AnsiStandardColor.BrightMagenta] = Color.FromArgb(255, 192, 38, 211),
        [AnsiStandardColor.BrightCyan] = Color.FromArgb(255, 8, 145, 178),
        [AnsiStandardColor.BrightWhite] = Color.FromArgb(255, 51, 65, 85),
    };

    public required Color Surface { get; init; }

    public required Color PrimaryText { get; init; }

    public required Color TimestampText { get; init; }

    public required Color RxBadge { get; init; }

    public required Color TxBadge { get; init; }

    public required Color MarkerBadge { get; init; }

    public required Color ChannelABadge { get; init; }

    public required Color ChannelBBadge { get; init; }

    public required Color HoverRow { get; init; }

    public required Color SelectedRow { get; init; }

    public required Color SelectionFill { get; init; }

    public required Color SearchRowHighlight { get; init; }

    public required Color SearchInlineHighlight { get; init; }

    public required bool IsHighContrast { get; init; }

    public required IReadOnlyDictionary<AnsiStandardColor, Color> AnsiColors { get; init; }

    public Color GetAnsiColor(AnsiStandardColor color) =>
        !IsHighContrast && color != AnsiStandardColor.Default && AnsiColors.TryGetValue(color, out var resolved)
            ? resolved
            : PrimaryText;

    public static LogCanvasThemePalette Resolve(FrameworkElement host)
    {
        var isLight = host.ActualTheme == ElementTheme.Light;
        var isHighContrast = new AccessibilitySettings().HighContrast;

        var surfaceFallback = isLight ? Color.FromArgb(255, 249, 250, 251) : Color.FromArgb(255, 28, 28, 28);
        var primaryFallback = isLight ? Color.FromArgb(255, 26, 26, 27) : Color.FromArgb(255, 244, 244, 245);
        var secondaryFallback = isLight ? Color.FromArgb(255, 92, 108, 130) : Color.FromArgb(255, 161, 161, 170);

        var selectionFallback = isLight
            ? Color.FromArgb(68, 0, 120, 212)
            : Color.FromArgb(102, 38, 116, 200);
        var selectionColor = TryGetThemeColor(host, "LogSelectionFillBrush", selectionFallback);
        if (isHighContrast)
        {
            // Keep High Contrast selection legible by applying translucent highlight over row text.
            selectionColor = Color.FromArgb(115, selectionColor.R, selectionColor.G, selectionColor.B);
        }

        var inlineFallback = isLight
            ? Color.FromArgb(175, 250, 204, 21)
            : Color.FromArgb(170, 161, 98, 7);
        var inlineColor = TryGetThemeColor(host, "SearchMatchInlineHighlightBrush", inlineFallback);
        if (isHighContrast)
        {
            inlineColor = Color.FromArgb(120, inlineColor.R, inlineColor.G, inlineColor.B);
        }

        return new LogCanvasThemePalette
        {
            Surface = TryGetThemeColor(host, "WorkbenchSurfaceBrush", surfaceFallback),
            PrimaryText = TryGetThemeColor(host, "TextFillColorPrimaryBrush", primaryFallback),
            TimestampText = TryGetThemeColor(host, "TextFillColorSecondaryBrush", secondaryFallback),
            RxBadge = TryGetThemeColor(host, "RxBadgeBrush", isLight ? Color.FromArgb(255, 14, 116, 144) : Color.FromArgb(255, 56, 189, 248)),
            TxBadge = TryGetThemeColor(host, "TxBadgeBrush", isLight ? Color.FromArgb(255, 194, 65, 12) : Color.FromArgb(255, 251, 146, 60)),
            MarkerBadge = TryGetThemeColor(host, "MarkerBadgeBrush", isLight ? Color.FromArgb(255, 92, 108, 130) : Color.FromArgb(255, 148, 163, 184)),
            ChannelABadge = TryGetThemeColor(host, "ChannelABadgeBrush", isLight ? Color.FromArgb(255, 15, 118, 110) : Color.FromArgb(255, 45, 212, 191)),
            ChannelBBadge = TryGetThemeColor(host, "ChannelBBadgeBrush", isLight ? Color.FromArgb(255, 124, 58, 237) : Color.FromArgb(255, 167, 139, 250)),
            HoverRow = TryGetThemeColor(host, "SurfaceHoverBrush", isLight ? Color.FromArgb(255, 246, 246, 246) : Color.FromArgb(255, 50, 50, 50)),
            SelectedRow = TryGetThemeColor(host, "SelectedRowBackgroundBrush", isLight ? Color.FromArgb(255, 240, 241, 242) : Color.FromArgb(255, 41, 41, 41)),
            SelectionFill = selectionColor,
            SearchRowHighlight = TryGetThemeColor(host, "SearchMatchHighlightBrush", isLight ? Color.FromArgb(255, 254, 240, 138) : Color.FromArgb(255, 54, 35, 17)),
            SearchInlineHighlight = inlineColor,
            IsHighContrast = isHighContrast,
            AnsiColors = isLight ? _lightAnsi : _darkAnsi,
        };
    }

    private static Color TryGetThemeColor(FrameworkElement host, string key, Color fallback)
    {
        if (host.Resources.TryGetValue(key, out var local) && local is SolidColorBrush localBrush)
        {
            return localBrush.Color;
        }

        if (Application.Current?.Resources.TryGetValue(key, out var appRes) == true && appRes is SolidColorBrush appBrush)
        {
            return appBrush.Color;
        }

        return fallback;
    }
}
