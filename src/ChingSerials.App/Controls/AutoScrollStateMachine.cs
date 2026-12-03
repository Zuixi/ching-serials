namespace ChingSerials.App.Controls;

public enum ScrollFollowState
{
    Following,
    Anchored,
    Frozen,
}

/// <summary>
/// UI-free mirror of WinUI 3 <c>ScrollingInteractionState</c> so the state machine can be unit-tested
/// without a Windows App SDK runtime.
/// </summary>
public enum ViewportInteractionState
{
    Idle,
    Interaction,
    Inertia,
    Animation,
}

/// <summary>
/// UI-free, deterministic state machine backing <c>AutoScrollController</c> over WinUI 3 <c>ScrollView</c>.
/// </summary>
/// <remarks>
/// <para>
/// Ground-truth intent comes directly from <c>ScrollView</c>'s native signals:
/// <list type="bullet">
///   <item>
///     <description>
///       <see cref="ViewportInteractionState"/> (<c>ScrollView.State</c>) for touch/touchpad
///       interaction, inertia, and animations, plus <c>IScrollController.IsScrollingWithMouse</c>
///       for mouse-driven vertical scrollbar thumb/track/button gestures.
///     </description>
///   </item>
///   <item>
///     <description>
///       Programmatic <c>ScrollView.ScrollTo</c> calls are bracketed with
///       <see cref="BeginPinScrollCall"/> / <see cref="EndPinScrollCall"/> so even synchronous
///       <c>StateChanged</c> or <c>ScrollCompleted</c> callbacks fired inside <c>ScrollTo</c> are
///       correlated accurately without leaking correlation IDs.
///     </description>
///   </item>
///   <item>
///     <description>
///       While <see cref="ScrollFollowState.Anchored"/>, only a <em>downward</em> gesture reaching
///       the bottom re-engages <see cref="ScrollFollowState.Following"/> once the gesture settles
///       (a small upward scroll of less than <see cref="StickyThreshold"/> never snaps back down).
///     </description>
///   </item>
/// </list>
/// </para>
/// </remarks>
public sealed class AutoScrollStateMachine
{
    public const double OffsetEpsilon = 0.5;
    public const double MinStickyThreshold = 24.0;
    public const int MaxExtentFollowups = 12;

    private readonly HashSet<int> _inFlightPinCorrelationIds = [];
    private readonly HashSet<int> _completedDuringPinDispatch = [];

    private double _stickyThreshold = MinStickyThreshold;
    private double _lastObservedOffset;
    private double _lastObservedScrollableHeight;
    private double _gestureStartOffset;
    private double _gestureMaxOffset;
    private int _remainingExtentFollowups;
    private bool _isDispatchingPinScroll;
    private bool _isScrollingWithMouse;
    private bool _isLayoutMutationInFlight;
    private bool _touchedBottomDuringGesture;
    private bool _gestureMovedDownward;
    private bool _forcePinPending;

    public event EventHandler? StateChanged;

    public ScrollFollowState State { get; private set; } = ScrollFollowState.Following;

    public ViewportInteractionState InteractionState { get; private set; } = ViewportInteractionState.Idle;

    public bool IsScrollingWithMouse => _isScrollingWithMouse;

    public bool IsFollowing => State == ScrollFollowState.Following;

    public bool HasInFlightPin => _isDispatchingPinScroll || _inFlightPinCorrelationIds.Count > 0;

    /// <summary>True while the user is directly holding the scrollbar thumb or panning with touch/touchpad.</summary>
    public bool IsDirectUserInputActive =>
        _isScrollingWithMouse || InteractionState == ViewportInteractionState.Interaction;

    /// <summary>
    /// True while the user is directly manipulating the viewport (mouse scrollbar, touch, touchpad)
    /// or while an external non-pin scroll animation/inertia (wheel smooth scroll, scrollbar click) is running.
    /// </summary>
    public bool IsExternalScrollActive =>
        _isScrollingWithMouse
        || InteractionState is ViewportInteractionState.Interaction or ViewportInteractionState.Inertia
        || (InteractionState == ViewportInteractionState.Animation && !HasInFlightPin);

