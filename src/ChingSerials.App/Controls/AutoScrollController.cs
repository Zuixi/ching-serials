using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;

namespace ChingSerials.App.Controls;

/// <summary>
/// Intent-driven sticky-bottom scrolling for log-style viewers backed by WinUI 3 <see cref="ScrollView"/>.
/// </summary>
/// <remarks>
/// Wraps <see cref="AutoScrollStateMachine"/> around <see cref="ScrollView"/>'s native signals:
/// <see cref="ScrollView.StateChanged"/>, <see cref="IScrollController.IsScrollingWithMouseChanged"/>
/// on <see cref="ScrollPresenter.VerticalScrollController"/>, <see cref="ScrollView.ScrollCompleted"/>
/// correlation IDs, and <see cref="ScrollView.ExtentChanged"/>, while coalescing
/// <see cref="ScrollView.ScrollTo(double, double, ScrollingScrollOptions)"/> calls onto a low-priority
/// dispatcher pass.
/// </remarks>
public sealed class AutoScrollController
{
    private static readonly ScrollingScrollOptions _instantScrollOptions =
        new(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore);

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly ScrollView _scrollView;
    private readonly AutoScrollStateMachine _state = new();
    private readonly PointerEventHandler _pointerWheelHandler;
    private readonly KeyEventHandler _keyDownHandler;

    private IScrollController? _observedVerticalController;
    private long _scrollPresenterCallbackToken;
    private bool _pinQueued;
    private DispatcherQueuePriority _queuedPinPriority = DispatcherQueuePriority.Low;
    private bool _attached;

    public AutoScrollController(ScrollView scrollView)
    {
        ArgumentNullException.ThrowIfNull(scrollView);

        _scrollView = scrollView;
        _dispatcherQueue = scrollView.DispatcherQueue;
        _pointerWheelHandler = OnPointerWheelChanged;
        _keyDownHandler = OnKeyDown;
        _state.StateChanged += OnStateChanged;
        Attach();
    }

    public event EventHandler? StateChanged;

    public ScrollFollowState State => _state.State;

    public bool IsFollowing => _state.IsFollowing;

    /// <summary>Distance from the bottom that still counts as "the user returned to the latest frame".</summary>
    public double StickyThreshold
    {
        get => _state.StickyThreshold;
        set => _state.StickyThreshold = value;
    }

    /// <summary>Called after frames were appended; pins to the bottom only while following.</summary>
    public void NotifyContentAppended(bool layoutShiftExpected = false)
    {
        if (_state.OnContentAppended(layoutShiftExpected))
        {
            QueuePin();
        }
    }

    /// <summary>Explicit Pause toggle: freezing never stops capture, it only stops the viewport.</summary>
    public void SetFrozen(bool frozen)
    {
        if (_state.SetFrozen(frozen))
        {
            QueuePin(DispatcherQueuePriority.Normal);
        }
    }

    /// <summary>Jump-to-bottom pill: resumes following and pins immediately.</summary>
    public void RequestPin(bool layoutShiftExpected = true)
    {
        if (_state.RequestPin(layoutShiftExpected))
        {
            QueuePin(DispatcherQueuePriority.Normal);
        }
    }

    /// <summary>Explicitly anchors the viewport (e.g. when navigating to a search match).</summary>
    public void Anchor() => _state.Anchor();

