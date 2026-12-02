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
    private const int DefaultWindowWidthDip = 1240;
    private const int DefaultWindowHeightDip = 820;
    private const int MinWindowWidthDip = 720;
    private const int MinWindowHeightDip = 480;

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
    private bool _applyingSavedBounds;
    private int _appliedMinWidth = -1;
    private int _appliedMinHeight = -1;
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
            await Host.ViewModel.CancelPendingShelfPersistenceAsync();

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
                ToolShelfWidth = Host.ViewModel.ToolShelfWidth,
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

        var scale = GetWindowScale();
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scaledMinWidth = ScaleMinimum(MinWindowWidthDip, scale, workArea.Width);
        var scaledMinHeight = ScaleMinimum(MinWindowHeightDip, scale, workArea.Height);
        var targetWidth = (int)Math.Round(DefaultWindowWidthDip * scale);
        var targetHeight = (int)Math.Round(DefaultWindowHeightDip * scale);
        var margin = (int)Math.Round(64 * scale);

        var initialWidth = Math.Min(targetWidth, Math.Max(scaledMinWidth, workArea.Width - margin));
        var initialHeight = Math.Min(targetHeight, Math.Max(scaledMinHeight, workArea.Height - margin));
        AppWindow.Resize(new SizeInt32(initialWidth, initialHeight));
        UpdatePreferredMinimum(scale, workArea);

        AppWindow.Changed += OnAppWindowChanged;
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange)
        {
            return;
        }

        if (_applyingSavedBounds)
        {
            return;
        }

        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
        {
            var movedWork = DisplayArea.GetFromWindowId(sender.Id, DisplayAreaFallback.Primary).WorkArea;
            if (movedWork.Width > 0 && movedWork.Height > 0)
            {
                UpdatePreferredMinimum(GetWindowScale(), movedWork);
            }
        }

        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            var size = sender.Size;
            var work = DisplayArea.GetFromWindowId(sender.Id, DisplayAreaFallback.Primary).WorkArea;
            var scale = GetWindowScale();
            if (size.Width >= ScaleMinimum(MinWindowWidthDip, scale, work.Width)
                && size.Height >= ScaleMinimum(MinWindowHeightDip, scale, work.Height))
            {
                var pos = sender.Position;
                _lastNormalBounds = new WindowBounds(pos.X, pos.Y, size.Width, size.Height, IsMaximized: false);
            }
        }
    }

    private void ApplySavedWindowBounds(WindowBounds? saved)
    {
        // Width/height are physical pixels. Below 720×480 physical is under the DIP
        // minimum at every scale >= 100%, so keep rejecting that as corrupt.
        if (saved is null || saved.Width < MinWindowWidthDip || saved.Height < MinWindowHeightDip)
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

        var scale = WindowDpiHelper.GetDisplayScale(work);
        var placed = FitToWorkArea(saved.X, saved.Y, saved.Width, saved.Height, scale, work);

        _applyingSavedBounds = true;
        try
        {
            // Lower the startup minimum only as far as the target display requires,
            // and never above the current size, so the move is neither rejected nor
            // grown on the monitor we are leaving.
            PreparePreferredMinimum(
                ScaleMinimum(MinWindowWidthDip, scale, work.Width),
                ScaleMinimum(MinWindowHeightDip, scale, work.Height));
            AppWindow.MoveAndResize(placed);
            placed = EnforceMinimumAfterMove();

            if (saved.IsMaximized && AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Maximize();
            }
        }
        finally
        {
            _applyingSavedBounds = false;
        }

        _lastNormalBounds = new WindowBounds(placed.X, placed.Y, placed.Width, placed.Height, IsMaximized: false);
    }

    private WindowBounds? CaptureWindowBounds()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Maximized)
            {
                if (_lastNormalBounds is not null)
                {
                    return _lastNormalBounds with { IsMaximized = true };
                }

                var scale = GetWindowScale();
                return new WindowBounds(
                    0,
                    0,
                    (int)Math.Round(DefaultWindowWidthDip * scale),
                    (int)Math.Round(DefaultWindowHeightDip * scale),
                    IsMaximized: true);
            }

            if (presenter.State == OverlappedPresenterState.Minimized)
            {
                return _lastNormalBounds;
            }
        }

        var size = AppWindow.Size;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var windowScale = GetWindowScale();
        if (size.Width >= ScaleMinimum(MinWindowWidthDip, windowScale, work.Width)
            && size.Height >= ScaleMinimum(MinWindowHeightDip, windowScale, work.Height))
        {
            var pos = AppWindow.Position;
            return new WindowBounds(pos.X, pos.Y, size.Width, size.Height, IsMaximized: false);
        }

        return _lastNormalBounds;
    }

    private static int ScaleMinimum(int dip, double scale, int workAreaExtent)
    {
        var scaled = (int)Math.Round(dip * scale);
        return workAreaExtent > 0 ? Math.Min(scaled, workAreaExtent) : scaled;
    }

    private static RectInt32 FitToWorkArea(int x, int y, int width, int height, double scale, RectInt32 work)
    {
        var fittedWidth = Math.Clamp(width, ScaleMinimum(MinWindowWidthDip, scale, work.Width), work.Width);
        var fittedHeight = Math.Clamp(height, ScaleMinimum(MinWindowHeightDip, scale, work.Height), work.Height);
        var fittedX = Math.Clamp(x, work.X, work.X + Math.Max(0, work.Width - fittedWidth));
        var fittedY = Math.Clamp(y, work.Y, work.Y + Math.Max(0, work.Height - fittedHeight));
        return new RectInt32(fittedX, fittedY, fittedWidth, fittedHeight);
    }

    private void PreparePreferredMinimum(int minWidth, int minHeight)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        var size = AppWindow.Size;
        UpdatePreferredMinimum(
            presenter,
            Math.Min(minWidth, Math.Max(1, size.Width)),
            Math.Min(minHeight, Math.Max(1, size.Height)));
    }

    private RectInt32 EnforceMinimumAfterMove()
    {
        var size = AppWindow.Size;
        var pos = AppWindow.Position;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        if (work.Width <= 0 || work.Height <= 0)
        {
            return new RectInt32(pos.X, pos.Y, size.Width, size.Height);
        }

        // Post-move window DPI wins when it disagrees with the target monitor query.
        var fitted = FitToWorkArea(pos.X, pos.Y, size.Width, size.Height, GetWindowScale(), work);
        if (fitted.X != pos.X || fitted.Y != pos.Y || fitted.Width != size.Width || fitted.Height != size.Height)
        {
            AppWindow.MoveAndResize(fitted);
        }

        UpdatePreferredMinimum(GetWindowScale(), work);
        return fitted;
    }

    private void UpdatePreferredMinimum(double scale, RectInt32 workArea)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        UpdatePreferredMinimum(
            presenter,
            ScaleMinimum(MinWindowWidthDip, scale, workArea.Width),
            ScaleMinimum(MinWindowHeightDip, scale, workArea.Height));
    }

    private void UpdatePreferredMinimum(OverlappedPresenter presenter, int minWidth, int minHeight)
    {
        if (minWidth == _appliedMinWidth && minHeight == _appliedMinHeight)
        {
            return;
        }

        presenter.PreferredMinimumWidth = minWidth;
        presenter.PreferredMinimumHeight = minHeight;
        _appliedMinWidth = minWidth;
        _appliedMinHeight = minHeight;
    }

    private double GetWindowScale() => WindowDpiHelper.GetWindowScale(this);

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