    /// <summary>Distance from the bottom that still counts as "the user returned to the latest frame".</summary>
    public double StickyThreshold
    {
        get => _stickyThreshold;
        set => _stickyThreshold = Math.Max(MinStickyThreshold, value);
    }

    public void SyncViewport(
        double verticalOffset,
        double scrollableHeight,
        ViewportInteractionState interactionState,
        bool isScrollingWithMouse = false)
    {
        _lastObservedOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;
        InteractionState = interactionState;
        _isScrollingWithMouse = isScrollingWithMouse;
        ClearTransientFlags();
    }

    public void ResetOnDetach()
    {
        InteractionState = ViewportInteractionState.Idle;
        _isScrollingWithMouse = false;
        ClearTransientFlags();
    }

    public bool OnContentAppended(bool layoutShiftExpected)
    {
        if (State != ScrollFollowState.Following || IsExternalScrollActive)
        {
            return false;
        }

        if (layoutShiftExpected)
        {
            _isLayoutMutationInFlight = true;
        }

        _remainingExtentFollowups = MaxExtentFollowups;
        return true;
    }

    public bool SetFrozen(bool frozen)
    {
        if (frozen)
        {
            ClearTransientFlags();
            _remainingExtentFollowups = 0;
            SetState(ScrollFollowState.Frozen);
            return false;
        }

        if (State == ScrollFollowState.Frozen)
        {
            ResetGestureTracking(_lastObservedOffset);
            _forcePinPending = true;
            _remainingExtentFollowups = MaxExtentFollowups;
            SetState(ScrollFollowState.Following);
            return !IsDirectUserInputActive;
        }

        if (State == ScrollFollowState.Following)
        {
            _remainingExtentFollowups = MaxExtentFollowups;
            return !IsExternalScrollActive;
        }

        // Already unfrozen and anchored (e.g. tab re-loaded): preserve anchored reading position.
        return false;
    }

    public bool RequestPin()
    {
        ResetGestureTracking(_lastObservedOffset);
        _isLayoutMutationInFlight = false;
        _inFlightPinCorrelationIds.Clear();
        _forcePinPending = true;
        _remainingExtentFollowups = MaxExtentFollowups;
        SetState(ScrollFollowState.Following);
        return !IsDirectUserInputActive;
    }

    public void Anchor()
    {
        if (State != ScrollFollowState.Following)
        {
            return;
        }

        _inFlightPinCorrelationIds.Clear();
        _isLayoutMutationInFlight = false;
        ResetGestureTracking(_lastObservedOffset);
        _forcePinPending = false;
        _remainingExtentFollowups = 0;
        SetState(ScrollFollowState.Anchored);
    }

    /// <summary>
    /// Handles vertical, non-Ctrl mouse wheel input (<paramref name="verticalDelta"/> &gt; 0 scrolls up).
    /// </summary>
    public bool OnPointerWheel(int verticalDelta, double verticalOffset, double scrollableHeight)
    {
        if (verticalDelta == 0)
        {
            return false;
        }

        _isLayoutMutationInFlight = false;

        if (verticalDelta > 0)
        {
            ResetGestureTracking(verticalOffset);
            _inFlightPinCorrelationIds.Clear();
            _forcePinPending = false;
            if (State == ScrollFollowState.Following && scrollableHeight > OffsetEpsilon)
            {
                _remainingExtentFollowups = 0;
                SetState(ScrollFollowState.Anchored);
            }

            return false;
        }

        // Downward wheel while already clamped at/near the bottom: ScrollView will not emit
        // ViewChanged or StateChanged if offset cannot move further, so re-engage follow directly.
        if (State == ScrollFollowState.Anchored && scrollableHeight - verticalOffset <= _stickyThreshold)
        {
            ResetGestureTracking(verticalOffset);
            _forcePinPending = true;
            _remainingExtentFollowups = MaxExtentFollowups;
            SetState(ScrollFollowState.Following);
            return !IsDirectUserInputActive;
        }

        return false;
    }

