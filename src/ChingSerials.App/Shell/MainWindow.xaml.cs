using System.Diagnostics;
using ChingSerials.App.Services;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Storage;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ChingSerials.App.Shell;

public sealed partial class MainWindow : Window
{
    private const int DefaultWindowWidth = 1476;
    private const int DefaultWindowHeight = 1000;
    private const int MinWindowWidth = 720;
    private const int MinWindowHeight = 480;

    private readonly IUiDispatcher _dispatcher;
    private readonly ILocalizationService _localization;
    private readonly IThemeService _themeService;
    private readonly IDialogService _dialogService;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly ISessionWorkspace _workspace;
    private readonly IPortDiscoveryService _discovery;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IDeviceProfileStore _profileStore;
    private readonly IQuickCommandStore _quickCommandStore;

    private bool _postActivationStarted;

    public MainWindow(
        IUiDispatcher dispatcher,
        ILocalizationService localization,
        IThemeService themeService,
        IDialogService dialogService,
        ISettingsWindowService settingsWindowService,
        ISessionWorkspace workspace,
        IPortDiscoveryService discovery,
        IAppSettingsStore settingsStore,
        IDeviceProfileStore profileStore,
        IQuickCommandStore quickCommandStore)
    {
        _dispatcher = dispatcher;
        _localization = localization;
        _themeService = themeService;
        _dialogService = dialogService;
        _settingsWindowService = settingsWindowService;
        _workspace = workspace;
        _discovery = discovery;
        _settingsStore = settingsStore;
        _profileStore = profileStore;
        _quickCommandStore = quickCommandStore;

        InitializeComponent();

        _dispatcher.Initialize(DispatcherQueue);
        _dialogService.AttachWindow(this);
        _themeService.AttachWindow(this);
        _settingsWindowService.AttachOwnerWindow(this);

        ConfigureWindowChrome();

        Title = _localization.GetString("App_DisplayName");
        _localization.LanguageChanged += OnLanguageChanged;
        Activated += OnWindowActivated;
    }

    public async Task ShutdownGracefullyAsync()
    {
        _localization.LanguageChanged -= OnLanguageChanged;
        Activated -= OnWindowActivated;
        _settingsWindowService.CloseIfOpen();

        try
        {
            await _workspace.StopLoopbackFloodAsync();
            await _workspace.PeriodicSender.StopAsync();
            await _workspace.Recorder.StopAsync();
            await _workspace.PersistActiveProfileAsync();

            var display = _workspace.DisplayOptions;
            var updatedSettings = _settingsStore.Current with
            {
                Language = _localization.CurrentLanguage,
                Theme = _themeService.CurrentTheme,
                ViewportFontSize = display.FontSize,
                ShowTimestamps = display.ShowTimestamps,
                ParseAnsiColors = display.ParseAnsiColors,
                EnterSends = _workspace.EnterSends,
                AutoReconnect = _workspace.Session.AutoReconnectEnabled,
                IsToolShelfOpen = Host.ViewModel.IsToolShelfOpen,
                ActiveToolPanelId = Host.ViewModel.ActiveToolPanelId,
            };
            await _settingsStore.SaveAsync(updatedSettings);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed saving workspace state during shutdown: {ex.Message}");
        }

        try
        {
            await _workspace.DisconnectAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed disconnecting session during shutdown: {ex.Message}");
        }

        try
        {
            _discovery.StopWatching();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed stopping port discovery during shutdown: {ex.Message}");
        }
    }

    private void ConfigureWindowChrome()
    {
        AppWindow.Resize(new SizeInt32(DefaultWindowWidth, DefaultWindowHeight));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = MinWindowWidth;
            presenter.PreferredMinimumHeight = MinWindowHeight;
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_postActivationStarted)
        {
            return;
        }

        _postActivationStarted = true;
        // Post-activation async initialization so the window paints first (< 600 ms budget).
        _ = InitializeWorkspaceAsync();
    }

    private async Task InitializeWorkspaceAsync()
    {
        try
        {
            await Task.WhenAll(
                _settingsStore.LoadAsync(),
                _profileStore.LoadAsync(),
                _quickCommandStore.LoadAsync());

            var settings = _settingsStore.Current;
            _dispatcher.Enqueue(() =>
            {
                _localization.SetLanguage(settings.Language);
                _themeService.ApplyTheme(settings.Theme);
                Title = _localization.GetString("App_DisplayName");

                _workspace.EnterSends = settings.EnterSends;
                _workspace.UpdateDisplayOptions(d => d with
                {
                    FontSize = settings.ViewportFontSize,
                    ShowTimestamps = settings.ShowTimestamps,
                    ParseAnsiColors = settings.ParseAnsiColors,
                });

                Host.InitializeAfterSettingsLoaded(settings);
            });

            _discovery.StartWatching();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.App] Post-activation initialization failed: {ex}");
        }
    }

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() => Title = _localization.GetString("App_DisplayName"));
}