    public void Attach()
    {
        if (_attached)
        {
            return;
        }

        _attached = true;
        SyncVerticalScrollController();
        _state.SyncViewport(
            _scrollView.VerticalOffset,
            _scrollView.ScrollableHeight,
            MapInteractionState(_scrollView.State),
            _observedVerticalController?.IsScrollingWithMouse ?? false);

        _scrollPresenterCallbackToken = _scrollView.RegisterPropertyChangedCallback(
            ScrollView.ScrollPresenterProperty,
            OnScrollPresenterPropertyChanged);
        _scrollView.Loaded += OnScrollViewLoaded;
        _scrollView.StateChanged += OnInteractionStateChanged;
        _scrollView.ViewChanged += OnViewChanged;
        _scrollView.ExtentChanged += OnExtentChanged;
        _scrollView.ScrollCompleted += OnScrollCompleted;
        _scrollView.SizeChanged += OnViewportSizeChanged;
        _scrollView.AddHandler(UIElement.PointerWheelChangedEvent, _pointerWheelHandler, handledEventsToo: true);
        _scrollView.AddHandler(UIElement.KeyDownEvent, _keyDownHandler, handledEventsToo: true);
    }

    public void Detach()
    {
        if (!_attached)
        {
            return;
        }

        _attached = false;
        if (_scrollPresenterCallbackToken != 0)
        {
            _scrollView.UnregisterPropertyChangedCallback(ScrollView.ScrollPresenterProperty, _scrollPresenterCallbackToken);
            _scrollPresenterCallbackToken = 0;
        }

        DetachVerticalScrollController();
        _state.ResetOnDetach();
        _scrollView.Loaded -= OnScrollViewLoaded;
        _scrollView.StateChanged -= OnInteractionStateChanged;
        _scrollView.ViewChanged -= OnViewChanged;
        _scrollView.ExtentChanged -= OnExtentChanged;
        _scrollView.ScrollCompleted -= OnScrollCompleted;
        _scrollView.SizeChanged -= OnViewportSizeChanged;
        _scrollView.RemoveHandler(UIElement.PointerWheelChangedEvent, _pointerWheelHandler);
        _scrollView.RemoveHandler(UIElement.KeyDownEvent, _keyDownHandler);
    }

    private void OnScrollViewLoaded(object sender, RoutedEventArgs e)
    {
        if (_attached)
        {
            SyncVerticalScrollController();
        }
    }

