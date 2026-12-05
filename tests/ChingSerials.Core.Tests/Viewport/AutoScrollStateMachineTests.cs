using ChingSerials.App.Controls;
using Xunit;

namespace ChingSerials.Core.Tests.Viewport;

public sealed class AutoScrollStateMachineTests
{
    [Fact]
    public void ContinuousStreaming_OverlappingScrollToCorrelationIds_StaysFollowing()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 460, scrollableHeight: 460, ViewportInteractionState.Idle);

        // Tick 1: +40 DIPs -> scrollableHeight 500
        Assert.True(sm.OnContentAppended(layoutShiftExpected: false));
        Assert.True(sm.PreparePin(verticalOffset: 460, scrollableHeight: 500, out var target1));
        Assert.Equal(500, target1);
        sm.BeginPinScrollCall();
        sm.OnInteractionStateChanged(ViewportInteractionState.Animation, verticalOffset: 460, scrollableHeight: 500);
        Assert.False(sm.EndPinScrollCall(correlationId: 10, verticalOffset: 460, scrollableHeight: 500));

        // Tick 2 arrives before Tick 1 completes: +60 DIPs -> scrollableHeight 560
        Assert.True(sm.OnContentAppended(layoutShiftExpected: false));
        Assert.True(sm.PreparePin(verticalOffset: 460, scrollableHeight: 560, out var target2));
        Assert.Equal(560, target2);
        sm.BeginPinScrollCall();
        Assert.False(sm.EndPinScrollCall(correlationId: 11, verticalOffset: 460, scrollableHeight: 560));

        // Delayed ViewChanged + ScrollCompleted from Tick 1 (offset 500 is 60 DIPs < 560, > StickyThreshold 32.5)
        sm.OnViewChanged(verticalOffset: 500, scrollableHeight: 560);
        Assert.Equal(ScrollFollowState.Following, sm.State);
        Assert.False(sm.OnScrollCompleted(correlationId: 10, verticalOffset: 500, scrollableHeight: 560));
        Assert.True(sm.HasInFlightPin);

        // Tick 2 completes at 560
        sm.OnViewChanged(verticalOffset: 560, scrollableHeight: 560);
        Assert.False(sm.OnScrollCompleted(correlationId: 11, verticalOffset: 560, scrollableHeight: 560));
        Assert.False(sm.HasInFlightPin);
        sm.OnInteractionStateChanged(ViewportInteractionState.Idle, verticalOffset: 560, scrollableHeight: 560);
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void SynchronousScrollCompletedInsideScrollTo_DoesNotLeakCorrelationIdOrMisclassifyAnimation()
    {
        // Regression test: ScrollView.ScrollTo(..., AnimationMode.Disabled) may fire StateChanged(Animation)
        // and ScrollCompleted(id) synchronously BEFORE returning correlationId.
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 1000, scrollableHeight: 1000, ViewportInteractionState.Idle);
        Assert.True(sm.OnContentAppended(layoutShiftExpected: true));
        Assert.True(sm.PreparePin(verticalOffset: 1000, scrollableHeight: 1100, out _));

        sm.BeginPinScrollCall();
        // Synchronous reentrancy while ScrollTo is on the call stack:
        sm.OnInteractionStateChanged(ViewportInteractionState.Animation, verticalOffset: 1000, scrollableHeight: 1100);
        sm.OnViewChanged(verticalOffset: 1100, scrollableHeight: 1100);
        Assert.False(sm.OnScrollCompleted(correlationId: 77, verticalOffset: 1100, scrollableHeight: 1100));
        sm.OnInteractionStateChanged(ViewportInteractionState.Idle, verticalOffset: 1100, scrollableHeight: 1100);
        Assert.False(sm.EndPinScrollCall(correlationId: 77, verticalOffset: 1100, scrollableHeight: 1100));

        // CorrelationId 77 must NOT have leaked into _inFlightPinCorrelationIds!
        Assert.False(sm.HasInFlightPin);
        Assert.Equal(ScrollFollowState.Following, sm.State);

        // Subsequent external animation must be recognized as external (IsExternalScrollActive == true).
        sm.OnInteractionStateChanged(ViewportInteractionState.Animation, verticalOffset: 1100, scrollableHeight: 1100);
        Assert.True(sm.IsExternalScrollActive);
    }

    [Fact]
    public void ScrollCompleted_WhenNewFramesArrivedMidPin_RequestsFollowupPin()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 500, scrollableHeight: 500, ViewportInteractionState.Idle);

        Assert.True(sm.OnContentAppended(layoutShiftExpected: false));
        Assert.True(sm.PreparePin(verticalOffset: 500, scrollableHeight: 600, out _));
        sm.BeginPinScrollCall();
        sm.EndPinScrollCall(correlationId: 42, verticalOffset: 500, scrollableHeight: 600);

        Assert.True(sm.OnScrollCompleted(correlationId: 42, verticalOffset: 600, scrollableHeight: 680));
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void RingBufferHeadEviction_OffsetDropsWithoutScrollableHeightShrinking_StaysFollowingAndRepins()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 20_000, scrollableHeight: 20_000, ViewportInteractionState.Idle);

        Assert.True(sm.OnContentAppended(layoutShiftExpected: true));

        var shouldRepin = sm.OnViewChanged(verticalOffset: 19_900, scrollableHeight: 20_020);
        Assert.Equal(ScrollFollowState.Following, sm.State);
        Assert.True(shouldRepin);

        Assert.True(sm.PreparePin(verticalOffset: 19_900, scrollableHeight: 20_020, out var target));
        Assert.Equal(20_020, target);
        sm.BeginPinScrollCall();
        sm.EndPinScrollCall(correlationId: 7, verticalOffset: 19_900, scrollableHeight: 20_020);

        sm.OnViewChanged(verticalOffset: 20_020, scrollableHeight: 20_020);
        sm.OnScrollCompleted(correlationId: 7, verticalOffset: 20_020, scrollableHeight: 20_020);
        Assert.Equal(ScrollFollowState.Following, sm.State);

        // Subsequent real upward scroll without layout mutation must detach cleanly.
        sm.OnViewChanged(verticalOffset: 19_800, scrollableHeight: 20_020);
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void MouseScrollBarDragToBottom_WhileScrollViewStateStaysIdle_ResumesOnlyOnMouseRelease()
    {
        // Regression test: in WinUI 3 ScrollView, mouse scrollbar thumb dragging sets
        // IScrollController.IsScrollingWithMouse = true while ScrollView.State remains Idle.
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 500, scrollableHeight: 3000, ViewportInteractionState.Idle);
        sm.Anchor();
        Assert.Equal(ScrollFollowState.Anchored, sm.State);

        // Mouse grabs vertical scrollbar thumb: IsScrollingWithMouse becomes true, State stays Idle.
        Assert.False(sm.OnScrollingWithMouseChanged(isScrollingWithMouse: true, verticalOffset: 500, scrollableHeight: 3000));
        Assert.True(sm.IsDirectUserInputActive);
        Assert.False(sm.OnViewChanged(verticalOffset: 1800, scrollableHeight: 3000));
        Assert.False(sm.OnViewChanged(verticalOffset: 3000, scrollableHeight: 3000));

        // Still Anchored mid-drag even though ScrollView.State == Idle!
        Assert.Equal(ScrollFollowState.Anchored, sm.State);

        // New logs keep arriving before mouse release (ScrollableHeight grows by 150 DIPs > StickyThreshold).
        Assert.False(sm.OnContentAppended(layoutShiftExpected: false));

        // Mouse releases thumb -> IsScrollingWithMouse becomes false -> resumes Following and pins to 3150.
        var shouldPin = sm.OnScrollingWithMouseChanged(isScrollingWithMouse: false, verticalOffset: 3000, scrollableHeight: 3150);
        Assert.True(shouldPin);
        Assert.Equal(ScrollFollowState.Following, sm.State);

        Assert.True(sm.PreparePin(verticalOffset: 3000, scrollableHeight: 3150, out var target));
        Assert.Equal(3150, target);
    }

    [Fact]
    public void MouseScrollBarDragUp_DuringHighThroughputEviction_AnchorsImmediately()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 10_000, scrollableHeight: 10_000, ViewportInteractionState.Idle);
        Assert.True(sm.OnContentAppended(layoutShiftExpected: true));

        sm.OnScrollingWithMouseChanged(isScrollingWithMouse: true, verticalOffset: 10_000, scrollableHeight: 10_000);
        Assert.False(sm.OnContentAppended(layoutShiftExpected: true));

        // Even a small drag upward (< StickyThreshold, e.g. 20 DIPs) must anchor and STAY anchored on release.
        sm.OnViewChanged(verticalOffset: 9_980, scrollableHeight: 10_000);
        Assert.Equal(ScrollFollowState.Anchored, sm.State);

        Assert.False(sm.OnScrollingWithMouseChanged(isScrollingWithMouse: false, verticalOffset: 9_980, scrollableHeight: 10_000));
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void SmallUpwardWheelScroll_LessThanStickyThreshold_StaysAnchoredAndNeverSnapsBack()
    {
        // Regression test: gently scrolling UP 20 DIPs (< StickyThreshold 32.5) from the bottom
        // must NOT snap back to Following when the upward wheel animation returns to Idle.
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 3000, scrollableHeight: 3000, ViewportInteractionState.Idle);

        Assert.False(sm.OnPointerWheel(verticalDelta: 120, verticalOffset: 3000, scrollableHeight: 3000));
        Assert.Equal(ScrollFollowState.Anchored, sm.State);

        sm.OnInteractionStateChanged(ViewportInteractionState.Animation, verticalOffset: 3000, scrollableHeight: 3000);
        Assert.False(sm.OnViewChanged(verticalOffset: 2980, scrollableHeight: 3000));
        Assert.False(sm.OnScrollCompleted(correlationId: 888, verticalOffset: 2980, scrollableHeight: 3000));
        Assert.False(sm.OnInteractionStateChanged(ViewportInteractionState.Idle, verticalOffset: 2980, scrollableHeight: 3000));

        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void TouchPanToBottom_ViaNativeInteractionState_ResumesFollowingOnIdleEvenWithStreamingGrowth()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 500, scrollableHeight: 3000, ViewportInteractionState.Idle);
        sm.Anchor();

        Assert.False(sm.OnInteractionStateChanged(ViewportInteractionState.Interaction, verticalOffset: 500, scrollableHeight: 3000));
        Assert.False(sm.OnViewChanged(verticalOffset: 1800, scrollableHeight: 3000));
        Assert.False(sm.OnViewChanged(verticalOffset: 3000, scrollableHeight: 3000));
        Assert.Equal(ScrollFollowState.Anchored, sm.State);

        Assert.False(sm.OnContentAppended(layoutShiftExpected: false));

        var shouldPin = sm.OnInteractionStateChanged(ViewportInteractionState.Idle, verticalOffset: 3000, scrollableHeight: 3150);
        Assert.True(shouldPin);
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void DragToBottom_ThenDraggedBackUpBeforeIdle_StaysAnchored()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 500, scrollableHeight: 3000, ViewportInteractionState.Idle);
        sm.Anchor();

        sm.OnScrollingWithMouseChanged(isScrollingWithMouse: true, verticalOffset: 500, scrollableHeight: 3000);
        sm.OnViewChanged(verticalOffset: 3000, scrollableHeight: 3000);
        sm.OnViewChanged(verticalOffset: 2000, scrollableHeight: 3000);

        var shouldPin = sm.OnScrollingWithMouseChanged(isScrollingWithMouse: false, verticalOffset: 2000, scrollableHeight: 3000);
        Assert.False(shouldPin);
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void ScrollBarDragToPreviousBottom_InSameFrameAsContentGrowth_ResumesFollowingOnRelease()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 1000, scrollableHeight: 3000, ViewportInteractionState.Idle);
        sm.Anchor();

        sm.OnScrollingWithMouseChanged(isScrollingWithMouse: true, verticalOffset: 1000, scrollableHeight: 3000);
        sm.OnViewChanged(verticalOffset: 3000, scrollableHeight: 3150);

        var shouldPin = sm.OnScrollingWithMouseChanged(isScrollingWithMouse: false, verticalOffset: 3000, scrollableHeight: 3150);
        Assert.True(shouldPin);
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void ExternalWheelAnimationDownToBottom_ResumesFollowingWhenIdle()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 2400, scrollableHeight: 3000, ViewportInteractionState.Idle);
        sm.Anchor();

        sm.OnInteractionStateChanged(ViewportInteractionState.Animation, verticalOffset: 2400, scrollableHeight: 3000);
        Assert.True(sm.IsExternalScrollActive);
        Assert.False(sm.OnViewChanged(verticalOffset: 2990, scrollableHeight: 3000));
        Assert.Equal(ScrollFollowState.Anchored, sm.State);

        Assert.False(sm.OnScrollCompleted(correlationId: 999, verticalOffset: 3000, scrollableHeight: 3080));
        var shouldPin = sm.OnInteractionStateChanged(ViewportInteractionState.Idle, verticalOffset: 3000, scrollableHeight: 3080);
        Assert.True(shouldPin);
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void RequestPin_DuringActiveInertia_ForcesImmediatePinAndFollows()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 400, scrollableHeight: 5000, ViewportInteractionState.Inertia);
        sm.Anchor();

        Assert.True(sm.RequestPin());
        Assert.Equal(ScrollFollowState.Following, sm.State);

        Assert.True(sm.PreparePin(verticalOffset: 400, scrollableHeight: 5000, out var target));
        Assert.Equal(5000, target);
        sm.BeginPinScrollCall();
        sm.EndPinScrollCall(correlationId: 55, verticalOffset: 400, scrollableHeight: 5000);

        sm.OnViewChanged(verticalOffset: 2500, scrollableHeight: 5000);
        Assert.Equal(ScrollFollowState.Following, sm.State);
        sm.OnViewChanged(verticalOffset: 5000, scrollableHeight: 5000);
        sm.OnScrollCompleted(correlationId: 55, verticalOffset: 5000, scrollableHeight: 5000);
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void PointerWheelUp_ImmediatelyAnchorsEvenDuringLayoutMutation_UnlessUnscrollable()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 0, scrollableHeight: 0, ViewportInteractionState.Idle);

        Assert.False(sm.OnPointerWheel(verticalDelta: 120, verticalOffset: 0, scrollableHeight: 0));
        Assert.Equal(ScrollFollowState.Following, sm.State);

        sm.SyncViewport(verticalOffset: 5000, scrollableHeight: 5000, ViewportInteractionState.Idle);
        Assert.True(sm.OnContentAppended(layoutShiftExpected: true));
        Assert.False(sm.OnPointerWheel(verticalDelta: 120, verticalOffset: 5000, scrollableHeight: 5000));
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void PointerWheelDown_WhenAnchoredAtBottom_ResumesFollowingDirectly()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 2990, scrollableHeight: 3000, ViewportInteractionState.Idle);
        sm.Anchor();

        var shouldPin = sm.OnPointerWheel(verticalDelta: -120, verticalOffset: 3000, scrollableHeight: 3000);
        Assert.True(shouldPin);
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void ScrollUpKey_ClearsLayoutSuppressionWithoutAnchoringUnlessViewportScrollsUp()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 5000, scrollableHeight: 5000, ViewportInteractionState.Idle);
        Assert.True(sm.OnContentAppended(layoutShiftExpected: true));

        sm.OnScrollUpKeyPressed();
        Assert.Equal(ScrollFollowState.Following, sm.State);

        sm.OnViewChanged(verticalOffset: 4600, scrollableHeight: 5000);
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void ExtentChangedAndViewportSizeChanged_WhileFollowing_RepinToLatestBottom()
    {
        var sm = new AutoScrollStateMachine();
        sm.SyncViewport(verticalOffset: 1000, scrollableHeight: 1000, ViewportInteractionState.Idle);
        sm.OnContentAppended(layoutShiftExpected: false);

        Assert.True(sm.OnExtentChanged(verticalOffset: 1000, scrollableHeight: 1120));
        Assert.Equal(ScrollFollowState.Following, sm.State);

        Assert.True(sm.OnViewportSizeChanged(verticalOffset: 1120, scrollableHeight: 1420));
        Assert.Equal(ScrollFollowState.Following, sm.State);
    }

    [Fact]
    public void ScrollToRejected_TryConsumePinRetry_IsBounded()
    {
        var sm = new AutoScrollStateMachine();
        sm.SyncViewport(verticalOffset: 0, scrollableHeight: 500, ViewportInteractionState.Idle);
        sm.OnContentAppended(layoutShiftExpected: false);

        var retries = 0;
        while (sm.TryConsumePinRetry())
        {
            retries++;
        }

        Assert.Equal(AutoScrollStateMachine.MaxExtentFollowups, retries);
        Assert.False(sm.TryConsumePinRetry());
    }

    [Fact]
    public void SetFrozen_FreezesAndResumesCleanly_AndDoesNotUnanchorWhenAlreadyUnfrozen()
    {
        var sm = new AutoScrollStateMachine();
        sm.SyncViewport(verticalOffset: 500, scrollableHeight: 1000, ViewportInteractionState.Idle);

        Assert.False(sm.SetFrozen(true));
        Assert.Equal(ScrollFollowState.Frozen, sm.State);
        Assert.False(sm.OnContentAppended(layoutShiftExpected: false));
        Assert.False(sm.OnViewChanged(verticalOffset: 1000, scrollableHeight: 1000));
        Assert.Equal(ScrollFollowState.Frozen, sm.State);

        Assert.True(sm.SetFrozen(false));
        Assert.Equal(ScrollFollowState.Following, sm.State);

        sm.Anchor();
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
        Assert.False(sm.SetFrozen(false));
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void RequestPin_FollowedByResetOrEvictionOffsetDropBeforePinRuns_StaysFollowingAndPins()
    {
        // Regression for Issue #10: clicking Jump-to-latest under heavy log output calls
        // PullDeltaFramesNow (triggering Reset / head eviction) then RequestPin(). If layout
        // shifts VerticalOffset downward before PinToBottom executes, it must NOT revert to Anchored.
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 8_000, scrollableHeight: 20_000, ViewportInteractionState.Idle);
        sm.Anchor();
        Assert.Equal(ScrollFollowState.Anchored, sm.State);

        Assert.True(sm.RequestPin(layoutShiftExpected: true));
        Assert.Equal(ScrollFollowState.Following, sm.State);

        // Layout processes Reset/head-eviction before PinToBottom runs: offset drops without scrollableHeight shrinking.
        var shouldRepin = sm.OnViewChanged(verticalOffset: 7_400, scrollableHeight: 20_400);
        Assert.Equal(ScrollFollowState.Following, sm.State);
        Assert.True(shouldRepin);

        Assert.True(sm.PreparePin(verticalOffset: 7_400, scrollableHeight: 20_400, out var target));
        Assert.Equal(20_400, target);
        sm.BeginPinScrollCall();
        sm.EndPinScrollCall(correlationId: 101, verticalOffset: 7_400, scrollableHeight: 20_400);

        sm.OnViewChanged(verticalOffset: 20_400, scrollableHeight: 20_400);
        sm.OnScrollCompleted(correlationId: 101, verticalOffset: 20_400, scrollableHeight: 20_400);
        Assert.Equal(ScrollFollowState.Following, sm.State);

        // Once settled at bottom, a real upward offset change detaches normally.
        sm.OnViewChanged(verticalOffset: 20_100, scrollableHeight: 20_400);
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void SetFrozenFalse_FollowedByBacklogResetOffsetDrop_StaysFollowingAndPins()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 10_000, scrollableHeight: 15_000, ViewportInteractionState.Idle);
        sm.SetFrozen(true);

        Assert.True(sm.SetFrozen(false));
        Assert.Equal(ScrollFollowState.Following, sm.State);

        // Backlog ReplaceAll/Reset shifts offset downward before PinToBottom runs.
        Assert.True(sm.OnViewChanged(verticalOffset: 0, scrollableHeight: 18_000));
        Assert.Equal(ScrollFollowState.Following, sm.State);

        Assert.True(sm.PreparePin(verticalOffset: 0, scrollableHeight: 18_000, out var target));
        Assert.Equal(18_000, target);
    }

    [Fact]
    public void RequestPin_StaleScrollableHeightNoOpPin_PreservesProtectionOnceThenSelfClears()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 10_000, scrollableHeight: 10_000, ViewportInteractionState.Idle);
        sm.Anchor();

        Assert.True(sm.RequestPin(layoutShiftExpected: true));

        // First PreparePin runs before layout updates ScrollableHeight (looks already at bottom).
        Assert.False(sm.PreparePin(verticalOffset: 10_000, scrollableHeight: 10_000, out _));

        // Subsequent layout pass shifts offset down due to Reset/eviction: still protected!
        Assert.True(sm.OnViewChanged(verticalOffset: 9_600, scrollableHeight: 10_200));
        Assert.Equal(ScrollFollowState.Following, sm.State);

        // Bounded self-clear: if layout settles with repeated no-op pins and no ViewChanged, protection clears.
        sm.RequestPin(layoutShiftExpected: true);
        for (var i = 0; i < AutoScrollStateMachine.MaxLayoutMutationNoOpPins; i++)
        {
            Assert.False(sm.PreparePin(verticalOffset: 10_200, scrollableHeight: 10_200, out _));
        }

        // After the no-op budget expires, a non-layout upward shift detaches normally (never stuck true).
        sm.OnViewChanged(verticalOffset: 9_900, scrollableHeight: 10_200);
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void RequestPin_RealUserUpwardGesturesImmediatelyCancelPinProtection()
    {
        // Wheel up immediately cancels RequestPin protection.
        var smWheel = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        smWheel.SyncViewport(verticalOffset: 5_000, scrollableHeight: 10_000, ViewportInteractionState.Idle);
        smWheel.Anchor();
        smWheel.RequestPin(layoutShiftExpected: true);
        Assert.False(smWheel.OnPointerWheel(verticalDelta: 120, verticalOffset: 5_000, scrollableHeight: 10_000));
        Assert.Equal(ScrollFollowState.Anchored, smWheel.State);

        // Up/PageUp key cancels protection so subsequent viewport scroll-up anchors cleanly.
        var smKey = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        smKey.SyncViewport(verticalOffset: 5_000, scrollableHeight: 10_000, ViewportInteractionState.Idle);
        smKey.Anchor();
        smKey.RequestPin(layoutShiftExpected: true);
        smKey.OnScrollUpKeyPressed();
        smKey.OnViewChanged(verticalOffset: 4_700, scrollableHeight: 10_000);
        Assert.Equal(ScrollFollowState.Anchored, smKey.State);

        // Mouse scrollbar grab cancels protection immediately.
        var smMouse = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        smMouse.SyncViewport(verticalOffset: 5_000, scrollableHeight: 10_000, ViewportInteractionState.Idle);
        smMouse.Anchor();
        smMouse.RequestPin(layoutShiftExpected: true);
        smMouse.OnScrollingWithMouseChanged(isScrollingWithMouse: true, verticalOffset: 5_000, scrollableHeight: 10_000);
        smMouse.OnViewChanged(verticalOffset: 4_800, scrollableHeight: 10_000);
        Assert.Equal(ScrollFollowState.Anchored, smMouse.State);
    }

    [Fact]
    public void LayoutMutationRepinInOnViewChanged_RespectsFollowupBudget()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 10_000, scrollableHeight: 10_000, ViewportInteractionState.Idle);
        sm.OnContentAppended(layoutShiftExpected: true);

        var repinCount = 0;
        for (var i = 0; i < AutoScrollStateMachine.MaxExtentFollowups + 5; i++)
        {
            if (sm.OnViewChanged(verticalOffset: 9_900 - i, scrollableHeight: 10_100))
            {
                repinCount++;
            }
        }

        Assert.Equal(AutoScrollStateMachine.MaxExtentFollowups, repinCount);
    }

    [Fact]
    public void RequestPin_PreLayoutNoOpPreparePinDuringInertia_PreservesForcePinForPostLayoutExtentChanged()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 1000, scrollableHeight: 1000, ViewportInteractionState.Inertia);
        sm.SetFrozen(true);

        // Resuming from Frozen enqueues a Normal-priority pin before layout measures newly appended items.
        Assert.True(sm.SetFrozen(false));
        Assert.True(sm.HasForcePinPending);
        Assert.False(sm.PreparePin(verticalOffset: 1000, scrollableHeight: 1000, out _, out var scheduleSettlement));
        Assert.True(scheduleSettlement);
        Assert.True(sm.HasForcePinPending);

        // Layout completes while Inertia is still active: force-pin survives and pins to the new extent.
        Assert.True(sm.OnExtentChanged(verticalOffset: 1000, scrollableHeight: 2400));
        Assert.True(sm.HasForcePinPending);
        Assert.True(sm.PreparePin(verticalOffset: 1000, scrollableHeight: 2400, out var target, out var settlementAfterPin));
        Assert.Equal(2400, target);
        Assert.False(settlementAfterPin);
        Assert.False(sm.HasForcePinPending);
    }

    [Fact]
    public void RequestPin_IdlePreLayoutNoOp_RequestsSingleSettlementCheckAndClearsForcePinCleanly()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 2000, scrollableHeight: 2000, ViewportInteractionState.Idle);
        sm.SetFrozen(true);

        // Unpausing while already at the bottom on an idle port requests a settlement check on pass 1,
        // then deterministically clears both layout-mutation protection and force-pin on pass 2.
        Assert.True(sm.SetFrozen(false));
        Assert.False(sm.PreparePin(verticalOffset: 2000, scrollableHeight: 2000, out _, out var schedulePass1));
        Assert.True(schedulePass1);

        Assert.False(sm.PreparePin(verticalOffset: 2000, scrollableHeight: 2000, out _, out var schedulePass2));
        Assert.False(schedulePass2);
        Assert.False(sm.HasForcePinPending);

        // Subsequent upward ViewChanged must anchor immediately (never snapped back down).
        Assert.False(sm.OnViewChanged(verticalOffset: 1850, scrollableHeight: 2000));
        Assert.Equal(ScrollFollowState.Anchored, sm.State);
    }

    [Fact]
    public void ExternalAnimationOrBottomExtentSettled_ClearsPendingForcePinSoItNeverLeaks()
    {
        var sm = new AutoScrollStateMachine { StickyThreshold = 32.5 };
        sm.SyncViewport(verticalOffset: 1000, scrollableHeight: 1000, ViewportInteractionState.Idle);
        sm.SetFrozen(true);

        Assert.True(sm.SetFrozen(false));
        Assert.False(sm.PreparePin(verticalOffset: 1000, scrollableHeight: 1000, out _, out _));
        Assert.True(sm.HasForcePinPending);

        // Extent settling while already at the bottom must clear force-pin too.
        Assert.False(sm.OnExtentChanged(verticalOffset: 1000, scrollableHeight: 1000));
        Assert.False(sm.HasForcePinPending);

        // Starting an external animation (scrollbar click) before settlement also clears force-pin.
        sm.SetFrozen(true);
        Assert.True(sm.SetFrozen(false));
        Assert.False(sm.PreparePin(verticalOffset: 1000, scrollableHeight: 1000, out _, out _));
        Assert.True(sm.HasForcePinPending);

        Assert.False(sm.OnInteractionStateChanged(ViewportInteractionState.Animation, verticalOffset: 1000, scrollableHeight: 1000));
        Assert.False(sm.HasForcePinPending);
        Assert.False(sm.OnExtentChanged(verticalOffset: 1000, scrollableHeight: 1500));
    }
}
