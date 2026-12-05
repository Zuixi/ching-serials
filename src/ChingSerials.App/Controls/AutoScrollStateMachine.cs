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
public sealed partial class AutoScrollStateMachine
{
    public const double OffsetEpsilon = 0.5;
    public const double MinStickyThreshold = 24.0;
    public const int MaxExtentFollowups = 24;
    public const int MaxLayoutMutationNoOpPins = 2;

    private readonly HashSet<int> _inFlightPinCorrelationIds = [];
    private readonly HashSet<int> _completedDuringPinDispatch = [];

    private double _stickyThreshold = MinStickyThreshold;
    private double _lastObservedOffset;
    private double _lastObservedScrollableHeight;
    private double _gestureStartOffset;
    private double _gestureMaxOffset;
    private int _remainingExtentFollowups;
    private int _pendingLayoutMutationNoOpPins;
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

    public bool HasForcePinPending => _forcePinPending;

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
            ArmLayoutMutationProtection();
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
            _inFlightPinCorrelationIds.Clear();
            if (!IsDirectUserInputActive)
            {
                ArmLayoutMutationProtection();
                _forcePinPending = true;
            }
            else
            {
                ClearLayoutMutationProtection();
            }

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

    public bool RequestPin(bool layoutShiftExpected = true)
    {
        ResetGestureTracking(_lastObservedOffset);
        _inFlightPinCorrelationIds.Clear();
        if (layoutShiftExpected && !IsDirectUserInputActive)
        {
            ArmLayoutMutationProtection();
        }
        else
        {
            ClearLayoutMutationProtection();
        }

        _forcePinPending = !IsDirectUserInputActive;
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
        ClearLayoutMutationProtection();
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

        ClearLayoutMutationProtection();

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
            _forcePinPending = !IsDirectUserInputActive;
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
        ClearLayoutMutationProtection();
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
            _forcePinPending = !IsDirectUserInputActive;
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
            ClearLayoutMutationProtection();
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
            ClearLayoutMutationProtection();
            _forcePinPending = false;
            ResetGestureTracking(verticalOffset);
            return false;
        }

        if (nextState == ViewportInteractionState.Animation && !HasInFlightPin)
        {
            // External animation (wheel smooth scroll, scrollbar track/arrow click, BringIntoView).
            ClearLayoutMutationProtection();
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
                ClearLayoutMutationProtection();
            }

            return false;
        }

        if (_inFlightPinCorrelationIds.Remove(correlationId))
        {
            if (_inFlightPinCorrelationIds.Count == 0)
            {
                if (scrollableHeight - verticalOffset <= OffsetEpsilon)
                {
                    ClearLayoutMutationProtection();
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
}
