using System.Diagnostics;
using ChingSerials.App.Services;
using ChingSerials.Core.Storage;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;

namespace ChingSerials.App.Shell;

public sealed partial class MainWindow
{
    private bool _dragRectsUpdateQueued;
    private bool _emptyDragRectsRetryScheduled;
    private RectInt32[]? _lastDragRectangles;
    private FrameworkElement? _tabListView;
    private bool _tabListViewSearched;
    private bool _dragRegionViewportSubscribed;

    private void ConfigureWindowChrome()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppLogo.png");
        if (!File.Exists(logoPath))
        {
            logoPath = iconPath;
        }

        if (File.Exists(logoPath))
        {
            TitleBarIcon.Source = new BitmapImage(new Uri(logoPath));
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            var titleBar = AppWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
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
        if (workArea.Width > 0 && workArea.Height > 0)
        {
            var initialX = workArea.X + Math.Max(0, (workArea.Width - initialWidth) / 2);
            var initialY = workArea.Y + Math.Max(0, (workArea.Height - initialHeight) / 2);
            AppWindow.MoveAndResize(new RectInt32(initialX, initialY, initialWidth, initialHeight));
        }
        else
        {
            AppWindow.Resize(new SizeInt32(initialWidth, initialHeight));
        }

        UpdatePreferredMinimum(scale, workArea);

        AppWindow.Changed += OnAppWindowChanged;
    }

    private void AttachTabStripLayoutWatchers()
    {
        if (!_dragRegionViewportSubscribed)
        {
            CustomDragRegion.EffectiveViewportChanged += OnDragRegionViewportChanged;
            _dragRegionViewportSubscribed = true;
        }

        if (!_tabListViewSearched && _tabListView is null)
        {
            _tabListViewSearched = true;
            _tabListView = FindDescendantByName(ShellTabView, "TabListView", maxDepth: 5);
            if (_tabListView is not null)
            {
                _tabListView.SizeChanged += OnDragRegionSizeChanged;
            }
            else
            {
                Trace.TraceWarning("[ChingSerials.App] TabView template part 'TabListView' not found within tab strip.");
            }
        }
    }

    private void DetachTabStripLayoutWatchers()
    {
        _dragRectsUpdateQueued = false;
        if (_dragRegionViewportSubscribed)
        {
            CustomDragRegion.EffectiveViewportChanged -= OnDragRegionViewportChanged;
            _dragRegionViewportSubscribed = false;
        }

        if (_tabListView is not null)
        {
            _tabListView.SizeChanged -= OnDragRegionSizeChanged;
            _tabListView = null;
        }
    }

    private void OnDragRegionViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args) =>
        ScheduleDragRectanglesUpdate();

    private void ScheduleDragRectanglesUpdate()
    {
        if (_isClosing || _dragRectsUpdateQueued)
        {
            return;
        }

        _dragRectsUpdateQueued = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, UpdateDragRectangles))
        {
            _dragRectsUpdateQueued = false;
        }
    }

    private void UpdateDragRectangles()
    {
        _dragRectsUpdateQueued = false;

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
        var layoutAdjusted = false;

        var targetFooterMinWidth = rightInsetDips + 48;
        if (Math.Abs(CustomDragRegion.MinWidth - targetFooterMinWidth) > 0.5)
        {
            CustomDragRegion.MinWidth = targetFooterMinWidth;
            layoutAdjusted = true;
        }

        var targetLeftPadding = leftInsetDips + 12;
        if (Math.Abs(TabStripHeaderRegion.Padding.Left - targetLeftPadding) > 0.5)
        {
            TabStripHeaderRegion.Padding = new Thickness(targetLeftPadding, 0, 8, 0);
            layoutAdjusted = true;
        }

        RectInt32? headerRect = TryGetPhysicalRect(TabStripHeaderRegion, scale, out var header) ? header : null;
        RectInt32? footerRect = TryGetPhysicalRect(CustomDragRegion, scale, out var footer) ? footer : null;
        var nextRects = TitleBarDragRegionHelper.ComputeDragRectangles(
            headerRect,
            footerRect,
            AppWindow.ClientSize.Width,
            titleBar.RightInset);

        if (nextRects.Length == 0)
        {
            if (_lastDragRectangles is not null)
            {
                _lastDragRectangles = null;
                titleBar.SetDragRectangles([]);
                if (!_emptyDragRectsRetryScheduled)
                {
                    _emptyDragRectsRetryScheduled = true;
                    layoutAdjusted = true;
                }
            }
        }
        else
        {
            _emptyDragRectsRetryScheduled = false;
            if (!TitleBarDragRegionHelper.AreEqual(_lastDragRectangles, nextRects))
            {
                _lastDragRectangles = nextRects;
                titleBar.SetDragRectangles(nextRects);
            }
        }

        if (layoutAdjusted)
        {
            ScheduleDragRectanglesUpdate();
        }
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string name, int maxDepth)
    {
        if (maxDepth <= 0)
        {
            return null;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe)
            {
                if (string.Equals(fe.Name, name, StringComparison.Ordinal))
                {
                    return fe;
                }

                // Never walk into the tab content host (ReceiveViewport / Waveform / ToolShelf).
                if (string.Equals(fe.Name, "TabContentPresenter", StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (FindDescendantByName(child, name, maxDepth - 1) is { } match)
            {
                return match;
            }
        }

        return null;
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
        if (_applyingSavedBounds)
        {
            return;
        }

        if (args.DidPresenterChange)
        {
            UpdatePreferredMinimumForCurrentDisplay();
        }

        if (args.DidSizeChange || args.DidPresenterChange)
        {
            ScheduleDragRectanglesUpdate();
        }

        if (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange)
        {
            return;
        }

        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            var size = sender.Size;
            var minW = _appliedMinWidth > 0 ? _appliedMinWidth : MinWindowWidthDip;
            var minH = _appliedMinHeight > 0 ? _appliedMinHeight : MinWindowHeightDip;
            if (size.Width >= minW && size.Height >= minH)
            {
                var pos = sender.Position;
                _lastNormalBounds = new WindowBounds(pos.X, pos.Y, size.Width, size.Height, IsMaximized: false);
            }
        }
    }

    private void ApplySavedWindowBounds(WindowBounds? saved)
    {
        // Width/height are physical pixels. Below 720x480 physical is under the DIP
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

    private void UpdatePreferredMinimumForCurrentDisplay()
    {
        if (_isClosing)
        {
            return;
        }

        var movedWork = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        if (movedWork.Width > 0 && movedWork.Height > 0)
        {
            UpdatePreferredMinimum(GetWindowScale(), movedWork);
        }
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

    internal bool TryGetDiagnostics(out string? windowSize, out double? dpiScale)
    {
        windowSize = null;
        dpiScale = null;

        try
        {
            if (_isClosing || DispatcherQueue is not { HasThreadAccess: true })
            {
                return false;
            }

            var clientSize = AppWindow.ClientSize;
            if (clientSize.Width > 0 && clientSize.Height > 0)
            {
                windowSize = $"{clientSize.Width}x{clientSize.Height}";
            }

            var scale = ShellTabView.XamlRoot?.RasterizationScale;
            if (scale is > 0)
            {
                dpiScale = scale;
            }

            return true;
        }
        catch (Exception)
        {
            // Best-effort diagnostics during crash handling; never throw.
            return false;
        }
    }

    private double GetWindowScale() => WindowDpiHelper.GetWindowScale(this);
}
