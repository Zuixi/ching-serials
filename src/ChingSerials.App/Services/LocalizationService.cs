using System.Globalization;
using Microsoft.Windows.ApplicationModel.Resources;

namespace ChingSerials.App.Services;

public interface ILocalizationService
{
    string CurrentLanguage { get; }

    event EventHandler<string>? LanguageChanged;

    string GetString(string key);

    string Format(string key, params object[] args);

    void SetLanguage(string languageTag);
}

public sealed class MrtLocalizationService : ILocalizationService
{
    private readonly ResourceManager _resourceManager;
    private readonly Lock _lock = new();

    private ResourceContext _activeContext;
    private readonly ResourceContext _fallbackContext;
    private string _currentLanguage = "system";

    public MrtLocalizationService()
    {
        _resourceManager = new ResourceManager();
        _fallbackContext = _resourceManager.CreateResourceContext();
        _fallbackContext.QualifierValues["Language"] = "en-US";
        _activeContext = CreateContextFor("system");
    }

    public string CurrentLanguage
    {
        get
        {
            lock (_lock)
            {
                return _currentLanguage;
            }
        }
    }

    public event EventHandler<string>? LanguageChanged;

    public string GetString(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        ResourceContext active;
        ResourceContext fallback;
        lock (_lock)
        {
            active = _activeContext;
            fallback = _fallbackContext;
        }

        var normalizedKey = key.Replace('.', '/');
        var candidate = _resourceManager.MainResourceMap.TryGetValue($"Resources/{normalizedKey}", active)
            ?? _resourceManager.MainResourceMap.TryGetValue($"Resources/{key}", active)
            ?? _resourceManager.MainResourceMap.TryGetValue($"Resources/{normalizedKey}", fallback)
            ?? _resourceManager.MainResourceMap.TryGetValue($"Resources/{key}", fallback);

        return candidate?.ValueAsString ?? key;
    }

    public string Format(string key, params object[] args)
    {
        var template = GetString(key);
        if (args is null || args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    public void SetLanguage(string languageTag)
    {
        var normalized = NormalizeTag(languageTag);
        lock (_lock)
        {
            if (_currentLanguage.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _currentLanguage = normalized;
            _activeContext = CreateContextFor(normalized);
        }

        LanguageChanged?.Invoke(this, normalized);
    }

    private ResourceContext CreateContextFor(string languageTag)
    {
        var context = _resourceManager.CreateResourceContext();
        var resolved = ResolveEffectiveTag(languageTag);
        context.QualifierValues["Language"] = resolved;
        return context;
    }

    private static string NormalizeTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return "system";
        }

        var trimmed = tag.Trim();
        if (trimmed.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }

        if (trimmed.Equals("en-US", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return "en-US";
        }

        return "system";
    }

    private static string ResolveEffectiveTag(string tag)
    {
        if (tag.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            var uiName = CultureInfo.CurrentUICulture.Name;
            return uiName.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en-US";
        }

        return tag;
    }
}
