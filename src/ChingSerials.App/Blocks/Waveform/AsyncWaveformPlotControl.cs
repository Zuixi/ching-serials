using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using ScottPlot.Interactivity;
using Windows.Foundation;
using PlotPixel = ScottPlot.Pixel;
using ScottPlotModel = ScottPlot.Plot;
using UiColor = Windows.UI.Color;
using UiDispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using UiDispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using UiImage = Microsoft.UI.Xaml.Controls.Image;
using UiLine = Microsoft.UI.Xaml.Shapes.Line;

namespace ChingSerials.App.Blocks.Waveform;

/// <summary>
/// WinUI 3 waveform canvas backed by <see cref="WaveformRenderWorker"/> and a reused
/// <see cref="WriteableBitmap"/>, plus a GPU-composited XAML crosshair overlay. All Skia
/// rasterization and crosshair lookups run off the UI thread with single-flight coalescing so
/// splitter drags, tab reorders, and pointer sweeps stay at 60 FPS under dense serial telemetry.
/// </summary>
public sealed partial class AsyncWaveformPlotControl : UserControl, IDisposable
{
    private const int WindowResizeThrottleMs = 66;
    private const int InteractiveResizeFallbackMs = 2000;
    private const int CrosshairQueryThrottleMs = 25;

    private readonly UiImage _plotImage;
    private readonly UiLine _crosshairLine;
    private readonly SolidColorBrush _crosshairBrush;

    private WaveformRenderWorker? _worker;
    private WriteableBitmap? _bitmap;
    private UiDispatcherQueueTimer? _resizeTimer;
    private UiDispatcherQueueTimer? _interactiveResizeFallbackTimer;
    private UiDispatcherQueueTimer? _crosshairQueryTimer;
    private PlotFrameSnapshot _latestSnapshot = PlotFrameSnapshot.Empty;
    private XamlRoot? _subscribedXamlRoot;
    private Point _lastPointerDip;
    private double _pendingCrosshairDataX = double.NaN;
    private long _lastResizeDispatchTick;
    private long _lastCrosshairQueryTick;
    private bool _isPointerInside;
    private bool _isInteractiveResizeActive;
    private bool _isSuspended;
    private bool _isDisposed;
    private int _presentQueued;
    private int _crosshairPresentQueued;
    private float _displayScale = 1.0f;

    public AsyncWaveformPlotControl()
    {
        IsTabStop = true;

        _plotImage = new UiImage
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
            IsHitTestVisible = false,
        };

        _crosshairBrush = new SolidColorBrush(UiColor.FromArgb(255, 90, 90, 90));
        _crosshairLine = new UiLine
        {
            Stroke = _crosshairBrush,
            StrokeThickness = 1,
            StrokeDashArray = [4, 3],
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };

        var crosshairCanvas = new Canvas
        {
            IsHitTestVisible = false,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
        };
        crosshairCanvas.Children.Add(_crosshairLine);

        var root = new Grid
        {
            Background = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
        };
        root.Children.Add(_plotImage);
        root.Children.Add(crosshairCanvas);
        Content = root;

        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        SizeChanged += OnControlSizeChanged;
        ActualThemeChanged += OnControlThemeChanged;
        PointerPressed += OnControlPointerPressed;
        PointerReleased += OnControlPointerReleased;
        PointerMoved += OnControlPointerMoved;
        PointerExited += OnControlPointerExited;
        PointerCaptureLost += OnControlPointerCaptureLost;
        PointerWheelChanged += OnControlPointerWheelChanged;
        KeyDown += OnControlKeyDown;
        KeyUp += OnControlKeyUp;
        LostFocus += OnControlLostFocus;