    /// <summary>
    /// Clears layout-mutation suppression on scroll-up keys without eagerly anchoring, so caret
    /// motion inside a selectable <c>TextBlock</c> that does not scroll the viewport stays Following.
    /// </summary>
    public void OnScrollUpKeyPressed()
    {
        _isLayoutMutationInFlight = false;
        ResetGestureTracking(_lastObservedOffset);
        _forcePinPending = false;
    }

    public bool OnScrollToBottomKeyPressed(double verticalOffset, double scrollableHeight)
    {
        if (State != ScrollFollowState.Anchored)
        {
            return false;
        }

        if (scrollableHeight - verticalOffset <= _stickyThreshold)
        {
            ResetGestureTracking(verticalOffset);
            _forcePinPending = true;
            _remainingExtentFollowups = MaxExtentFollowups;
            SetState(ScrollFollowState.Following);
            return !IsDirectUserInputActive;
        }

        return false;
    }

    /// <summary>
    /// Tracks <c>IScrollController.IsScrollingWithMouse</c> on <c>ScrollPresenter.VerticalScrollController</c>,
    /// which stays true for the duration of a mouse scrollbar thumb/track/button drag even when
    /// <c>ScrollView.State</c> remains <see cref="ViewportInteractionState.Idle"/>.
    /// </summary>
    public bool OnScrollingWithMouseChanged(bool isScrollingWithMouse, double verticalOffset, double scrollableHeight)
    {
        if (_isScrollingWithMouse == isScrollingWithMouse)
        {
            return false;
        }

        _isScrollingWithMouse = isScrollingWithMouse;
        _lastObservedOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;

        if (isScrollingWithMouse)
        {
            _inFlightPinCorrelationIds.Clear();
            _isLayoutMutationInFlight = false;
            _forcePinPending = false;
            ResetGestureTracking(verticalOffset);
            return false;
        }

        if (InteractionState == ViewportInteractionState.Idle)
        {
            return EvaluateGestureSettled(verticalOffset, scrollableHeight);
        }

        return false;
    }

    public bool OnInteractionStateChanged(ViewportInteractionState nextState, double verticalOffset, double scrollableHeight)
    {
        var previousInteraction = InteractionState;
        InteractionState = nextState;
        _lastObservedOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;

        if (nextState == ViewportInteractionState.Interaction)
        {
            // Direct user manipulation supersedes any programmatic pin or layout-shift window.
            _inFlightPinCorrelationIds.Clear();
            _isLayoutMutationInFlight = false;
            _forcePinPending = false;
            ResetGestureTracking(verticalOffset);
            return false;
        }

        if (nextState == ViewportInteractionState.Animation && !HasInFlightPin)
        {
            // External animation (wheel smooth scroll, scrollbar track/arrow click, BringIntoView).
            _isLayoutMutationInFlight = false;
            if (previousInteraction == ViewportInteractionState.Idle && !_isScrollingWithMouse)
            {
                ResetGestureTracking(verticalOffset);
            }

            return false;
        }

        if (nextState == ViewportInteractionState.Idle && !_isScrollingWithMouse)
        {
            return EvaluateGestureSettled(verticalOffset, scrollableHeight);
        }

        return false;
    }

    public bool OnScrollCompleted(int correlationId, double verticalOffset, double scrollableHeight)
    {
        _lastObservedOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;

        if (_isDispatchingPinScroll)
        {
            // ScrollView.ScrollTo completed synchronously before returning correlationId.
            _completedDuringPinDispatch.Add(correlationId);
            if (scrollableHeight - verticalOffset <= OffsetEpsilon)
            {
                _isLayoutMutationInFlight = false;
            }

            return false;
        }

        if (_inFlightPinCorrelationIds.Remove(correlationId))
        {
            if (_inFlightPinCorrelationIds.Count == 0)
            {
                if (scrollableHeight - verticalOffset <= OffsetEpsilon)
                {
                    _isLayoutMutationInFlight = false;
                    return false;
                }

                if (State == ScrollFollowState.Following && !IsExternalScrollActive)
                {
                    return true;
                }
            }

            return false;
        }

        // A non-pin scroll operation (wheel smooth scroll, scrollbar click, keyboard) completed.
        if (InteractionState == ViewportInteractionState.Idle && !_isScrollingWithMouse)
        {
            return EvaluateGestureSettled(verticalOffset, scrollableHeight);
        }

        return false;
    }

