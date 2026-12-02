using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ChingSerials.App.Controls;

public enum ScrollFollowState
{
    Following,
    Anchored,
    Frozen,
}

/// <summary>
/// Intent-driven sticky-bottom scrolling for log-style viewers.
/// </summary>
/// <remarks>
/// Follow state is derived from user intent, never from geometry alone: while following, the only
/// way the vertical offset can decrease is a user scrolling upward (content growth leaves the offset
/// untouched and programmatic pins only move it down). Layout-induced offset changes — ring buffer
/// eviction, window resize, font zoom — shrink <c>ScrollableHeight</c> first, so they are filtered
/// out instead of being mistaken for a scroll gesture. Re-pinning after virtualized extent updates
/// (for example <c>ItemsRepeater</c> realizing tail rows or bottom-inset changes) is driven by the
/// scroll content's <see cref="FrameworkElement.SizeChanged"/> event rather than blind dispatcher
/// retries, ensuring XAML layout has actually updated <c>ScrollableHeight</c> before pinning again.
/// </remarks>
public sealed class AutoScrollController
{
    private const double OffsetEpsilon = 0.5;
    private const double MinStickyThreshold = 24.0;
    private const int MaxSizeChangedFollowups = 6;

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly ScrollViewer _viewer;
    private readonly FrameworkElement? _content;
    private readonly PointerEventHandler _pointerWheelHandler;

    private double _lastScrollableHeight;
    private double _lastVerticalOffset;
    private double? _pendingPinTarget;
    private int _remainingSizeFollowups;
    private bool _pinQueued;
    private bool _attached;
    private double _stickyThreshold = MinStickyThreshold;

    public AutoScrollController(ScrollViewer viewer)
    {
        _viewer = viewer;
        _dispatcherQueue = viewer.DispatcherQueue;
        _content = viewer.Content as FrameworkElement;
        _pointerWheelHandler = OnPointerWheelChanged;
        Attach();
    }

    public event EventHandler? StateChanged;

    public ScrollFollowState State { get; private set; } = ScrollFollowState.Following;

    public bool IsFollowing => State == ScrollFollowState.Following;

    /// <summary>Distance from the bottom that still counts as "the user returned to the latest frame".</summary>
    public double StickyThreshold
    {
        get => _stickyThreshold;
        set => _stickyThreshold = Math.Max(MinStickyThreshold, value);
    }

    /// <summary>Called after frames were appended; pins to the bottom only while following.</summary>
    public void NotifyContentAppended()
    {
        if (State == ScrollFollowState.Following)
        {
            _remainingSizeFollowups = MaxSizeChangedFollowups;
            QueuePin();
        }
    }

    /// <summary>Explicit Pause toggle: freezing never stops capture, it only stops the viewport.</summary>
    public void SetFrozen(bool frozen)
    {
        if (frozen)
        {
            _pendingPinTarget = null;
            _remainingSizeFollowups = 0;
            if (State != ScrollFollowState.Frozen)
            {
                SetState(ScrollFollowState.Frozen);
            }

            return;
        }

        _remainingSizeFollowups = MaxSizeChangedFollowups;
        SetState(ScrollFollowState.Following);
        QueuePin();
    }

    /// <summary>Jump-to-bottom pill: resumes following and pins immediately.</summary>
    public void RequestPin()
    {
        _remainingSizeFollowups = MaxSizeChangedFollowups;
        SetState(ScrollFollowState.Following);
        QueuePin();
    }

    public void Attach()
    {
        if (_attached)
        {
            return;
        }

        _attached = true;
        _lastVerticalOffset = _viewer.VerticalOffset;
        _lastScrollableHeight = _viewer.ScrollableHeight;
        _viewer.ViewChanged += OnViewChanged;
        _viewer.DirectManipulationStarted += OnDirectManipulationStarted;
        _viewer.AddHandler(UIElement.PointerWheelChangedEvent, _pointerWheelHandler, handledEventsToo: true);
        if (_content is not null)
        {
            _content.SizeChanged += OnContentSizeChanged;
        }
    }

