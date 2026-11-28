using ChingSerials.Core.Processing;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public static class AnsiTextBlockBehavior
{
    public static readonly DependencyProperty FrameItemProperty =
        DependencyProperty.RegisterAttached(
            "FrameItem",
            typeof(RenderedFrameItem),
            typeof(AnsiTextBlockBehavior),
            new PropertyMetadata(null, OnFrameItemChanged));

    private static readonly DependencyProperty _isThemeSubscribedProperty =
        DependencyProperty.RegisterAttached(
            "IsThemeSubscribed",
            typeof(bool),
            typeof(AnsiTextBlockBehavior),
            new PropertyMetadata(false));

    // Dark-theme ANSI palette (readable on #1C1C1C).
    private static readonly Dictionary<AnsiStandardColor, Color> _darkPalette = new()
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
        [AnsiStandardColor.BrightWhite] = Colors.White,
    };

    // Light-theme ANSI palette (high contrast on #F9FAFB; White/BrightWhite stay readable).
    private static readonly Dictionary<AnsiStandardColor, Color> _lightPalette = new()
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

    [ThreadStatic]
    private static Dictionary<AnsiStandardColor, SolidColorBrush>? _threadDarkBrushes;

    [ThreadStatic]
    private static Dictionary<AnsiStandardColor, SolidColorBrush>? _threadLightBrushes;

    public static RenderedFrameItem? GetFrameItem(DependencyObject obj) =>
        (RenderedFrameItem?)obj.GetValue(FrameItemProperty);

    public static void SetFrameItem(DependencyObject obj, RenderedFrameItem? value) =>
        obj.SetValue(FrameItemProperty, value);

    private static void OnFrameItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock textBlock)
        {
            return;
        }

        if (!(bool)textBlock.GetValue(_isThemeSubscribedProperty))
        {
            textBlock.SetValue(_isThemeSubscribedProperty, true);
            textBlock.ActualThemeChanged += OnTextBlockActualThemeChanged;
        }

        Render(textBlock, e.NewValue as RenderedFrameItem);
    }

    private static void OnTextBlockActualThemeChanged(FrameworkElement sender, object args)
    {
        if (sender is TextBlock textBlock && GetFrameItem(textBlock) is { AnsiRuns.Count: > 0 } item)
        {
            Render(textBlock, item);
        }
    }

    private static void Render(TextBlock textBlock, RenderedFrameItem? item)
    {
        if (item is null)
        {
            textBlock.Inlines.Clear();
            textBlock.Text = string.Empty;
            return;
        }

        // Fast path: zero Run allocations when no ANSI SGR spans exist (95%+ of frames).
        if (item.AnsiRuns is null || item.AnsiRuns.Count == 0)
        {
            if (textBlock.Inlines.Count > 0)
            {
                textBlock.Inlines.Clear();
            }

            textBlock.Text = item.PlainText;
            return;
        }

        var brushes = GetPaletteBrushes(textBlock.ActualTheme == ElementTheme.Light);
        textBlock.Inlines.Clear();
        for (var i = 0; i < item.AnsiRuns.Count; i++)
        {
            var ansiRun = item.AnsiRuns[i];
            if (string.IsNullOrEmpty(ansiRun.Text))
            {
                continue;
            }

            var run = new Run { Text = ansiRun.Text };
            if (ansiRun.Foreground != AnsiStandardColor.Default
                && brushes.TryGetValue(ansiRun.Foreground, out var brush))
            {
                run.Foreground = brush;
            }

            if (ansiRun.IsBold)
            {
                run.FontWeight = FontWeights.SemiBold;
            }

            if (ansiRun.IsUnderline)
            {
                run.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
            }

            textBlock.Inlines.Add(run);
        }
    }

    private static Dictionary<AnsiStandardColor, SolidColorBrush> GetPaletteBrushes(bool isLight)
    {
        if (isLight)
        {
            return _threadLightBrushes ??= BuildBrushes(_lightPalette);
        }

        return _threadDarkBrushes ??= BuildBrushes(_darkPalette);
    }

    private static Dictionary<AnsiStandardColor, SolidColorBrush> BuildBrushes(Dictionary<AnsiStandardColor, Color> palette)
    {
        var map = new Dictionary<AnsiStandardColor, SolidColorBrush>(palette.Count);
        foreach (var (key, color) in palette)
        {
            map[key] = new SolidColorBrush(color);
        }

        return map;
    }
}
