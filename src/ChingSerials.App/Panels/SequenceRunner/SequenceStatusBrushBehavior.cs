using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ChingSerials.App.Panels.SequenceRunner;

/// <summary>Semantic classification of a step's live execution badge.</summary>
public enum SequenceStatusKind
{
    None = 0,
    Passed,
    Failed,
    Waiting,
    Inactive,
}

/// <summary>
/// Applies the theme-appropriate status color to a step badge using the existing
/// <c>ThemeTokens.xaml</c> brushes, and re-applies it when the element's theme changes.
/// Resolution is a no-op when <see cref="Application.Current"/> is unavailable (e.g. tests).
/// </summary>
public static class SequenceStatusBrushBehavior
{
    public static readonly DependencyProperty StatusKindProperty = DependencyProperty.RegisterAttached(
        "StatusKind",
        typeof(SequenceStatusKind),
        typeof(SequenceStatusBrushBehavior),
        new PropertyMetadata(SequenceStatusKind.None, OnStatusKindChanged));

    private static readonly DependencyProperty _isThemeSubscribedProperty = DependencyProperty.RegisterAttached(
        "IsThemeSubscribed",
        typeof(bool),
        typeof(SequenceStatusBrushBehavior),
        new PropertyMetadata(false));

    public static SequenceStatusKind GetStatusKind(DependencyObject element) =>
        (SequenceStatusKind)element.GetValue(StatusKindProperty);

    public static void SetStatusKind(DependencyObject element, SequenceStatusKind value) =>
        element.SetValue(StatusKindProperty, value);

    private static void OnStatusKindChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock textBlock)
        {
            return;
        }

        if (textBlock.GetValue(_isThemeSubscribedProperty) is not true)
        {
            textBlock.SetValue(_isThemeSubscribedProperty, true);
            textBlock.ActualThemeChanged += OnActualThemeChanged;
        }

        Apply(textBlock, e.NewValue is SequenceStatusKind kind ? kind : SequenceStatusKind.None);
    }

    private static void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (sender is TextBlock textBlock)
        {
            Apply(textBlock, GetStatusKind(textBlock));
        }
    }

    private static void Apply(TextBlock textBlock, SequenceStatusKind kind)
    {
        var resourceKey = kind switch
        {
            SequenceStatusKind.Passed => "ConnectedStatusBrush",
            SequenceStatusKind.Failed => "ErrorStatusBrush",
            SequenceStatusKind.Waiting => "ReconnectingStatusBrush",
            SequenceStatusKind.Inactive => "DisconnectedStatusBrush",
            _ => null,
        };

        if (resourceKey is not null && ResolveBrush(resourceKey, textBlock.ActualTheme) is { } brush)
        {
            textBlock.Foreground = brush;
        }
    }

    private static Brush? ResolveBrush(string key, ElementTheme theme)
    {
        if (Application.Current is not { } app)
        {
            return null;
        }

        return ResolveInDictionary(app.Resources, key, theme == ElementTheme.Light);
    }

    private static Brush? ResolveInDictionary(ResourceDictionary resources, string key, bool isLight)
    {
        if (TryGetFromTheme(resources, isLight ? "Light" : "Default", key, out var brush)
            || TryGetFromTheme(resources, isLight ? "Default" : "Light", key, out brush))
        {
            return brush;
        }

        foreach (var merged in resources.MergedDictionaries)
        {
            if (ResolveInDictionary(merged, key, isLight) is { } nested)
            {
                return nested;
            }
        }

        return TryGetValue(resources, key, out var direct) ? direct as Brush : null;
    }

    private static bool TryGetFromTheme(ResourceDictionary resources, string themeKey, string key, out Brush? brush)
    {
        brush = null;
        if (resources.ThemeDictionaries is IDictionary<object, object> themes
            && themes.ContainsKey(themeKey)
            && themes[themeKey] is ResourceDictionary themed
            && TryGetValue(themed, key, out var value))
        {
            brush = value as Brush;
        }

        return brush is not null;
    }

    private static bool TryGetValue(ResourceDictionary dictionary, string key, out object? value)
    {
        value = null;
        if (dictionary is IDictionary<object, object> map && map.ContainsKey(key))
        {
            value = map[key];
        }

        return value is not null;
    }
}
