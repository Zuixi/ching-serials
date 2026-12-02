using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ChingSerials.App.Controls;

/// <summary>
/// A <see cref="ContentSizer"/> subclass that clamps fast pointer drags cleanly to the target's
/// <c>MinWidth</c>/<c>MaxWidth</c> bounds instead of dropping out-of-range deltas before reaching
/// the edge, and exposes <see cref="ResizeCompleted"/> and <see cref="ResetRequested"/> hooks.
/// </summary>
public sealed partial class ClampingContentSizer : ContentSizer
{
    private const double SizeEpsilon = 0.01;

    private double _dragStartSize;
    private bool _isPointerManipulating;
    private bool _didResizeDuringGesture;

    public ClampingContentSizer()
    {
        ManipulationStarted += OnSizerManipulationStarted;
        ManipulationCompleted += OnSizerManipulationCompleted;
        DoubleTapped += OnSizerDoubleTapped;
        Unloaded += OnSizerUnloaded;
    }

    public event EventHandler? ResizeCompleted;

    public event EventHandler? ResetRequested;

    protected override void OnDragStarting()
    {
        if (TargetControl is null)
        {
            return;
        }

        _dragStartSize = Orientation == Orientation.Vertical
            ? TargetControl.ActualWidth
            : TargetControl.ActualHeight;
    }

    protected override bool OnDragHorizontal(double horizontalChange)
    {
        if (TargetControl is null)
        {
            return false;
        }

        var delta = IsDragInverted ? -horizontalChange : horizontalChange;
        var min = double.IsFinite(TargetControl.MinWidth) ? Math.Max(0, TargetControl.MinWidth) : 0;
        var max = double.IsFinite(TargetControl.MaxWidth) ? Math.Max(min, TargetControl.MaxWidth) : double.MaxValue;
        var clamped = Math.Clamp(_dragStartSize + delta, min, max);
        var current = double.IsFinite(TargetControl.Width) ? TargetControl.Width : TargetControl.ActualWidth;

        if (Math.Abs(clamped - current) < SizeEpsilon)
        {
            return false;
        }

        TargetControl.Width = clamped;
        NotifyResizeStepApplied();
        return true;
    }

    protected override bool OnDragVertical(double verticalChange)
    {
        if (TargetControl is null)
        {
            return false;
        }

        var delta = IsDragInverted ? -verticalChange : verticalChange;
        var min = double.IsFinite(TargetControl.MinHeight) ? Math.Max(0, TargetControl.MinHeight) : 0;
        var max = double.IsFinite(TargetControl.MaxHeight) ? Math.Max(min, TargetControl.MaxHeight) : double.MaxValue;
        var clamped = Math.Clamp(_dragStartSize + delta, min, max);
        var current = double.IsFinite(TargetControl.Height) ? TargetControl.Height : TargetControl.ActualHeight;

        if (Math.Abs(clamped - current) < SizeEpsilon)
        {
            return false;
        }

        TargetControl.Height = clamped;
        NotifyResizeStepApplied();
        return true;
    }

    private void NotifyResizeStepApplied()
    {
        if (_isPointerManipulating)
        {
            _didResizeDuringGesture = true;
        }
        else
        {
            // Keyboard resize invokes OnDragStarting + OnDragHorizontal without ManipulationCompleted.
            ResizeCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnSizerManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
    {
        _isPointerManipulating = true;
        _didResizeDuringGesture = false;
    }

    private void OnSizerManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        _isPointerManipulating = false;
        if (_didResizeDuringGesture)
        {
            _didResizeDuringGesture = false;
            ResizeCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnSizerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        ResetRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnSizerUnloaded(object sender, RoutedEventArgs e)
    {
        _isPointerManipulating = false;
        _didResizeDuringGesture = false;
    }
}
