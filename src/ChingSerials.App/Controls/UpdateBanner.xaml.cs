using ChingSerials.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Controls;

/// <summary>
/// Non-blocking window-scoped update notification bar hosted via DI inside a tab's
/// <c>UpdateBannerSlot</c>. Uses OneWay open state and <see cref="InfoBar.CloseButtonClick"/>
/// so dismissing one tab hides the banner cleanly across all open tabs without reentrancy.
/// </summary>
public sealed partial class UpdateBanner : UserControl, IDisposable
{
    private readonly IUpdateCoordinator _updateCoordinator;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private int _subscribed;
    private int _disposed;

    public UpdateBanner(
        IUpdateCoordinator updateCoordinator,
        ISettingsWindowService settingsWindowService,
        ILocalizationService localization,
        IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(updateCoordinator);
        ArgumentNullException.ThrowIfNull(settingsWindowService);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dispatcher);

        _updateCoordinator = updateCoordinator;
        _settingsWindowService = settingsWindowService;
        _localization = localization;
        _dispatcher = dispatcher;

        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Detach();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Attach();
        ApplyState(_updateCoordinator.CurrentState);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();

    private void Attach()
    {
        if (Interlocked.Exchange(ref _subscribed, 1) != 0)
        {
            return;
        }

        _updateCoordinator.StateChanged += OnUpdateStateChanged;
        _localization.LanguageChanged += OnLanguageChanged;
    }

    private void Detach()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) == 0)
        {
            return;
        }

        _updateCoordinator.StateChanged -= OnUpdateStateChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }

    private void OnUpdateStateChanged(object? sender, UpdateUiState state)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ApplyState(state);
    }

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ApplyState(_updateCoordinator.CurrentState);
            }
        });

    private void ApplyState(UpdateUiState state)
    {
        var shouldOpen = state.IsBannerVisible && state.AvailableRelease is not null;
        if (shouldOpen && state.AvailableRelease is { } release)
        {
            BannerInfoBar.Title = _localization.Format("UpdateBanner_TitleFormat", release.Version.ToString());
            BannerInfoBar.Message = _localization.GetString("UpdateBanner_Message");
        }

        if (BannerInfoBar.IsOpen != shouldOpen)
        {
            BannerInfoBar.IsOpen = shouldOpen;
        }
    }

    private void OnViewUpdateClicked(object sender, RoutedEventArgs e) =>
        _settingsWindowService.ShowAbout(triggerUpdateCheck: false);

    private void OnSkipVersionClicked(object sender, RoutedEventArgs e) =>
        _updateCoordinator.SkipAvailableVersionAsync().Forget();

    private void OnCloseButtonClick(InfoBar sender, object args) =>
        _updateCoordinator.DismissBannerForSession();
}
