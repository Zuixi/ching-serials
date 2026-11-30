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
    private readonly IAutoReplyRuleStore _autoReplyRuleStore;
    private readonly ISendHistoryStore _sendHistoryStore;

    private bool _postActivationStarted;
    private WindowBounds? _lastNormalBounds;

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
        IQuickCommandStore quickCommandStore,
        IAutoReplyRuleStore autoReplyRuleStore,
        ISendHistoryStore sendHistoryStore)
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
        _autoReplyRuleStore = autoReplyRuleStore;
        _sendHistoryStore = sendHistoryStore;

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
        AppWindow.Changed -= OnAppWindowChanged;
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
                ShowTxFrames = display.ShowTxFrames,
                ParseAnsiColors = display.ParseAnsiColors,
                EnterSends = _workspace.EnterSends,
                AutoReconnect = _workspace.Session.AutoReconnectEnabled,
                IsToolShelfOpen = Host.ViewModel.IsToolShelfOpen,
                ActiveToolPanelId = Host.ViewModel.ActiveToolPanelId,
                MainWindowBounds = CaptureWindowBounds() ?? _settingsStore.Current.MainWindowBounds,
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
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var initialWidth = Math.Min(DefaultWindowWidth, Math.Max(MinWindowWidth, workArea.Width - 80));
        var initialHeight = Math.Min(DefaultWindowHeight, Math.Max(MinWindowHeight, workArea.Height - 80));
        AppWindow.Resize(new SizeInt32(initialWidth, initialHeight));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = MinWindowWidth;
            presenter.PreferredMinimumHeight = MinWindowHeight;
        }

        AppWindow.Changed += OnAppWindowChanged;
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange)
        {
            return;
        }

        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            var size = sender.Size;
            if (size.Width >= MinWindowWidth && size.Height >= MinWindowHeight)
            {
                var pos = sender.Position;
                _lastNormalBounds = new WindowBounds(pos.X, pos.Y, size.Width, size.Height, IsMaximized: false);
            }
        }
    }

    private void ApplySavedWindowBounds(WindowBounds? saved)
    {
        if (saved is null || saved.Width < MinWindowWidth || saved.Height < MinWindowHeight)
        {
            return;
        }

        var targetRect = new RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
        var displayArea = DisplayArea.GetFromRect(targetRect, DisplayAreaFallback.Nearest);
        var work = displayArea.WorkArea;
        if (work.Width <= 0 || work.Height <= 0)
        {
            return;
        }

        var width = Math.Clamp(saved.Width, Math.Min(MinWindowWidth, work.Width), work.Width);
        var height = Math.Clamp(saved.Height, Math.Min(MinWindowHeight, work.Height), work.Height);
        var x = Math.Clamp(saved.X, work.X, work.X + Math.Max(0, work.Width - width));
        var y = Math.Clamp(saved.Y, work.Y, work.Y + Math.Max(0, work.Height - height));

        _lastNormalBounds = new WindowBounds(x, y, width, height, IsMaximized: false);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));

        if (saved.IsMaximized && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Maximize();
        }
    }

    private WindowBounds? CaptureWindowBounds()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Maximized)
            {
                return _lastNormalBounds is not null
                    ? _lastNormalBounds with { IsMaximized = true }
                    : new WindowBounds(0, 0, DefaultWindowWidth, DefaultWindowHeight, IsMaximized: true);
            }

            if (presenter.State == OverlappedPresenterState.Minimized)
            {
                return _lastNormalBounds;
            }
        }

        var size = AppWindow.Size;
        if (size.Width >= MinWindowWidth && size.Height >= MinWindowHeight)
        {
            var pos = AppWindow.Position;
            return new WindowBounds(pos.X, pos.Y, size.Width, size.Height, IsMaximized: false);
        }

        return _lastNormalBounds;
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
                _quickCommandStore.LoadAsync(),
                _autoReplyRuleStore.LoadAsync(),
                _sendHistoryStore.LoadAsync());

            var settings = _settingsStore.Current;
            _workspace.Session.Frames.SetCapacity(Math.Max(500, settings.MaxBufferedFrames));
            _dispatcher.Enqueue(() =>
            {
                ApplySavedWindowBounds(settings.MainWindowBounds);
                _localization.SetLanguage(settings.Language);
                _themeService.ApplyTheme(settings.Theme);
                Title = _localization.GetString("App_DisplayName");

                _workspace.EnterSends = settings.EnterSends;
                _workspace.UpdateDisplayOptions(d => d with
                {
                    FontSize = settings.ViewportFontSize,
                    ShowTimestamps = settings.ShowTimestamps,
                    ShowTxFrames = settings.ShowTxFrames,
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
