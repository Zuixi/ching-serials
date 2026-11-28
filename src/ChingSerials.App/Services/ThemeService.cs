using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace ChingSerials.App.Services;

public interface IThemeService
{
    string CurrentTheme { get; }

    void AttachWindow(Window window);

    void AttachSecondaryWindow(Window window);

    void DetachSecondaryWindow(Window window);

    void ApplyTheme(string theme);
}

public sealed class ThemeService : IThemeService
{
    private readonly List<Window> _secondaryWindows = [];
    private Window? _window;
    private string _currentTheme = "system";

    public string CurrentTheme => _currentTheme;

    public void AttachWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _window = window;

        ApplyBackdropAndTheme(window);
    }

    public void AttachSecondaryWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!_secondaryWindows.Contains(window))
        {
            _secondaryWindows.Add(window);
        }

        ApplyBackdropAndTheme(window);
    }

    public void DetachSecondaryWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _secondaryWindows.Remove(window);
    }

    public void ApplyTheme(string theme)
    {
        _currentTheme = NormalizeTheme(theme);

        if (_window is not null)
        {
            ApplyThemeToWindow(_window);
        }

        for (var i = _secondaryWindows.Count - 1; i >= 0; i--)
        {
            ApplyThemeToWindow(_secondaryWindows[i]);
        }
    }

    private void ApplyBackdropAndTheme(Window window)
    {
        if (MicaController.IsSupported())
        {
            window.SystemBackdrop = new MicaBackdrop();
        }

        ApplyThemeToWindow(window);
    }

    private void ApplyThemeToWindow(Window window)
    {
        if (window.Content is FrameworkElement root)
        {
            root.RequestedTheme = _currentTheme switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }

        if (window.AppWindow is { } appWindow && AppWindowTitleBar.IsCustomizationSupported())
        {
            appWindow.TitleBar.PreferredTheme = _currentTheme switch
            {
                "light" => TitleBarTheme.Light,
                "dark" => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode,
            };
        }
    }

    private static string NormalizeTheme(string? theme)
    {
        if (string.IsNullOrWhiteSpace(theme))
        {
            return "system";
        }

        var lowered = theme.Trim().ToLowerInvariant();
        return lowered is "light" or "dark" ? lowered : "system";
    }
}