    private void OnScrollPresenterPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_attached)
        {
            SyncVerticalScrollController();
        }
    }

    private void SyncVerticalScrollController()
    {
        var controller = _scrollView.ScrollPresenter?.VerticalScrollController;
        if (ReferenceEquals(controller, _observedVerticalController))
        {
            return;
        }

        DetachVerticalScrollController();
        _observedVerticalController = controller;
        if (controller is not null)
        {
            controller.IsScrollingWithMouseChanged += OnIsScrollingWithMouseChanged;
            if (_state.OnScrollingWithMouseChanged(
                controller.IsScrollingWithMouse,
                _scrollView.VerticalOffset,
                _scrollView.ScrollableHeight))
            {
                QueuePin();
            }
        }
    }

    private void DetachVerticalScrollController()
    {
        if (_observedVerticalController is not null)
        {
            _observedVerticalController.IsScrollingWithMouseChanged -= OnIsScrollingWithMouseChanged;
            _observedVerticalController = null;
        }
    }

    private void OnIsScrollingWithMouseChanged(IScrollController sender, object args)
    {
        if (_state.OnScrollingWithMouseChanged(
            sender.IsScrollingWithMouse,
            _scrollView.VerticalOffset,
            _scrollView.ScrollableHeight))
        {
            QueuePin();
        }
    }

    private void OnStateChanged(object? sender, EventArgs e) => StateChanged?.Invoke(this, EventArgs.Empty);

    private void OnInteractionStateChanged(ScrollView sender, object args)
    {
        if (_state.OnInteractionStateChanged(
            MapInteractionState(sender.State),
            sender.VerticalOffset,
            sender.ScrollableHeight))
        {
            QueuePin();
        }
    }

    private void OnViewChanged(ScrollView sender, object args)
    {
        if (_observedVerticalController is null)
        {
            SyncVerticalScrollController();
        }

        if (_state.OnViewChanged(sender.VerticalOffset, sender.ScrollableHeight))
        {
            QueuePin(_state.HasForcePinPending ? DispatcherQueuePriority.Normal : DispatcherQueuePriority.Low);
        }
    }

    private void OnExtentChanged(ScrollView sender, object args)
    {
        if (_state.OnExtentChanged(sender.VerticalOffset, sender.ScrollableHeight))
        {
            QueuePin(_state.HasForcePinPending ? DispatcherQueuePriority.Normal : DispatcherQueuePriority.Low);
        }
    }

    private void OnScrollCompleted(ScrollView sender, ScrollingScrollCompletedEventArgs args)
    {
        if (_state.OnScrollCompleted(args.CorrelationId, sender.VerticalOffset, sender.ScrollableHeight))
        {
            QueuePin();
        }
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_state.OnViewportSizeChanged(_scrollView.VerticalOffset, _scrollView.ScrollableHeight))
        {
            QueuePin();
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (IsCtrlDown())
        {
            return;
        }

        var properties = e.GetCurrentPoint(_scrollView).Properties;
        if (properties.IsHorizontalMouseWheel)
        {
            return;
        }

        var delta = properties.MouseWheelDelta;
        if (_state.OnPointerWheel(delta, _scrollView.VerticalOffset, _scrollView.ScrollableHeight))
        {
            QueuePin();
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Up or VirtualKey.PageUp or VirtualKey.Home)
        {
            _state.OnScrollUpKeyPressed();
        }
        else if (e.Key == VirtualKey.End
            && _state.OnScrollToBottomKeyPressed(_scrollView.VerticalOffset, _scrollView.ScrollableHeight))
        {
            QueuePin();
        }
    }

    private void QueuePin(DispatcherQueuePriority priority = DispatcherQueuePriority.Low)
    {
        if (!_attached)
        {
            return;
        }

        if (_pinQueued && priority <= _queuedPinPriority)
        {
            return;
        }

        var previousQueued = _pinQueued;
        var previousPriority = _queuedPinPriority;
        _pinQueued = true;
        _queuedPinPriority = priority;

        // Low-priority pass lets WinUI finish layout naturally during 30 Hz streaming without forcing
        // UpdateLayout(); explicit user pins (JumpToBottom / Resume) run at Normal priority so heavy
        // 33 ms batch timer ticks cannot starve them.
        if (!_dispatcherQueue.TryEnqueue(priority, PinToBottom))
        {
            _pinQueued = previousQueued;
            _queuedPinPriority = previousPriority;
        }
    }

    private void PinToBottom()
    {
        if (!_pinQueued)
        {
            return;
        }

        _pinQueued = false;
        _queuedPinPriority = DispatcherQueuePriority.Low;
        if (!_attached)
        {
            return;
        }

        if (!_state.PreparePin(
            _scrollView.VerticalOffset,
            _scrollView.ScrollableHeight,
            out var target,
            out var scheduleSettlementCheck))
        {
            if (scheduleSettlementCheck)
            {
                QueuePin(DispatcherQueuePriority.Low);
            }

            return;
        }

        var correlationId = -1;
        _state.BeginPinScrollCall();
        try
        {
            correlationId = _scrollView.ScrollTo(_scrollView.HorizontalOffset, target, _instantScrollOptions);
        }
        finally
        {
            if (_state.EndPinScrollCall(correlationId, _scrollView.VerticalOffset, _scrollView.ScrollableHeight))
            {
                QueuePin();
            }
        }

        if (correlationId < 0 && _state.TryConsumePinRetry())
        {
            QueuePin();
        }
    }

    private static ViewportInteractionState MapInteractionState(ScrollingInteractionState state) =>
        state switch
        {
            ScrollingInteractionState.Interaction => ViewportInteractionState.Interaction,
            ScrollingInteractionState.Inertia => ViewportInteractionState.Inertia,
            ScrollingInteractionState.Animation => ViewportInteractionState.Animation,
            _ => ViewportInteractionState.Idle,
        };

    private static bool IsCtrlDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
}
