using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace ChingSerials.App.Services;

/// <summary>
/// Hot-swappable replacement for <c>x:Uid</c>.
/// </summary>
/// <remarks>
/// <c>x:Uid</c> is resolved once by the XAML loader, so switching language at runtime left every
/// XAML-declared string stuck in the startup language while ViewModel-bound strings updated.
/// <c>res:Res.Key</c> uses the same <c>&lt;Uid&gt;.&lt;Property&gt;</c> resource key convention but keeps a
/// weak registry of live targets and re-applies them on <see cref="ILocalizationService.LanguageChanged"/>,
/// giving one single-track localization mechanism with no restart and no visual-tree rebuild.
/// </remarks>
public static class Res
{
    /// <summary>
    /// Closed set of property suffixes used by <c>Resources.resw</c>. Adding a new localizable
    /// property means adding its suffix here (see docs/standards/localization.md).
    /// </summary>
    private static readonly string[] _propertySuffixes =
    [
        "Content",
        "Text",
        "PlaceholderText",
        "Header",
        "OffContent",
        "OnContent",
        "Message",
        "ToolTipService.ToolTip",
        "AutomationProperties.Name",
    ];

    private const string ToolTipSuffix = "ToolTipService.ToolTip";
    private const string AutomationNameSuffix = "AutomationProperties.Name";
    private const int SweepInterval = 512;

    private static readonly Lock _registryLock = new();
    private static readonly List<(WeakReference<DependencyObject> Target, string Key)> _registry = [];
    private static readonly Dictionary<(Type Type, string Suffix), DependencyProperty?> _propertyCache = [];
    private static readonly Dictionary<string, string[]> _suffixCache = [];

    private static ILocalizationService? _localization;

    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key",
        typeof(string),
        typeof(Res),
        new PropertyMetadata(null, OnKeyChanged));

    public static string? GetKey(DependencyObject obj) => (string?)obj.GetValue(KeyProperty);

    public static void SetKey(DependencyObject obj, string? value) => obj.SetValue(KeyProperty, value);

    private static void OnKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not string key || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var localization = EnsureLocalization();
        if (localization is null)
        {
            return;
        }

        Apply(d, key, localization);

        if (d is FrameworkElement frameworkElement)
        {
            // Re-apply after load so a resource wins over inline XAML content, matching x:Uid semantics.
            frameworkElement.Loaded -= OnTargetLoaded;
            frameworkElement.Loaded += OnTargetLoaded;
        }

        lock (_registryLock)
        {
            _registry.Add((new WeakReference<DependencyObject>(d), key));
            if (_registry.Count % SweepInterval == 0)
            {
                Sweep();
            }
        }
    }

    private static void OnTargetLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DependencyObject target || _localization is not { } localization)
        {
            return;
        }

        if (GetKey(target) is { } key)
        {
            Apply(target, key, localization);
        }
    }

    private static void OnLanguageChanged(object? sender, string language)
    {
        if (_localization is not { } localization)
        {
            return;
        }

        List<(DependencyObject Target, string Key)> liveTargets;
        lock (_registryLock)
        {
            Sweep();
            liveTargets = _registry
                .Select(entry => (Resolved: entry.Target.TryGetTarget(out var target) ? target : null, entry.Key))
                .Where(pair => pair.Resolved is not null)
                .Select(pair => (pair.Resolved!, pair.Key))
                .ToList();
        }

        foreach (var (target, key) in liveTargets)
        {
            if (target is FrameworkElement { DispatcherQueue: not null } frameworkElement)
            {
                frameworkElement.DispatcherQueue.TryEnqueue(() => Apply(target, key, localization));
            }
            else
            {
                Apply(target, key, localization);
            }
        }
    }

    private static void Apply(DependencyObject target, string key, ILocalizationService localization)
    {
        foreach (var suffix in ResolveSuffixes(key, localization))
        {
            if (localization.TryGetString(key + "." + suffix, out var value))
            {
                SetValue(target, suffix, value);
            }
        }
    }

    // The resw key set is language-invariant, so cache which suffixes exist per uid. Virtualized rows
    // re-apply on every Loaded, and this keeps that path to the lookups that can actually succeed.
    private static string[] ResolveSuffixes(string key, ILocalizationService localization)
    {
        lock (_registryLock)
        {
            if (_suffixCache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var matched = new List<string>(2);
        foreach (var suffix in _propertySuffixes)
        {
            if (localization.TryGetString(key + "." + suffix, out _))
            {
                matched.Add(suffix);
            }
        }

        var resolved = matched.ToArray();
        lock (_registryLock)
        {
            _suffixCache[key] = resolved;
        }

        return resolved;
    }

    private static void SetValue(DependencyObject target, string suffix, string value)
    {
        if (suffix == AutomationNameSuffix)
        {
            AutomationProperties.SetName(target, value);
            return;
        }

        if (suffix == ToolTipSuffix)
        {
            if (target is FrameworkElement frameworkElement)
            {
                ToolTipService.SetToolTip(frameworkElement, value);
            }

            // Icon-only buttons rely on their tooltip as the accessible name.
            if (target is ButtonBase button
                && string.IsNullOrEmpty(AutomationProperties.GetName(button))
                && IsIconOnlyContent(button.Content))
            {
                AutomationProperties.SetName(button, value);
            }

            return;
        }

        if (ResolveDependencyProperty(target.GetType(), suffix) is { } property)
        {
            target.SetValue(property, value);
        }
    }

    private static bool IsIconOnlyContent(object? content) => content switch
    {
        FontIcon or PathIcon => true,
        Panel panel => panel.Children.Count > 0
            && panel.Children.All(static child => IsIconOnlyContent(child)),
        Border border => border.Child is null || IsIconOnlyContent(border.Child),
        Viewbox viewbox => viewbox.Child is null || IsIconOnlyContent(viewbox.Child),
        _ => false,
    };

    private static DependencyProperty? ResolveDependencyProperty(Type type, string suffix)
    {
        var cacheKey = (type, suffix);
        lock (_registryLock)
        {
            if (_propertyCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }
        }

        // WinUI 3 projects dependency-property identifiers as static *properties* (unlike WPF's static
        // fields), so probe properties first and keep the field lookup as a fallback.
        var identifier = type.GetProperty(suffix + "Property", BindingFlags.FlattenHierarchy | BindingFlags.Public | BindingFlags.Static)
            ?.GetValue(null)
            ?? type.GetField(suffix + "Property", BindingFlags.FlattenHierarchy | BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null);
        var property = identifier as DependencyProperty;

        lock (_registryLock)
        {
            _propertyCache[cacheKey] = property;
        }

        return property;
    }

    private static ILocalizationService? EnsureLocalization()
    {
        if (_localization is not null)
        {
            return _localization;
        }

        if (Application.Current is not App app)
        {
            return null;
        }

        var localization = app.Services.GetService(typeof(ILocalizationService)) as ILocalizationService;
        if (localization is null)
        {
            return null;
        }

        _localization = localization;
        localization.LanguageChanged += OnLanguageChanged;
        return localization;
    }

    // Caller must hold _registryLock.
    private static void Sweep() => _registry.RemoveAll(entry => !entry.Target.TryGetTarget(out _));
}
