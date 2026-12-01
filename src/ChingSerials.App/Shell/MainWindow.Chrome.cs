using ChingSerials.Core.Storage;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;

namespace ChingSerials.App.Shell;

public sealed partial class MainWindow
{
    private void ConfigureWindowChrome()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
            TitleBarIcon.Source = new BitmapImage(new Uri(iconPath));
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            var titleBar = AppWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }

        AppWindow.Resize(new SizeInt32(DefaultWindowWidth, DefaultWindowHeight));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = MinWindowWidth;
            presenter.PreferredMinimumHeight = MinWindowHeight;
        }

        AppWindow.Changed += OnAppWindowChanged;
    }

    private void ScheduleDragRectanglesUpdate()
    {
        if (_isClosing)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateDragRectangles);
    }

    private void UpdateDragRectangles()
    {
        if (_isClosing
            || !AppWindowTitleBar.IsCustomizationSupported()
            || !ShellTabView.IsLoaded
            || ShellTabView.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var scale = xamlRoot.RasterizationScale;
        if (scale <= 0)
        {
            return;
        }

        var titleBar = AppWindow.TitleBar;
        var rightInsetDips = Math.Ceiling(titleBar.RightInset / scale);
        var leftInsetDips = Math.Ceiling(titleBar.LeftInset / scale);

        var targetFooterMinWidth = rightInsetDips + 48;
        if (Math.Abs(CustomDragRegion.MinWidth - targetFooterMinWidth) > 0.5)
        {
            CustomDragRegion.MinWidth = targetFooterMinWidth;
        }

        var targetLeftPadding = leftInsetDips + 12;
        if (Math.Abs(TabStripHeaderRegion.Padding.Left - targetLeftPadding) > 0.5)
        {
            TabStripHeaderRegion.Padding = new Thickness(targetLeftPadding, 0, 8, 0);
        }

        var rects = new List<RectInt32>(2);
        var clientWidth = AppWindow.ClientSize.Width;

        if (TryGetPhysicalRect(TabStripHeaderRegion, scale, out var headerRect))
        {
            rects.Add(headerRect);
        }

        if (TryGetPhysicalRect(CustomDragRegion, scale, out var footerRect))
        {
            var maxRight = Math.Max(footerRect.X, clientWidth - titleBar.RightInset);
            var clampedWidth = Math.Min(footerRect.Width, maxRight - footerRect.X);
            if (clampedWidth > 0 && footerRect.Height > 0)
            {
                rects.Add(new RectInt32(footerRect.X, footerRect.Y, clampedWidth, footerRect.Height));
            }
        }

        if (rects.Count > 0)
        {
            titleBar.SetDragRectangles([.. rects]);
        }
    }

    private static bool TryGetPhysicalRect(FrameworkElement element, double scale, out RectInt32 rect)
    {
        rect = default;
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0 || element.XamlRoot is null)
        {
            return false;
        }

        var transform = element.TransformToVisual(null);
        var origin = transform.TransformPoint(new Point(0, 0));
        var x = Math.Max(0, (int)Math.Round(origin.X * scale));
        var y = Math.Max(0, (int)Math.Round(origin.Y * scale));
        var width = (int)Math.Round(element.ActualWidth * scale);
        var height = (int)Math.Round(element.ActualHeight * scale);
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        rect = new RectInt32(x, y, width, height);
        return true;
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange)
        {
            return;
        }

        if (args.DidSizeChange || args.DidPresenterChange)
        {
            ScheduleDragRectanglesUpdate();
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
}