    public bool OnExtentChanged(double verticalOffset, double scrollableHeight)
    {
        if (State != ScrollFollowState.Following || IsExternalScrollActive || _remainingExtentFollowups <= 0)
        {
            return false;
        }

        if (scrollableHeight - verticalOffset > OffsetEpsilon)
        {
            _remainingExtentFollowups--;
            return true;
        }

        return false;
    }

    public bool OnViewportSizeChanged(double verticalOffset, double scrollableHeight)
    {
        if (State != ScrollFollowState.Following || IsExternalScrollActive)
        {
            return false;
        }

        if (scrollableHeight - verticalOffset > OffsetEpsilon)
        {
            _remainingExtentFollowups = MaxExtentFollowups;
            return true;
        }

        return false;
    }

    public bool OnViewChanged(double verticalOffset, double scrollableHeight)
    {
        var previousOffset = _lastObservedOffset;
        var previousScrollableHeight = _lastObservedScrollableHeight;
        var offsetDecreased = verticalOffset < previousOffset - OffsetEpsilon;
        var offsetIncreased = verticalOffset > previousOffset + OffsetEpsilon;
        var viewportShrank = scrollableHeight < previousScrollableHeight - OffsetEpsilon;

        _lastObservedOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;

        switch (State)
        {
            case ScrollFollowState.Following:
                {
                    if (_isLayoutMutationInFlight)
                    {
                        if (IsDirectUserInputActive)
                        {
                            _isLayoutMutationInFlight = false;
                        }
                        else
                        {
                            if (!HasInFlightPin && scrollableHeight - verticalOffset <= OffsetEpsilon)
                            {
                                _isLayoutMutationInFlight = false;
                            }

                            if (!IsExternalScrollActive && scrollableHeight - verticalOffset > OffsetEpsilon)
                            {
                                return true;
                            }

                            return false;
                        }
                    }

                    if (offsetDecreased && !viewportShrank)
                    {
                        _inFlightPinCorrelationIds.Clear();
                        _remainingExtentFollowups = 0;
                        ResetGestureTracking(verticalOffset);
                        SetState(ScrollFollowState.Anchored);
                    }

                    return false;
                }

            case ScrollFollowState.Anchored:
                {
                    if (offsetIncreased)
                    {
                        _gestureMovedDownward = true;
                        _gestureMaxOffset = Math.Max(_gestureMaxOffset, verticalOffset);
                    }

                    var nearCurrentBottom = scrollableHeight - verticalOffset <= _stickyThreshold;
                    var reachedPreviousBottomWhileScrollingDown = offsetIncreased
                        && scrollableHeight > previousScrollableHeight + OffsetEpsilon
                        && verticalOffset >= previousScrollableHeight - _stickyThreshold;

                    // Only treat proximity to the bottom as re-engagement intent when scrolling
                    // downward; a small upward scroll (< StickyThreshold) from the bottom must stay
                    // Anchored rather than snapping right back down.
                    if (_gestureMovedDownward && (nearCurrentBottom || reachedPreviousBottomWhileScrollingDown))
                    {
                        _touchedBottomDuringGesture = true;
                        _gestureMaxOffset = Math.Max(_gestureMaxOffset, verticalOffset);
                    }
                    else if (_touchedBottomDuringGesture && verticalOffset < _gestureMaxOffset - _stickyThreshold)
                    {
                        _touchedBottomDuringGesture = false;
                    }

                    // Wait until direct manipulation, mouse scrollbar drag, inertia, and smooth
                    // animation all finish so we never fight the user's thumb or wheel inertia.
                    if (InteractionState != ViewportInteractionState.Idle || _isScrollingWithMouse)
                    {
                        return false;
                    }

                    return EvaluateGestureSettled(verticalOffset, scrollableHeight);
                }

            case ScrollFollowState.Frozen:
            default:
                return false;
        }
    }