        UpdateCrosshairBrush();
    }

    public float DisplayScale => _displayScale;

    internal PlotFrameSnapshot LatestSnapshot => _latestSnapshot;

    internal event EventHandler<PlotFrameSnapshot>? FramePresented;

    internal event EventHandler<CrosshairReadoutSnapshot>? CrosshairReadoutReady;

    internal event EventHandler? CrosshairExited;

    internal event EventHandler<Point>? ContextMenuRequested;

    internal event EventHandler? ManualYInteractionRequested;

    internal event EventHandler? PauseToggleRequested;

    internal event EventHandler<Exception>? RenderWorkerFaulted;

    /// <summary>
    /// Defers <see cref="WriteableBitmap"/> reallocation while an external splitter drag is active,
    /// letting GPU <see cref="Stretch.Fill"/> scale smoothly at 60 FPS and snapping pixel-sharp on
    /// release.
    /// </summary>
    public void SetInteractiveResizeActive(bool active)
    {
        if (_isDisposed)
        {
            return;
        }

        if (active)
        {
            _isInteractiveResizeActive = true;
            _resizeTimer?.Stop();
            RestartInteractiveResizeFallbackTimer();
            return;
        }

        if (_isInteractiveResizeActive)
        {
            _isInteractiveResizeActive = false;
            _interactiveResizeFallbackTimer?.Stop();
            ApplyViewportSizeNow();
        }
    }

    internal void InitializeWorker(
        Func<ScottPlotModel, bool>? onDataTick,
        Func<ScottPlotModel, float, PlotFrameSnapshot> buildSnapshot,
        Func<double, CrosshairReadoutSnapshot>? onCrosshairQuery = null)
    {
        if (_isDisposed)
        {
            return;
        }

        if (_worker is not null)
        {
            ResumeRendering();
            return;
        }

        _worker = new WaveformRenderWorker(
            onDataTick,
            buildSnapshot,
            onFrameReady: SchedulePresent,
            onShowContextMenu: HandleContextMenuFromWorker,
            onCrosshairQuery: onCrosshairQuery,
            onCrosshairReadoutReady: ScheduleCrosshairPresent,
            onWorkerFaulted: HandleWorkerFaultedFromWorker);

        _isSuspended = false;
        ApplyViewportSizeNow();
    }

    internal void EnqueuePlotCommand(Action<ScottPlotModel, UserInputProcessor> action, bool requestRender = true) =>
        _worker?.EnqueueCommand(action, requestRender);

    internal void RequestDataTick() => _worker?.RequestDataTick();

    internal void RequestRender() => _worker?.RequestRender();

    internal void SuspendRendering()
    {
        _isSuspended = true;
        _isPointerInside = false;
        _isInteractiveResizeActive = false;
        _pendingCrosshairDataX = double.NaN;
        _resizeTimer?.Stop();
        _interactiveResizeFallbackTimer?.Stop();
        _crosshairQueryTimer?.Stop();
        HideCrosshairLine();
        _worker?.SetSuspended(true);
    }

    internal void ResumeRendering()
    {
        if (_isDisposed)
        {
            return;
        }

        _isSuspended = false;
        _worker?.SetSuspended(false);
        ApplyViewportSizeNow();
    }

    internal Task SavePngAsync(string filePath, int width, int height, CancellationToken ct = default)
    {
        if (_worker is null)
        {
            return Task.FromCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(canceled: true));
        }

        return _worker.SavePngAsync(filePath, width, height, ct);
    }

    public void Dispose() => Shutdown();

    internal void Shutdown()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _isSuspended = true;
        _isInteractiveResizeActive = false;

        DisposeTimer(ref _resizeTimer, OnResizeTimerTick);
        DisposeTimer(ref _interactiveResizeFallbackTimer, OnInteractiveResizeFallbackTick);
        DisposeTimer(ref _crosshairQueryTimer, OnCrosshairQueryTimerTick);

        UnsubscribeXamlRoot();
        HideCrosshairLine();

        var worker = _worker;
        _worker = null;
        worker?.Dispose();

        _plotImage.Source = null;
        _bitmap = null;
        _latestSnapshot = PlotFrameSnapshot.Empty;
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        SubscribeXamlRoot();
        UpdateCrosshairBrush();
        ApplyViewportSizeNow();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        _resizeTimer?.Stop();
        _interactiveResizeFallbackTimer?.Stop();
        _crosshairQueryTimer?.Stop();
        _isInteractiveResizeActive = false;
        UnsubscribeXamlRoot();
        _isPointerInside = false;
        _pendingCrosshairDataX = double.NaN;
        HideCrosshairLine();
    }

    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isDisposed || _isSuspended)
        {
            return;
        }

        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            ApplyViewportSizeNow();
            return;
        }

        if (_isInteractiveResizeActive)
        {
            RestartInteractiveResizeFallbackTimer();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsedMs = (now - _lastResizeDispatchTick) * 1000.0 / Stopwatch.Frequency;
        if (_lastResizeDispatchTick == 0 || elapsedMs >= WindowResizeThrottleMs)
        {
            ApplyViewportSizeNow();
            return;
        }

        ScheduleTrailingResize();
    }

    private void OnControlThemeChanged(FrameworkElement sender, object args) =>
        UpdateCrosshairBrush();

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        ApplyViewportSizeNow();

    private void SubscribeXamlRoot()
    {
        var current = XamlRoot;
        if (ReferenceEquals(_subscribedXamlRoot, current))
        {
            return;
        }

        UnsubscribeXamlRoot();
        if (current is not null)
        {
            current.Changed += OnXamlRootChanged;
            _subscribedXamlRoot = current;
        }
    }

    private void UnsubscribeXamlRoot()
    {
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= OnXamlRootChanged;
            _subscribedXamlRoot = null;
        }
    }

    private void UpdateCrosshairBrush()
    {
        _crosshairBrush.Color = ActualTheme == ElementTheme.Dark
            ? UiColor.FromArgb(255, 200, 200, 200)
            : UiColor.FromArgb(255, 90, 90, 90);
    }

    private void ScheduleTrailingResize()
    {
        if (_resizeTimer is null && DispatcherQueue is { } queue)
        {
            _resizeTimer = queue.CreateTimer();
            _resizeTimer.Interval = TimeSpan.FromMilliseconds(WindowResizeThrottleMs);
            _resizeTimer.IsRepeating = false;
            _resizeTimer.Tick += OnResizeTimerTick;
        }

        if (_resizeTimer is { IsRunning: false })
        {
            _resizeTimer.Start();
        }
    }

    private void RestartInteractiveResizeFallbackTimer()
    {
        if (_interactiveResizeFallbackTimer is null && DispatcherQueue is { } queue)
        {
            _interactiveResizeFallbackTimer = queue.CreateTimer();
            _interactiveResizeFallbackTimer.Interval = TimeSpan.FromMilliseconds(InteractiveResizeFallbackMs);
            _interactiveResizeFallbackTimer.IsRepeating = false;
            _interactiveResizeFallbackTimer.Tick += OnInteractiveResizeFallbackTick;
        }

        if (_interactiveResizeFallbackTimer is not null)
        {
            _interactiveResizeFallbackTimer.Stop();
            _interactiveResizeFallbackTimer.Start();
        }
    }

    private void OnResizeTimerTick(UiDispatcherQueueTimer sender, object args)
    {
        if (_isDisposed || _isSuspended || _isInteractiveResizeActive)
        {
            return;
        }

        ApplyViewportSizeNow();
    }

    private void OnInteractiveResizeFallbackTick(UiDispatcherQueueTimer sender, object args)
    {
        if (_isDisposed || _isSuspended || !_isInteractiveResizeActive)
        {
            return;
        }

        _isInteractiveResizeActive = false;
        ApplyViewportSizeNow();
    }

    private void ApplyViewportSizeNow()
    {
        _resizeTimer?.Stop();
        _lastResizeDispatchTick = Stopwatch.GetTimestamp();

        var scale = XamlRoot?.RasterizationScale is > 0 and var s ? (float)s : 1.0f;
        _displayScale = scale;

        var pixelWidth = (int)Math.Round(ActualWidth * scale);
        var pixelHeight = (int)Math.Round(ActualHeight * scale);
        _worker?.SetViewportSize(pixelWidth, pixelHeight, scale);
    }

    private void SchedulePresent()
    {
        if (_isDisposed || _isSuspended)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _presentQueued, 1, 0) != 0)
        {
            return;
        }

        var queue = DispatcherQueue;
        if (queue is null || !queue.TryEnqueue(UiDispatcherQueuePriority.Normal, PresentReadyFrameOnUiThread))
        {
            Volatile.Write(ref _presentQueued, 0);
        }
    }

    private void PresentReadyFrameOnUiThread()
    {
        Interlocked.Exchange(ref _presentQueued, 0);

        var worker = _worker;
        if (_isDisposed || _isSuspended || worker is null)
        {
            return;
        }

        if (!worker.TryTakeReadyFrame(
            out var buffer,
            out var width,
            out var height,
            out var byteLength,
            out var snapshot)
            || buffer is null)
        {
            return;
        }

        try
        {
            if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
            {
                _bitmap = new WriteableBitmap(width, height);
                _plotImage.Source = _bitmap;
            }

            using (var stream = _bitmap.PixelBuffer.AsStream())
            {
                stream.Write(buffer, 0, byteLength);
            }

            _bitmap.Invalidate();
            _latestSnapshot = snapshot;
        }
        finally
        {
            worker.ReturnBuffer(buffer);
        }

        FramePresented?.Invoke(this, snapshot);

        if (_isPointerInside)
        {
            UpdateCrosshairVisual(_lastPointerDip);
        }
    }

    private void ScheduleCrosshairPresent()
    {
        if (_isDisposed || _isSuspended)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _crosshairPresentQueued, 1, 0) != 0)
        {
            return;
        }

        var queue = DispatcherQueue;
        if (queue is null || !queue.TryEnqueue(UiDispatcherQueuePriority.Normal, PresentCrosshairReadoutOnUiThread))
        {
            Volatile.Write(ref _crosshairPresentQueued, 0);
        }
    }

    private void PresentCrosshairReadoutOnUiThread()
    {
        Interlocked.Exchange(ref _crosshairPresentQueued, 0);

        var worker = _worker;
        if (_isDisposed || _isSuspended || !_isPointerInside || worker is null)
        {
            return;
        }

        if (worker.TryTakeCrosshairReadout(out var readout) && readout is not null)
        {
            CrosshairReadoutReady?.Invoke(this, readout);
        }
    }

    private void HandleContextMenuFromWorker(PlotPixel position)
    {
        var queue = DispatcherQueue;
        if (_isDisposed || _isSuspended || queue is null)
        {
            return;
        }

        queue.TryEnqueue(UiDispatcherQueuePriority.Normal, () =>
        {
            if (_isDisposed || _isSuspended || !IsLoaded)
            {
                return;
            }

            var scale = ResolveEffectiveScale();
            ContextMenuRequested?.Invoke(this, new Point(position.X / scale, position.Y / scale));
        });
    }

    private void HandleWorkerFaultedFromWorker(Exception exception)
    {
        var queue = DispatcherQueue;
        if (_isDisposed || queue is null)
        {
            return;
        }

        queue.TryEnqueue(UiDispatcherQueuePriority.Normal, () =>
        {
            if (_isDisposed)
            {
                return;
            }

            RenderWorkerFaulted?.Invoke(this, exception);
        });
    }

    private float ResolveEffectiveScale()
    {
        if (_latestSnapshot.DisplayScale > 0)
        {
            return _latestSnapshot.DisplayScale;
        }

        if (_worker?.CurrentDisplayScale is > 0 and var workerScale)
        {
            return workerScale;
        }

        return _displayScale > 0 ? _displayScale : 1.0f;
    }

    private static void DisposeTimer(
        ref UiDispatcherQueueTimer? timer,
        TypedEventHandler<UiDispatcherQueueTimer, object> handler)
    {
        if (timer is null)
        {
            return;
        }

        timer.Stop();
        timer.Tick -= handler;
        timer = null;
    }
}