    public void Detach()
    {
        if (!_attached)
        {
            return;
        }

        _attached = false;
        _pendingPinTarget = null;
        _remainingSizeFollowups = 0;
        _viewer.ViewChanged -= OnViewChanged;
        _viewer.DirectManipulationStarted -= OnDirectManipulationStarted;
        _viewer.RemoveHandler(UIElement.PointerWheelChangedEvent, _pointerWheelHandler);
        if (_content is not null)
        {
            _content.SizeChanged -= OnContentSizeChanged;
        }
    }

    private void SetState(ScrollFollowState next)
    {
        if (State == next)
        {
            return;
        }

        State = next;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDirectManipulationStarted(object? sender, object e)
    {
        // Any active user pan/touch/scrollbar manipulation immediately cancels programmatic suppression.
        _pendingPinTarget = null;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // Clear pending pin suppression before the resulting ViewChanged fires so a skipped
        // programmatic ViewChanged can never swallow a subsequent wheel scroll-up.
        _pendingPinTarget = null;
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (State != ScrollFollowState.Following || _remainingSizeFollowups <= 0)
        {
            return;
        }

        if (Math.Abs(_viewer.ScrollableHeight - _viewer.VerticalOffset) > OffsetEpsilon)
        {
            _remainingSizeFollowups--;
            QueuePin();
        }
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        var offset = _viewer.VerticalOffset;
        var scrollableHeight = _viewer.ScrollableHeight;
        var offsetDecreased = offset < _lastVerticalOffset - OffsetEpsilon;
        var viewportShrank = scrollableHeight < _lastScrollableHeight - OffsetEpsilon;

        _lastVerticalOffset = offset;
        _lastScrollableHeight = scrollableHeight;

        if (_pendingPinTarget is { } pendingTarget)
        {
            // If the user scrolled significantly upward (e.g. via keyboard PageUp) after WinUI
            // skipped/coalesced the programmatic ViewChanged, do not swallow their upward intent.
            var movedAwayFromPin = offsetDecreased
                && !viewportShrank
                && offset < pendingTarget - _stickyThreshold;

            if (!movedAwayFromPin)
            {
                if (!e.IsIntermediate)
                {
                    _pendingPinTarget = null;
                }

                return;
            }

            _pendingPinTarget = null;
        }

        switch (State)
        {
            case ScrollFollowState.Following:
                if (offsetDecreased && !viewportShrank)
                {
                    _remainingSizeFollowups = 0;
                    SetState(ScrollFollowState.Anchored);
                }

                break;

            case ScrollFollowState.Anchored:
                if (scrollableHeight - offset <= _stickyThreshold)
                {
                    _remainingSizeFollowups = MaxSizeChangedFollowups;
                    SetState(ScrollFollowState.Following);
                    QueuePin();
                }

                break;

            case ScrollFollowState.Frozen:
                break;
        }
    }

    private void QueuePin()
    {
        if (_pinQueued)
        {
            return;
        }

        _pinQueued = true;

        // Low-priority pass lets WinUI finish layout naturally instead of forcing UpdateLayout() at 30 Hz.
        if (!_dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, PinToBottom))
        {
            _pinQueued = false;
        }
    }

    private void PinToBottom()
    {
        _pinQueued = false;
        if (State != ScrollFollowState.Following)
        {
            _pendingPinTarget = null;
            _remainingSizeFollowups = 0;
            return;
        }

        var target = _viewer.ScrollableHeight;
        if (Math.Abs(target - _viewer.VerticalOffset) > OffsetEpsilon)
        {
            if (_viewer.ChangeView(null, target, null, disableAnimation: true))
            {
                _pendingPinTarget = target;
                _lastVerticalOffset = target;
                _lastScrollableHeight = target;
            }
        }
        else
        {
            _pendingPinTarget = null;
            _lastVerticalOffset = _viewer.VerticalOffset;
            _lastScrollableHeight = target;
        }
    }
}
