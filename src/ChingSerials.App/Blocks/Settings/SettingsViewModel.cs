using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private const int SavedFeedbackDurationMs = 1800;
    private const int FontPersistDebounceMs = 250;

    private readonly ITabShellCoordinator _tabCoordinator;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IStoragePaths _storagePaths;
    private readonly IThemeService _themeService;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;

    private ITabWorkspaceBase? _observedTab;
    private ISessionWorkspace? _observedSerialTab;
    private bool _isSyncing;
    private CancellationTokenSource? _savedFeedbackCts;
    private CancellationTokenSource? _fontPersistCts;

    [ObservableProperty]
    public partial SettingsSectionKind ActiveSection { get; set; }

    [ObservableProperty]
    public partial double FontSize { get; set; }

    [ObservableProperty]
    public partial string FontSizeDisplayText { get; set; } = "13 pt";

    [ObservableProperty]
    public partial bool EnterSends { get; set; }

    [ObservableProperty]
    public partial bool AutoReconnect { get; set; }

    [ObservableProperty]
    public partial bool IsDemoMode { get; set; }

    [ObservableProperty]
    public partial bool IsFloodRunning { get; set; }

    [ObservableProperty]
    public partial bool IsFloodBusy { get; set; }

    [ObservableProperty]
    public partial bool HasActiveSerialWorkspace { get; set; }

    [ObservableProperty]
    public partial string FloodButtonText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StorageHeaderText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StorageDescriptionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SectionTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SectionSubtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowSavedFeedback { get; set; }

    [ObservableProperty]
    public partial string SavedFeedbackText { get; set; } = string.Empty;

    public SettingsViewModel(
        ITabShellCoordinator tabCoordinator,
        ISettingsWindowService settingsWindowService,
        IAppSettingsStore settingsStore,
        IStoragePaths storagePaths,
        IThemeService themeService,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher)
    {
        _tabCoordinator = tabCoordinator;
        _settingsWindowService = settingsWindowService;
        _settingsStore = settingsStore;
        _storagePaths = storagePaths;
        _themeService = themeService;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;

        NavItems =
        [
            new SettingsNavItem { Kind = SettingsSectionKind.Appearance, Glyph = "\uE790" },
            new SettingsNavItem { Kind = SettingsSectionKind.Interaction, Glyph = "\uE765" },
            new SettingsNavItem { Kind = SettingsSectionKind.Storage, Glyph = "\uE8B7" },
            new SettingsNavItem { Kind = SettingsSectionKind.AiMcp, Glyph = "\uE99A", ShowTopSeparator = true },
            new SettingsNavItem { Kind = SettingsSectionKind.Developer, Glyph = "\uEC7A" },
        ];

        ThemeOptions =
        [
            new SettingsOptionItem { Key = "system", Glyph = "\uE7F4" },
            new SettingsOptionItem { Key = "light", Glyph = "\uE706" },
            new SettingsOptionItem { Key = "dark", Glyph = "\uE708" },
        ];

        LanguageOptions =
        [
            new SettingsOptionItem { Key = "system" },
            new SettingsOptionItem { Key = "en-US", Label = "English" },
            new SettingsOptionItem { Key = "zh-CN", Label = "简体中文" },
        ];

        HistoryLimitOptions =
        [
            new SettingsOptionItem { Key = "5000", Label = "5K" },
            new SettingsOptionItem { Key = "10000", Label = "10K" },
            new SettingsOptionItem { Key = "25000", Label = "25K" },
            new SettingsOptionItem { Key = "50000", Label = "50K" },
            new SettingsOptionItem { Key = "100000", Label = "100K" },
        ];

        FontSizePresets =
        [
            new SettingsOptionItem { Key = "12", Label = "12" },
            new SettingsOptionItem { Key = "13", Label = "13" },
            new SettingsOptionItem { Key = "14", Label = "14" },
            new SettingsOptionItem { Key = "16", Label = "16" },
        ];

        _tabCoordinator.ActiveTabChanged += OnActiveTabChanged;
        _settingsStore.Changed += OnAppSettingsChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        RebindObservedTab();
        UpdateLocalizedLabels();
        RefreshFromCurrentState();
        SelectSection(SettingsSectionKind.Appearance);
    }

    public ObservableCollection<SettingsNavItem> NavItems { get; }

    public ObservableCollection<SettingsOptionItem> ThemeOptions { get; }

    public ObservableCollection<SettingsOptionItem> LanguageOptions { get; }

    public ObservableCollection<SettingsOptionItem> HistoryLimitOptions { get; }

    public ObservableCollection<SettingsOptionItem> FontSizePresets { get; }

    public bool IsAppearanceSection => ActiveSection == SettingsSectionKind.Appearance;

    public bool IsInteractionSection => ActiveSection == SettingsSectionKind.Interaction;

    public bool IsStorageSection => ActiveSection == SettingsSectionKind.Storage;

    public bool IsAiMcpSection => ActiveSection == SettingsSectionKind.AiMcp;

    public bool IsDeveloperSection => ActiveSection == SettingsSectionKind.Developer;

    public bool CanToggleFlood => HasActiveSerialWorkspace && !IsFloodBusy;

    public string AppVersionText { get; } = FormatAppVersion();

    public void RefreshFromCurrentState()
    {
        _isSyncing = true;
        try
        {
            var current = _settingsStore.Current;
            var activeTab = _tabCoordinator.ActiveTab;
            var activeSerial = _tabCoordinator.ActiveSerialWorkspace;

            SyncSelection(ThemeOptions, _themeService.CurrentTheme);
            SyncSelection(LanguageOptions, _localization.CurrentLanguage);

            var fontSource = activeTab?.DisplayOptions.FontSize ?? current.ViewportFontSize;
            var clampedFont = Math.Clamp(Math.Round(fontSource), 10.0, 24.0);
            FontSize = clampedFont;
            UpdateFontIndicators(clampedFont);

            EnterSends = activeSerial?.EnterSends ?? current.EnterSends;
            AutoReconnect = activeSerial?.Session.AutoReconnectEnabled ?? current.AutoReconnect;
            HasActiveSerialWorkspace = activeSerial is not null;
            IsDemoMode = activeSerial?.IsDemoMode ?? false;
            IsFloodRunning = activeSerial?.IsLoopbackFloodRunning ?? false;
            OnPropertyChanged(nameof(CanToggleFlood));

            var targetLimit = NormalizeHistoryLimit(current.MaxBufferedFrames).ToString(CultureInfo.InvariantCulture);
            SyncSelection(HistoryLimitOptions, targetLimit);

            UpdateDynamicLabels();
        }
        finally
        {
            _isSyncing = false;
        }
    }

    [RelayCommand]
    public void SelectSection(SettingsSectionKind section)
    {
        ActiveSection = section;
        for (var i = 0; i < NavItems.Count; i++)
        {
            NavItems[i].IsSelected = NavItems[i].Kind == section;
        }

        OnPropertyChanged(nameof(IsAppearanceSection));
        OnPropertyChanged(nameof(IsInteractionSection));
        OnPropertyChanged(nameof(IsStorageSection));
        OnPropertyChanged(nameof(IsAiMcpSection));
        OnPropertyChanged(nameof(IsDeveloperSection));
        UpdateSectionHeader();
    }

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

    public void SelectHistoryLimit(string limitKey)
    {
        if (!int.TryParse(limitKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return;
        }

        var normalized = NormalizeHistoryLimit(parsed);
        var normalizedKey = normalized.ToString(CultureInfo.InvariantCulture);
        if (_settingsStore.Current.MaxBufferedFrames == normalized)
        {
            SyncSelection(HistoryLimitOptions, normalizedKey);
            return;
        }

        SyncSelection(HistoryLimitOptions, normalizedKey);
        foreach (var tab in _tabCoordinator.OpenTabs)
        {
            tab.Frames.SetCapacity(normalized);
        }

        PersistSettingsAsync(s => s with { MaxBufferedFrames = normalized }).Forget();
    }

    public void SelectFontSizePreset(string sizeKey)
    {
        if (double.TryParse(sizeKey, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            FontSize = Math.Clamp(Math.Round(parsed), 10.0, 24.0);
        }
    }

    [RelayCommand]
    public void CloseSettings() => _settingsWindowService.CloseIfOpen();

    [RelayCommand]
    public void OpenDataFolder() =>
        _dialogService.OpenFolderInExplorer(_storagePaths.DataDirectory);

    [RelayCommand]
    public async Task ToggleFloodAsync()
    {
        var activeSerial = _tabCoordinator.ActiveSerialWorkspace;
        if (IsFloodBusy || activeSerial is null)
        {
            return;
        }

        IsFloodBusy = true;
        OnPropertyChanged(nameof(CanToggleFlood));
        try
        {
            await activeSerial.ToggleLoopbackFloodAsync();
            RefreshFromCurrentState();
        }
        finally
        {
            IsFloodBusy = false;
            OnPropertyChanged(nameof(CanToggleFlood));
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

    partial void OnEnterSendsChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        foreach (var tab in _tabCoordinator.OpenTabs)
        {
            if (tab is ISessionWorkspace serial)
            {
                serial.EnterSends = value;
            }
        }

        PersistSettingsAsync(s => s with { EnterSends = value }).Forget();
    }

    partial void OnAutoReconnectChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        foreach (var tab in _tabCoordinator.OpenTabs)
        {
            if (tab is ISessionWorkspace serial)
            {
                serial.Session.AutoReconnectEnabled = value;
            }
        }

        PersistSettingsAsync(s => s with { AutoReconnect = value }).Forget();
    }

    partial void OnIsDemoModeChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        if (_tabCoordinator.ActiveSerialWorkspace is { } activeSerial)
        {
            activeSerial.IsDemoMode = value;
        }
    }

    private void ScheduleFontSizePersist(double fontSize)
    {
        CancelAndDispose(ref _fontPersistCts);
        var cts = new CancellationTokenSource();
        _fontPersistCts = cts;
        PersistFontSizeDebouncedAsync(fontSize, cts.Token).Forget();
    }

    private async Task PersistFontSizeDebouncedAsync(double fontSize, CancellationToken ct)
    {
        try
        {
            await Task.Delay(FontPersistDebounceMs, ct);
            await PersistSettingsAsync(s => s with { ViewportFontSize = fontSize });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer slider drag or disposal.
        }
    }

    private async Task PersistSettingsAsync(Func<AppSettings, AppSettings> updater)
    {
        try
        {
            var updated = updater(_settingsStore.Current);
            await _settingsStore.SaveAsync(updated);
            TriggerSavedFeedback();
        }
        catch (StorageException ex)
        {
            var detail = ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath);
            _tabCoordinator.ActiveTabMessenger?.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                detail,
                InfoBarSeverity.Error));
        }
    }

    private void TriggerSavedFeedback()
    {
        _dispatcher.Enqueue(() =>
        {
            CancelAndDispose(ref _savedFeedbackCts);
            var cts = new CancellationTokenSource();
            _savedFeedbackCts = cts;

            SavedFeedbackText = _localization.GetString("Settings_SavedBadge");
            ShowSavedFeedback = true;
            HideSavedFeedbackAfterDelayAsync(cts.Token).Forget();
        });
    }

    private async Task HideSavedFeedbackAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(SavedFeedbackDurationMs, ct);
            _dispatcher.Enqueue(() => ShowSavedFeedback = false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer save or disposal.
        }
    }

    private void UpdateLocalizedLabels()
    {
        NavItems[0].Title = _localization.GetString("Settings_NavAppearance");
        NavItems[1].Title = _localization.GetString("Settings_NavInteraction");
        NavItems[2].Title = _localization.GetString("Settings_NavStorage");
        NavItems[3].Title = _localization.GetString("Settings_NavAiMcp");
        NavItems[4].Title = _localization.GetString("Settings_NavDeveloper");

        ThemeOptions[0].Label = _localization.GetString("Settings_ThemeSystem");
        ThemeOptions[1].Label = _localization.GetString("Settings_ThemeLight");
        ThemeOptions[2].Label = _localization.GetString("Settings_ThemeDark");

        LanguageOptions[0].Label = _localization.GetString("Settings_LanguageSystem");
        SavedFeedbackText = _localization.GetString("Settings_SavedBadge");

        UpdateSectionHeader();
        UpdateDynamicLabels();
    }

    private void UpdateSectionHeader()
    {
        (SectionTitle, SectionSubtitle) = ActiveSection switch
        {
            SettingsSectionKind.Appearance => (
                _localization.GetString("Settings_NavAppearance"),
                _localization.GetString("Settings_SectionAppearanceSubtitle")),
            SettingsSectionKind.Interaction => (
                _localization.GetString("Settings_NavInteraction"),
                _localization.GetString("Settings_SectionInteractionSubtitle")),
            SettingsSectionKind.Storage => (
                _localization.GetString("Settings_NavStorage"),
                _localization.GetString("Settings_SectionStorageSubtitle")),
            SettingsSectionKind.AiMcp => (
                _localization.GetString("Settings_NavAiMcp"),
                _localization.GetString("Settings_SectionAiMcpSubtitle")),
            _ => (
                _localization.GetString("Settings_NavDeveloper"),
                _localization.GetString("Settings_SectionDeveloperSubtitle")),
        };
    }

    private void UpdateDynamicLabels()
    {
        FloodButtonText = IsFloodRunning
            ? _localization.GetString("Settings_FloodToggleStop")
            : _localization.GetString("Settings_FloodToggleStart");

        StorageHeaderText = _storagePaths.IsPortableMode
            ? _localization.GetString("Settings_StorageTitlePortable")
            : _localization.GetString("Settings_StorageTitleStandard");

        StorageDescriptionText = _storagePaths.IsPortableMode
            ? _localization.Format("Settings_StorageModePortable", _storagePaths.DataDirectory)
            : _localization.Format("Settings_StorageModeStandard", _storagePaths.DataDirectory);
    }

    private void UpdateFontIndicators(double clampedFont)
    {
        var rounded = (int)Math.Round(clampedFont);
        FontSizeDisplayText = string.Create(CultureInfo.InvariantCulture, $"{rounded} pt");
        SyncSelection(FontSizePresets, rounded.ToString(CultureInfo.InvariantCulture));
    }

    private static void SyncSelection(ObservableCollection<SettingsOptionItem> items, string selectedKey)
    {
        for (var i = 0; i < items.Count; i++)
        {
            items[i].IsSelected = string.Equals(items[i].Key, selectedKey, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string FormatAppVersion()
    {
        var assembly = typeof(SettingsViewModel).Assembly;
        var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var plusIndex = infoVersion.IndexOf('+', StringComparison.Ordinal);
            var clean = plusIndex >= 0 ? infoVersion[..plusIndex] : infoVersion;
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return $"v{clean}";
            }
        }

        var version = assembly.GetName().Version;
        return version is not null ? $"v{version.Major}.{version.Minor}.{version.Build}" : "v0.0.3";
    }

    private static int NormalizeHistoryLimit(int value) => value switch
    {
        <= 7_500 => 5_000,
        <= 17_500 => 10_000,
        <= 37_500 => 25_000,
        <= 75_000 => 50_000,
        _ => 100_000,
    };

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        cts.Dispose();
        cts = null;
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
                FontSize = clamped;
                UpdateFontIndicators(clamped);
            }
            finally
            {
                _isSyncing = false;
            }
        });

    private void OnDemoModeChanged(object? sender, bool isDemo) =>
        _dispatcher.Enqueue(() =>
        {
            if (!ReferenceEquals(sender, _observedSerialTab))
            {
                return;
            }

            _isSyncing = true;
            try
            {
                IsDemoMode = isDemo;
            }
            finally
            {
                _isSyncing = false;
            }
        });

    private void OnLoopbackFloodChanged(object? sender, bool isRunning) =>
        _dispatcher.Enqueue(() =>
        {
            if (!ReferenceEquals(sender, _observedSerialTab))
            {
                return;
            }

            IsFloodRunning = isRunning;
            UpdateDynamicLabels();
        });

    private void OnAppSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher.Enqueue(() =>
        {
            _isSyncing = true;
            try
            {
                EnterSends = settings.EnterSends;
                AutoReconnect = settings.AutoReconnect;
                var targetLimit = NormalizeHistoryLimit(settings.MaxBufferedFrames).ToString(CultureInfo.InvariantCulture);
                SyncSelection(HistoryLimitOptions, targetLimit);
            }
            finally
            {
                _isSyncing = false;
            }
        });

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            UpdateLocalizedLabels();
            RefreshFromCurrentState();
        });

    private void OnActiveTabChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            RebindObservedTab();
            RefreshFromCurrentState();
        });

    private void RebindObservedTab()
    {
        DetachObservedTab();

        _observedTab = _tabCoordinator.ActiveTab;
        if (_observedTab is not null)
        {
            _observedTab.DisplayOptionsChanged += OnDisplayOptionsChanged;
        }

        _observedSerialTab = _tabCoordinator.ActiveSerialWorkspace;
        if (_observedSerialTab is not null)
        {
            _observedSerialTab.DemoModeChanged += OnDemoModeChanged;
            _observedSerialTab.LoopbackFloodChanged += OnLoopbackFloodChanged;
        }
    }

    private void DetachObservedTab()
    {
        if (_observedTab is not null)
        {
            _observedTab.DisplayOptionsChanged -= OnDisplayOptionsChanged;
            _observedTab = null;
        }

        if (_observedSerialTab is not null)
        {
            _observedSerialTab.DemoModeChanged -= OnDemoModeChanged;
            _observedSerialTab.LoopbackFloodChanged -= OnLoopbackFloodChanged;
            _observedSerialTab = null;
        }
    }

    public void Dispose()
    {
        CancelAndDispose(ref _savedFeedbackCts);
        CancelAndDispose(ref _fontPersistCts);

        _tabCoordinator.ActiveTabChanged -= OnActiveTabChanged;
        _settingsStore.Changed -= OnAppSettingsChanged;
        DetachObservedTab();
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