    public bool PreparePin(double verticalOffset, double scrollableHeight, out double targetOffset)
    {
        targetOffset = scrollableHeight;
        var forcePin = _forcePinPending;
        _forcePinPending = false;

        if (State != ScrollFollowState.Following)
        {
            _inFlightPinCorrelationIds.Clear();
            _isLayoutMutationInFlight = false;
            _remainingExtentFollowups = 0;
            return false;
        }

        if (IsDirectUserInputActive || (!forcePin && IsExternalScrollActive))
        {
            return false;
        }

        _lastObservedOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;

        if (scrollableHeight - verticalOffset > OffsetEpsilon)
        {
            return true;
        }

        if (!HasInFlightPin)
        {
            _isLayoutMutationInFlight = false;
        }

        return false;
    }

    /// <summary>
    /// Must be called immediately before invoking <c>ScrollView.ScrollTo</c> and paired with
    /// <see cref="EndPinScrollCall"/> in a <c>finally</c> block.
    /// </summary>
    public void BeginPinScrollCall()
    {
        _isDispatchingPinScroll = true;
        _completedDuringPinDispatch.Clear();
    }

    public bool EndPinScrollCall(int correlationId, double verticalOffset, double scrollableHeight)
    {
        _isDispatchingPinScroll = false;
        var completedSynchronously = correlationId >= 0 && _completedDuringPinDispatch.Remove(correlationId);
        _completedDuringPinDispatch.Clear();

        if (correlationId < 0)
        {
            return false;
        }

        if (completedSynchronously)
        {
            _lastObservedOffset = verticalOffset;
            _lastObservedScrollableHeight = scrollableHeight;
            if (scrollableHeight - verticalOffset <= OffsetEpsilon)
            {
                _isLayoutMutationInFlight = false;
                return false;
            }

            return State == ScrollFollowState.Following && !IsExternalScrollActive;
        }

        _inFlightPinCorrelationIds.Add(correlationId);
        return false;
    }

    public bool TryConsumePinRetry()
    {
        if (State != ScrollFollowState.Following || IsExternalScrollActive || _remainingExtentFollowups <= 0)
        {
            return false;
        }

        _remainingExtentFollowups--;
        return true;
    }

    private bool EvaluateGestureSettled(double verticalOffset, double scrollableHeight)
    {
        if (State == ScrollFollowState.Anchored)
        {
            var movedDownOverall = _gestureMovedDownward
                && verticalOffset >= _gestureStartOffset - OffsetEpsilon;
            var nearBottom = movedDownOverall && scrollableHeight - verticalOffset <= _stickyThreshold;
            var reachedBottomAndStayed = _touchedBottomDuringGesture
                && verticalOffset >= _gestureMaxOffset - _stickyThreshold;
            ResetGestureTracking(verticalOffset);

            if (nearBottom || reachedBottomAndStayed)
            {
                _remainingExtentFollowups = MaxExtentFollowups;
                SetState(ScrollFollowState.Following);
                return true;
            }

            return false;
        }

        ResetGestureTracking(verticalOffset);
        if (State == ScrollFollowState.Following && scrollableHeight - verticalOffset > OffsetEpsilon)
        {
            _remainingExtentFollowups = MaxExtentFollowups;
            return true;
        }

        return false;
    }

    private void ResetGestureTracking(double currentOffset)
    {
        _touchedBottomDuringGesture = false;
        _gestureMovedDownward = false;
        _gestureStartOffset = currentOffset;
        _gestureMaxOffset = currentOffset;
    }

    private void ClearTransientFlags()
    {
        _inFlightPinCorrelationIds.Clear();
        _completedDuringPinDispatch.Clear();
        _isDispatchingPinScroll = false;
        _isLayoutMutationInFlight = false;
        _forcePinPending = false;
        ResetGestureTracking(_lastObservedOffset);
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
}
