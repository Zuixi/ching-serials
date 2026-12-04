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
}
