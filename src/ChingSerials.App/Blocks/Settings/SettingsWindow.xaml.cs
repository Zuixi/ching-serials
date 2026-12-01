using System.Runtime.InteropServices;
using ChingSerials.App.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinRT.Interop;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class SettingsWindow : Window
{
    private const int LogicalWidthDip = 820;
    private const int LogicalHeightDip = 580;

    private readonly IThemeService _themeService;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly SettingsView _contentView;

    public SettingsWindow(
        IThemeService themeService,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        SettingsView contentView)
    {
        _themeService = themeService;
        _localization = localization;
        _dispatcher = dispatcher;
        _contentView = contentView;

        InitializeComponent();
        ContentSlot.Content = _contentView;

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        ConfigureFixedWindowChrome(ownerWindow: null);
        _themeService.AttachSecondaryWindow(this);
        UpdateWindowTitle();

        _localization.LanguageChanged += OnLanguageChanged;
        Closed += OnWindowClosed;
    }

    public void PrepareForShow(Window? ownerWindow)
    {
        ConfigureFixedWindowChrome(ownerWindow);
        _contentView.RefreshState();
    }

    private void ConfigureFixedWindowChrome(Window? ownerWindow)
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;

        var targetWidth = (int)Math.Round(LogicalWidthDip * scale);
        var targetHeight = (int)Math.Round(LogicalHeightDip * scale);

        var displayArea = ownerWindow is not null
            ? DisplayArea.GetFromWindowId(ownerWindow.AppWindow.Id, DisplayAreaFallback.Primary)
            : DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);

        var workArea = displayArea.WorkArea;
        var clampedWidth = Math.Min(targetWidth, Math.Max(640, workArea.Width - 48));
        var clampedHeight = Math.Min(targetHeight, Math.Max(460, workArea.Height - 48));

        AppWindow.Resize(new SizeInt32(clampedWidth, clampedHeight));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.PreferredMinimumWidth = clampedWidth;
            presenter.PreferredMinimumHeight = clampedHeight;
        }

        // Center over the owner workbench window (clamped inside work area) while leaving owner size untouched.
        int x;
        int y;
        if (ownerWindow is not null)
        {
            var ownerPos = ownerWindow.AppWindow.Position;
            var ownerSize = ownerWindow.AppWindow.Size;
            x = ownerPos.X + ((ownerSize.Width - clampedWidth) / 2);
            y = ownerPos.Y + ((ownerSize.Height - clampedHeight) / 2);
        }
        else
        {
            x = workArea.X + ((workArea.Width - clampedWidth) / 2);
            y = workArea.Y + ((workArea.Height - clampedHeight) / 2);
        }

        x = Math.Clamp(x, workArea.X, workArea.X + Math.Max(0, workArea.Width - clampedWidth));
        y = Math.Clamp(y, workArea.Y, workArea.Y + Math.Max(0, workArea.Height - clampedHeight));
        AppWindow.Move(new PointInt32(x, y));
    }

    private void UpdateWindowTitle() =>
        Title = _localization.GetString("Settings_WindowTitle");

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(UpdateWindowTitle);

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        Closed -= OnWindowClosed;
        _localization.LanguageChanged -= OnLanguageChanged;
        _themeService.DetachSecondaryWindow(this);
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
