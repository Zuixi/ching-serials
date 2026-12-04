using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using ScottPlot.Interactivity;
using ScottPlot.Interactivity.UserActions;
using Windows.Foundation;
using Windows.System;
using PlotPixel = ScottPlot.Pixel;
using UiDispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace ChingSerials.App.Blocks.Waveform;

public sealed partial class AsyncWaveformPlotControl
{
    private void OnControlPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        CapturePointer(e.Pointer);

        var point = e.GetCurrentPoint(this);
        var pixel = ToPixel(point.Position);
        var modifiers = e.KeyModifiers;
        var updateKind = point.Properties.PointerUpdateKind;

        if (point.Properties.IsRightButtonPressed)
        {
            ManualYInteractionRequested?.Invoke(this, EventArgs.Empty);
        }

        IUserAction action = updateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => new LeftMouseDown(pixel),
            PointerUpdateKind.MiddleButtonPressed => new MiddleMouseDown(pixel),
            PointerUpdateKind.RightButtonPressed => new RightMouseDown(pixel),
            _ => new Unknown(updateKind.ToString(), "pressed"),
        };

        ForwardInputAction(action, modifiers);
    }

    private void OnControlPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        var pixel = ToPixel(point.Position);
        var modifiers = e.KeyModifiers;
        var updateKind = point.Properties.PointerUpdateKind;

        IUserAction action = updateKind switch
        {
            PointerUpdateKind.LeftButtonReleased => new LeftMouseUp(pixel),
            PointerUpdateKind.MiddleButtonReleased => new MiddleMouseUp(pixel),
            PointerUpdateKind.RightButtonReleased => new RightMouseUp(pixel),
            _ => new Unknown(updateKind.ToString(), "released"),
        };

        ForwardInputAction(action, modifiers);
        ReleasePointerCapture(e.Pointer);
    }

    private void OnControlPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        _lastPointerDip = point.Position;
        _isPointerInside = true;

        UpdateCrosshairVisual(point.Position);

        // Hover updates only the GPU XAML crosshair line + off-thread readout query; ScottPlot's
        // MouseState is intentionally updated only during active button drags to avoid hover repaints.
        var props = point.Properties;
        if (props.IsLeftButtonPressed || props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            ForwardInputAction(new MouseMove(ToPixel(point.Position)), e.KeyModifiers);
        }
    }

    private void OnControlPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        _pendingCrosshairDataX = double.NaN;
        _crosshairQueryTimer?.Stop();
        _worker?.ClearCrosshairQuery();
        HideCrosshairLine();
        CrosshairExited?.Invoke(this, EventArgs.Empty);
    }

    private void OnControlPointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        _worker?.EnqueueCommand(static (_, processor) => processor.ProcessLostFocus(), requestRender: false);

    private void OnControlLostFocus(object sender, RoutedEventArgs e) =>
        _worker?.EnqueueCommand(static (_, processor) => processor.ProcessLostFocus(), requestRender: false);

    private void OnControlPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        ManualYInteractionRequested?.Invoke(this, EventArgs.Empty);

        var point = e.GetCurrentPoint(this);
        var pixel = ToPixel(point.Position);
        var delta = point.Properties.MouseWheelDelta;
        IUserAction action = delta > 0 ? new MouseWheelUp(pixel) : new MouseWheelDown(pixel);
        ForwardInputAction(action, e.KeyModifiers);
    }

    private void OnControlKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space)
        {
            e.Handled = true;
            PauseToggleRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var key = ToScottPlotKey(e.Key);
        _worker?.EnqueueCommand(
            (_, processor) => processor.Process(new KeyDown(key)),
            requestRender: false);
    }

    private void OnControlKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space)
        {
            return;
        }

        var key = ToScottPlotKey(e.Key);
        _worker?.EnqueueCommand(
            (_, processor) => processor.Process(new KeyUp(key)),
            requestRender: false);
    }

    private void ForwardInputAction(IUserAction action, VirtualKeyModifiers modifiers)
    {
        _worker?.EnqueueCommand(
            (_, processor) =>
            {
                UpdateKeyStateFromModifiers(processor.KeyState, modifiers);
                processor.Process(action);
            },
            requestRender: false);
    }

    private void UpdateCrosshairVisual(Point positionDip)
    {
        if (!_latestSnapshot.TryMapDipToDataX(
            positionDip.X,
            positionDip.Y,
            out var dataX,
            out var topDip,
            out var bottomDip))
        {
            if (_crosshairLine.Visibility == Visibility.Visible)
            {
                _pendingCrosshairDataX = double.NaN;
                _crosshairQueryTimer?.Stop();
                _worker?.ClearCrosshairQuery();
                HideCrosshairLine();
                CrosshairExited?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        _crosshairLine.X1 = positionDip.X;
        _crosshairLine.X2 = positionDip.X;
        _crosshairLine.Y1 = topDip;
        _crosshairLine.Y2 = bottomDip;
        if (_crosshairLine.Visibility != Visibility.Visible)
        {
            _crosshairLine.Visibility = Visibility.Visible;
        }

        QueueThrottledCrosshairQuery(dataX);
    }

    private void QueueThrottledCrosshairQuery(double dataX)
    {
        _pendingCrosshairDataX = dataX;

        var now = Stopwatch.GetTimestamp();
        var elapsedMs = (now - _lastCrosshairQueryTick) * 1000.0 / Stopwatch.Frequency;
        if (_lastCrosshairQueryTick == 0 || elapsedMs >= CrosshairQueryThrottleMs)
        {
            _lastCrosshairQueryTick = now;
            _crosshairQueryTimer?.Stop();
            _worker?.RequestCrosshairQuery(dataX);
            return;
        }

        if (_crosshairQueryTimer is null && DispatcherQueue is { } queue)
        {
            _crosshairQueryTimer = queue.CreateTimer();
            _crosshairQueryTimer.Interval = TimeSpan.FromMilliseconds(CrosshairQueryThrottleMs);
            _crosshairQueryTimer.IsRepeating = false;
            _crosshairQueryTimer.Tick += OnCrosshairQueryTimerTick;
        }

        if (_crosshairQueryTimer is { IsRunning: false })
        {
            _crosshairQueryTimer.Start();
        }
    }

    private void OnCrosshairQueryTimerTick(UiDispatcherQueueTimer sender, object args)
    {
        if (_isDisposed || _isSuspended || !_isPointerInside || !double.IsFinite(_pendingCrosshairDataX))
        {
            return;
        }

        _lastCrosshairQueryTick = Stopwatch.GetTimestamp();
        _worker?.RequestCrosshairQuery(_pendingCrosshairDataX);
    }

    private void HideCrosshairLine()
    {
        if (_crosshairLine.Visibility != Visibility.Collapsed)
        {
            _crosshairLine.Visibility = Visibility.Collapsed;
        }
    }

    private PlotPixel ToPixel(Point positionDip)
    {
        var scale = ResolveEffectiveScale();
        return new PlotPixel((float)(positionDip.X * scale), (float)(positionDip.Y * scale));
    }

    private static void UpdateKeyStateFromModifiers(KeyboardState keyState, VirtualKeyModifiers modifiers)
    {
        keyState.Reset();
        if (modifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            keyState.Add(StandardKeys.Control);
        }

        if (modifiers.HasFlag(VirtualKeyModifiers.Shift))
        {
            keyState.Add(StandardKeys.Shift);
        }

        if (modifiers.HasFlag(VirtualKeyModifiers.Menu))
        {
            keyState.Add(StandardKeys.Alt);
        }
    }

    private static Key ToScottPlotKey(VirtualKey key) =>
        key switch
        {
            VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl => StandardKeys.Control,
            VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu => StandardKeys.Alt,
            VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift => StandardKeys.Shift,
            _ => new Key(key.ToString()),
        };
}
