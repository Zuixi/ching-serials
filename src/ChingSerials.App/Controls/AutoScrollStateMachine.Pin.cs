namespace ChingSerials.App.Controls;

public sealed partial class AutoScrollStateMachine
{
    public bool OnExtentChanged(double verticalOffset, double scrollableHeight)
    {
        if (State != ScrollFollowState.Following
            || IsDirectUserInputActive
            || (!_forcePinPending && IsExternalScrollActive))
        {
            return false;
        }

        if (scrollableHeight - verticalOffset > OffsetEpsilon)
        {
            if (_remainingExtentFollowups <= 0)
            {
                return false;
            }

            _remainingExtentFollowups--;
            return true;
        }

        if (_isLayoutMutationInFlight && !HasInFlightPin)
        {
            ClearLayoutMutationProtection();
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
                            ClearLayoutMutationProtection();
                        }
                        else
                        {
                            if (!HasInFlightPin && scrollableHeight - verticalOffset <= OffsetEpsilon)
                            {
                                ClearLayoutMutationProtection();
                            }

                            var canPin = _forcePinPending ? !IsDirectUserInputActive : !IsExternalScrollActive;
                            if (canPin && scrollableHeight - verticalOffset > OffsetEpsilon)
                            {
                                if (_remainingExtentFollowups > 0)
                                {
                                    _remainingExtentFollowups--;
                                    return true;
                                }

                                ClearLayoutMutationProtection();
                                return false;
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

    public bool PreparePin(double verticalOffset, double scrollableHeight, out double targetOffset) =>
        PreparePin(verticalOffset, scrollableHeight, out targetOffset, out _);

    public bool PreparePin(
        double verticalOffset,
        double scrollableHeight,
        out double targetOffset,
        out bool scheduleSettlementCheck)
    {
        targetOffset = scrollableHeight;
        scheduleSettlementCheck = false;
        var forcePin = _forcePinPending;

        if (State != ScrollFollowState.Following)
        {
            _inFlightPinCorrelationIds.Clear();
            ClearLayoutMutationProtection();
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
            _forcePinPending = false;
            return true;
        }

        // Bounded convergence: if a Normal-priority pin runs before WinUI's layout pass finishes
        // updating ScrollableHeight after a Reset/eviction, keep layout-shift protection (and any
        // pending forced pin) alive for one Low-priority post-layout settlement pass so idle
        // viewports deterministically self-clear while late layout growth still pins.
        if (!HasInFlightPin && _isLayoutMutationInFlight)
        {
            if (_pendingLayoutMutationNoOpPins > 1)
            {
                _pendingLayoutMutationNoOpPins--;
                scheduleSettlementCheck = true;
            }
            else
            {
                ClearLayoutMutationProtection();
            }
        }
        else
        {
            _forcePinPending = false;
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
                ClearLayoutMutationProtection();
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
        _forcePinPending = false;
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

    private void ArmLayoutMutationProtection()
    {
        _isLayoutMutationInFlight = true;
        _pendingLayoutMutationNoOpPins = MaxLayoutMutationNoOpPins;
    }

    private void ClearLayoutMutationProtection()
    {
        _isLayoutMutationInFlight = false;
        _pendingLayoutMutationNoOpPins = 0;
        _forcePinPending = false;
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
        ClearLayoutMutationProtection();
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
