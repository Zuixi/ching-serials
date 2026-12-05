using System.Globalization;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class SettingsViewModel
{
    [ObservableProperty]
    public partial double FontSize { get; set; }

    [ObservableProperty]
    public partial string FontSizeDisplayText { get; set; } = "13 pt";

    [ObservableProperty]
    public partial FontFamilyOptionItem? SelectedFontFamily { get; set; }

    [ObservableProperty]
    public partial string PreviewFontFamilySource { get; set; } = ViewportFontResolver.DefaultFallbackStack;

    [ObservableProperty]
    public partial bool CanResetFontFamily { get; set; }

    public void SelectTheme(string themeKey)
    {
        if (string.IsNullOrWhiteSpace(themeKey)
            || string.Equals(_themeService.CurrentTheme, themeKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SyncSelection(ThemeOptions, themeKey);
        _themeService.ApplyTheme(themeKey);
        PersistSettingsAsync(s => s with { Theme = themeKey }).Forget();
    }

    public void SelectLanguage(string languageKey)
    {
        if (string.IsNullOrWhiteSpace(languageKey)
            || string.Equals(_localization.CurrentLanguage, languageKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SyncSelection(LanguageOptions, languageKey);
        _localization.SetLanguage(languageKey);
        PersistSettingsAsync(s => s with { Language = languageKey }).Forget();
    }

    public void SelectFontSizePreset(string sizeKey)
    {
        if (double.TryParse(sizeKey, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            FontSize = Math.Clamp(Math.Round(parsed), 10.0, 24.0);
        }
    }

    [RelayCommand]
    public void ResetFontFamily()
    {
        if (FontFamilyOptions.Count > 0)
        {
            SelectedFontFamily = FontFamilyOptions[0];
        }
    }

    partial void OnFontSizeChanged(double value)
    {
        if (_isSyncing || double.IsNaN(value))
        {
            return;
        }

        var clamped = Math.Clamp(Math.Round(value), 10.0, 24.0);
        UpdateFontIndicators(clamped);

        foreach (var tab in _tabCoordinator.OpenTabs)
        {
            if (Math.Abs(tab.DisplayOptions.FontSize - clamped) >= 0.05)
            {
                tab.UpdateDisplayOptions(d => d with { FontSize = clamped });
            }
        }

        ScheduleFontSizePersist(clamped);
    }

    partial void OnSelectedFontFamilyChanged(FontFamilyOptionItem? value)
    {
        if (_isSyncing || value is null)
        {
            return;
        }

        var familyKey = value.Key;
        PreviewFontFamilySource = ViewportFontResolver.BuildFontFamilySource(familyKey);
        CanResetFontFamily = !string.IsNullOrEmpty(familyKey);

        foreach (var tab in _tabCoordinator.OpenTabs)
        {
            if (!string.Equals(tab.DisplayOptions.FontFamily, familyKey, StringComparison.Ordinal))
            {
                tab.UpdateDisplayOptions(d => d with { FontFamily = familyKey });
            }
        }

        PersistSettingsAsync(s => s with { ViewportFontFamily = familyKey }).Forget();
    }

    private void SyncAppearanceState(AppSettings current, ITabWorkspaceBase? activeTab)
    {
        SyncSelection(ThemeOptions, _themeService.CurrentTheme);
        SyncSelection(LanguageOptions, _localization.CurrentLanguage);

        var fontSource = activeTab?.DisplayOptions.FontSize ?? current.ViewportFontSize;
        var clampedFont = Math.Clamp(Math.Round(fontSource), 10.0, 24.0);
        FontSize = clampedFont;
        UpdateFontIndicators(clampedFont);

        var familySource = activeTab?.DisplayOptions.FontFamily ?? current.ViewportFontFamily;
        SyncFontFamilySelection(familySource);
    }

    private void EnsureFontFamiliesLoaded()
    {
        if (_fontFamiliesLoaded)
        {
            return;
        }

        _fontFamiliesLoaded = true;
        var installed = FontFamilyCatalog.EnumerateInstalled();

        // Remove any pre-enumeration placeholder inserted before installed fonts were queried so
        // catalog ordering is preserved and missing fonts receive their localized fallback label.
        while (FontFamilyOptions.Count > 1)
        {
            FontFamilyOptions.RemoveAt(FontFamilyOptions.Count - 1);
        }

        var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < FontFamilyOptions.Count; i++)
        {
            existingKeys.Add(FontFamilyOptions[i].Key);
        }

        for (var i = 0; i < installed.Count; i++)
        {
            var entry = installed[i];
            if (existingKeys.Add(entry.FamilyName))
            {
                FontFamilyOptions.Add(new FontFamilyOptionItem
                {
                    Key = entry.FamilyName,
                    Label = entry.FamilyName,
                });
            }
        }
    }

    private void SyncFontFamilySelection(string? familyName)
    {
        var normalized = familyName?.Trim() ?? string.Empty;
        PreviewFontFamilySource = ViewportFontResolver.BuildFontFamilySource(normalized);
        CanResetFontFamily = !string.IsNullOrEmpty(normalized);

        FontFamilyOptionItem? match = null;
        for (var i = 0; i < FontFamilyOptions.Count; i++)
        {
            if (string.Equals(FontFamilyOptions[i].Key, normalized, StringComparison.OrdinalIgnoreCase))
            {
                match = FontFamilyOptions[i];
                break;
            }
        }

        if (match is null && !string.IsNullOrEmpty(normalized))
        {
            var isUnavailable = _fontFamiliesLoaded;
            var label = isUnavailable
                ? _localization.Format("Settings_FontFamilyUnavailableFormat", normalized)
                : normalized;
            match = new FontFamilyOptionItem
            {
                Key = normalized,
                Label = label,
                IsUnavailable = isUnavailable,
            };
            FontFamilyOptions.Insert(Math.Min(1, FontFamilyOptions.Count), match);
        }

        SelectedFontFamily = match ?? (FontFamilyOptions.Count > 0 ? FontFamilyOptions[0] : null);
    }

    private void UpdateAppearanceLocalizedLabels()
    {
        for (var i = 0; i < FontFamilyOptions.Count; i++)
        {
            var option = FontFamilyOptions[i];
            if (option.IsDefault)
            {
                option.Label = _localization.GetString("Settings_FontFamilyDefault");
            }
            else if (option.IsUnavailable)
            {
                option.Label = _localization.Format("Settings_FontFamilyUnavailableFormat", option.Key);
            }
        }
    }

    private void UpdateFontIndicators(double clampedFont)
    {
        var rounded = (int)Math.Round(clampedFont);
        FontSizeDisplayText = string.Create(CultureInfo.InvariantCulture, $"{rounded} pt");
        SyncSelection(FontSizePresets, rounded.ToString(CultureInfo.InvariantCulture));
    }

    public async Task CancelPendingFontPersistenceAsync()
    {
        CancelAndDispose(ref _fontPersistCts);
        try
        {
            await _pendingFontPersistTask;
        }
        catch (Exception ex) when (ex is OperationCanceledException or StorageException or ObjectDisposedException)
        {
            // Non-fatal; caller writes the authoritative settings snapshot next.
        }
    }

    private void ScheduleFontSizePersist(double fontSize)
    {
        CancelAndDispose(ref _fontPersistCts);
        var cts = new CancellationTokenSource();
        _fontPersistCts = cts;
        var persistTask = PersistFontSizeDebouncedAsync(fontSize, cts.Token);
        _pendingFontPersistTask = persistTask;
        persistTask.Forget();
    }

    private async Task PersistFontSizeDebouncedAsync(double fontSize, CancellationToken ct)
    {
        try
        {
            await Task.Delay(FontPersistDebounceMs, ct);
            if (ct.IsCancellationRequested
                || Math.Abs(FontSize - fontSize) >= 0.05
                || Math.Abs(_settingsStore.Current.ViewportFontSize - fontSize) < 0.05)
            {
                return;
            }

            await PersistSettingsAsync(s => s with { ViewportFontSize = fontSize });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer slider drag or disposal.
        }
    }

    private void OnDisplayOptionsChanged(object? sender, DisplayOptions options) =>
        _dispatcher.Enqueue(() =>
        {
            if (!ReferenceEquals(sender, _observedTab))
            {
                return;
            }

            _isSyncing = true;
            try
            {
                var clamped = Math.Clamp(Math.Round(options.FontSize), 10.0, 24.0);
                if (Math.Abs(clamped - FontSize) >= 0.05)
                {
                    CancelAndDispose(ref _fontPersistCts);
                }

                FontSize = clamped;
                UpdateFontIndicators(clamped);
                SyncFontFamilySelection(options.FontFamily);
            }
            finally
            {
                _isSyncing = false;
            }
        });
}
