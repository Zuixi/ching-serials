using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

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
/// eviction, window resize, font zoom — always shrink <c>ScrollableHeight</c> first, so they are
/// filtered out instead of being mistaken for a scroll gesture. This removes the race where a batch
/// append made the viewport look "scrolled up" and silently disabled auto-follow.
/// </remarks>
public sealed class AutoScrollController
{
    private const double OffsetEpsilon = 0.5;
    private const double MinStickyThreshold = 24.0;

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly ScrollViewer _viewer;

    private double _lastScrollableHeight;
    private double _lastVerticalOffset;
    private bool _pinQueued;
    private double _stickyThreshold = MinStickyThreshold;
    private bool _suppressNextViewChanged;

    public AutoScrollController(ScrollViewer viewer)
    {
        _viewer = viewer;
        _dispatcherQueue = viewer.DispatcherQueue;
        _lastVerticalOffset = viewer.VerticalOffset;
        _lastScrollableHeight = viewer.ScrollableHeight;
        _viewer.ViewChanged += OnViewChanged;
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
            QueuePin();
        }
    }

    /// <summary>Explicit Pause toggle: freezing never stops capture, it only stops the viewport.</summary>
    public void SetFrozen(bool frozen)
    {
        if (frozen)
        {
            if (State != ScrollFollowState.Frozen)
            {
                SetState(ScrollFollowState.Frozen);
            }

            return;
        }

        SetState(ScrollFollowState.Following);
        QueuePin();
    }

    /// <summary>Jump-to-bottom pill: resumes following and pins immediately.</summary>
    public void RequestPin()
    {
        SetState(ScrollFollowState.Following);
        QueuePin();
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

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        var offset = _viewer.VerticalOffset;
        var scrollableHeight = _viewer.ScrollableHeight;
        var offsetDecreased = offset < _lastVerticalOffset - OffsetEpsilon;
        var viewportShrank = scrollableHeight < _lastScrollableHeight - OffsetEpsilon;

        _lastVerticalOffset = offset;
        _lastScrollableHeight = scrollableHeight;

        if (_suppressNextViewChanged)
        {
            _suppressNextViewChanged = false;
            return;
        }

        switch (State)
        {
            case ScrollFollowState.Following:
                if (offsetDecreased && !viewportShrank)
                {
                    SetState(ScrollFollowState.Anchored);
                }

                break;

            case ScrollFollowState.Anchored:
                if (scrollableHeight - offset <= _stickyThreshold)
                {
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
            return;
        }

        var target = _viewer.ScrollableHeight;
        _suppressNextViewChanged = Math.Abs(target - _viewer.VerticalOffset) > OffsetEpsilon;
        _viewer.ChangeView(null, target, null, disableAnimation: true);

        _lastVerticalOffset = target;
        _lastScrollableHeight = target;
    }
}
