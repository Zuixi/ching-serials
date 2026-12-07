namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

public enum LogScrollFollowState
{
    Following,
    Anchored,
    Frozen,
}

/// <summary>
/// Deterministic, UI-free scroll state machine for the Win2D virtual log viewport.
/// Because the viewport owns its own scroll offset directly (rather than fighting WinUI
/// <c>ScrollPresenter</c> black-box layout anchors), head eviction and above-viewport height
/// refinements adjust <see cref="VerticalOffset"/> atomically with zero visual jump.
/// </summary>
public sealed class LogViewportScrollState
{
    private const double MinStickyThreshold = 24.0;
    private const double BottomEpsilon = 0.75;

    private LogScrollFollowState _state = LogScrollFollowState.Following;
    private double _stickyThreshold = 32.5;
    private bool _isDraggingThumb;
    private bool _relockArmedDuringDrag;

    public event EventHandler? StateChanged;

    public LogScrollFollowState State => _state;

    public bool IsFollowing => _state == LogScrollFollowState.Following;

    public double VerticalOffset { get; private set; }

    public double HorizontalOffset { get; private set; }

    public double ViewportWidth { get; private set; }

    public double ViewportHeight { get; private set; }

    public double TotalContentHeight { get; private set; }

    public double MaxContentWidth { get; private set; }

    public double BottomInset { get; set; } = 42.0;

    public double MaxVerticalOffset => Math.Max(0.0, TotalContentHeight + BottomInset - ViewportHeight);

    public double MaxHorizontalOffset => Math.Max(0.0, MaxContentWidth - ViewportWidth);

    public double StickyThreshold
    {
        get => _stickyThreshold;
        set => _stickyThreshold = Math.Max(MinStickyThreshold, value);
    }

    public void SetViewportSize(double width, double height)
    {
        ViewportWidth = Math.Max(0.0, width);
        ViewportHeight = Math.Max(0.0, height);
        HorizontalOffset = ClampHorizontal(HorizontalOffset);

        if (_state == LogScrollFollowState.Following)
        {
            VerticalOffset = MaxVerticalOffset;
        }
        else
        {
            VerticalOffset = ClampVertical(VerticalOffset);
        }
    }

    public void SetMaxContentWidth(double maxWidth)
    {
        MaxContentWidth = Math.Max(0.0, maxWidth);
        HorizontalOffset = ClampHorizontal(HorizontalOffset);
    }

    /// <summary>
    /// Updates total height after appending frames and/or evicting <paramref name="evictedHeight"/>
    /// from the head. While <see cref="LogScrollFollowState.Following"/>, pins straight to bottom;
    /// while <see cref="LogScrollFollowState.Anchored"/>, subtracts <paramref name="evictedHeight"/>
    /// so the visible rows stay locked on screen.
    /// </summary>
    public void OnContentChanged(double newTotalContentHeight, double evictedHeight = 0.0)
    {
        TotalContentHeight = Math.Max(0.0, newTotalContentHeight);

        if (_state == LogScrollFollowState.Following)
        {
            VerticalOffset = MaxVerticalOffset;
            return;
        }

        if (evictedHeight > 0.0)
        {
            VerticalOffset = ClampVertical(VerticalOffset - evictedHeight);
        }
        else
        {
            VerticalOffset = ClampVertical(VerticalOffset);
        }
    }

    /// <summary>
    /// Compensates for a realized row strictly above the visible top edge refining its DirectWrite
    /// measured height, preventing any pixel shift on screen.
    /// </summary>
    public void AdjustOffsetForAboveViewportDelta(double deltaHeight)
    {
        if (Math.Abs(deltaHeight) < 0.001)
        {
            return;
        }

        TotalContentHeight = Math.Max(0.0, TotalContentHeight + deltaHeight);
        if (_state == LogScrollFollowState.Following)
        {
            VerticalOffset = MaxVerticalOffset;
        }
        else
        {
            VerticalOffset = ClampVertical(VerticalOffset + deltaHeight);
        }
    }

    public void SetFrozen(bool frozen)
    {
        if (frozen)
        {
            _isDraggingThumb = false;
            _relockArmedDuringDrag = false;
            SetState(LogScrollFollowState.Frozen);
        }
        else if (_state == LogScrollFollowState.Frozen)
        {
            SetState(LogScrollFollowState.Following);
            VerticalOffset = MaxVerticalOffset;
        }
    }

    public void JumpToBottom()
    {
        _isDraggingThumb = false;
        _relockArmedDuringDrag = false;
        SetState(LogScrollFollowState.Following);
        VerticalOffset = MaxVerticalOffset;
    }

    public void Anchor()
    {
        if (_state == LogScrollFollowState.Following)
        {
            SetState(LogScrollFollowState.Anchored);
        }
    }

    /// <summary>
    /// Called when the user begins a pointer drag selection in the viewport: pauses sticky-bottom
    /// following so incoming serial frames never slide out from under the cursor.
    /// </summary>
    public void OnUserDragSelectionStarted()
    {
        if (_state == LogScrollFollowState.Following && MaxVerticalOffset > 0.0)
        {
            SetState(LogScrollFollowState.Anchored);
        }
    }

    public void OnUserWheelVertical(double deltaOffsetY)
    {
        if (Math.Abs(deltaOffsetY) < 0.001)
        {
            return;
        }

        var next = ClampVertical(VerticalOffset + deltaOffsetY);
        var movingUp = deltaOffsetY < 0.0;
        var movingDown = deltaOffsetY > 0.0;

        VerticalOffset = next;

        if (_state == LogScrollFollowState.Frozen)
        {
            return;
        }

        if (movingUp && MaxVerticalOffset > 0.0)
        {
            SetState(LogScrollFollowState.Anchored);
        }
        else if (movingDown && _state == LogScrollFollowState.Anchored && IsWithinStickyBottom(next))
        {
            SetState(LogScrollFollowState.Following);
            VerticalOffset = MaxVerticalOffset;
        }
    }

    public void OnUserScrollHorizontal(double targetOffsetX)
    {
        HorizontalOffset = ClampHorizontal(targetOffsetX);
    }

    public void OnUserWheelHorizontal(double deltaOffsetX)
    {
        HorizontalOffset = ClampHorizontal(HorizontalOffset + deltaOffsetX);
    }

    public void OnUserScrollVerticalTo(double targetOffsetY, bool isDraggingThumb)
    {
        var previous = VerticalOffset;
        var clamped = ClampVertical(targetOffsetY);
        VerticalOffset = clamped;
        _isDraggingThumb = isDraggingThumb;

        if (_state == LogScrollFollowState.Frozen)
        {
            return;
        }

        if (clamped < previous - BottomEpsilon && MaxVerticalOffset > 0.0)
        {
            _relockArmedDuringDrag = false;
            SetState(LogScrollFollowState.Anchored);
            return;
        }

        if (clamped > previous + BottomEpsilon && _state == LogScrollFollowState.Anchored && IsWithinStickyBottom(clamped))
        {
            if (isDraggingThumb)
            {
                _relockArmedDuringDrag = true;
            }
            else
            {
                SetState(LogScrollFollowState.Following);
                VerticalOffset = MaxVerticalOffset;
            }
        }
        else if (!IsWithinStickyBottom(clamped))
        {
            _relockArmedDuringDrag = false;
        }
    }

    /// <summary>
    /// Programmatically repositions <see cref="VerticalOffset"/> (for example when restoring a
    /// sequence-id anchor after zoom, resize, or reprojection) without altering <see cref="State"/>.
    /// Keeps <see cref="LogScrollFollowState.Following"/> pinned to <see cref="MaxVerticalOffset"/>.
    /// </summary>
    public void SetVerticalOffsetPreservingState(double targetOffsetY)
    {
        if (_state == LogScrollFollowState.Following)
        {
            VerticalOffset = MaxVerticalOffset;
            return;
        }

        VerticalOffset = ClampVertical(targetOffsetY);
    }

    public void OnThumbDragEnded(double? finalOffsetY = null)
    {
        if (!_isDraggingThumb)
        {
            if (finalOffsetY is { } target)
            {
                var clamped = ClampVertical(target);
                // Ignore trailing EndScroll echoes inside the sticky bottom zone after a preceding
                // LargeIncrement/SmallIncrement/ThumbPosition already snapped Following to bottom.
                if (_state == LogScrollFollowState.Following && IsWithinStickyBottom(clamped))
                {
                    return;
                }

                OnUserScrollVerticalTo(clamped, isDraggingThumb: false);
            }

            return;
        }

        if (finalOffsetY is { } finalTarget)
        {
            var previous = VerticalOffset;
            var clamped = ClampVertical(finalTarget);
            VerticalOffset = clamped;
            if (clamped < previous - BottomEpsilon && !IsWithinStickyBottom(clamped))
            {
                _relockArmedDuringDrag = false;
            }
        }

        _isDraggingThumb = false;
        if (_state == LogScrollFollowState.Anchored && (_relockArmedDuringDrag || IsWithinStickyBottom(VerticalOffset)))
        {
            _relockArmedDuringDrag = false;
            SetState(LogScrollFollowState.Following);
            VerticalOffset = MaxVerticalOffset;
        }
        else
        {
            _relockArmedDuringDrag = false;
        }
    }

    public void ScrollToTop()
    {
        VerticalOffset = 0.0;
        if (_state == LogScrollFollowState.Following && MaxVerticalOffset > 0.0)
        {
            SetState(LogScrollFollowState.Anchored);
        }
    }

    public void ScrollRowIntoView(double rowTopY, double rowHeight)
    {
        Anchor();
        if (ViewportHeight <= 0.0)
        {
            return;
        }

        var rowBottomY = rowTopY + rowHeight;
        if (rowTopY < VerticalOffset)
        {
            VerticalOffset = ClampVertical(rowTopY - Math.Min(36.0, ViewportHeight * 0.15));
        }
        else if (rowBottomY > VerticalOffset + ViewportHeight - BottomInset)
        {
            VerticalOffset = ClampVertical(rowBottomY - ViewportHeight + BottomInset + Math.Min(36.0, ViewportHeight * 0.15));
        }
    }

    public void Reset()
    {
        TotalContentHeight = 0.0;
        MaxContentWidth = 0.0;
        VerticalOffset = 0.0;
        HorizontalOffset = 0.0;
        _isDraggingThumb = false;
        _relockArmedDuringDrag = false;
        if (_state == LogScrollFollowState.Anchored)
        {
            SetState(LogScrollFollowState.Following);
        }
    }

    private bool IsWithinStickyBottom(double offsetY) =>
        MaxVerticalOffset - offsetY <= _stickyThreshold;

    private double ClampVertical(double value) =>
        Math.Clamp(value, 0.0, MaxVerticalOffset);

    private double ClampHorizontal(double value) =>
        Math.Clamp(value, 0.0, MaxHorizontalOffset);

    private void SetState(LogScrollFollowState next)
    {
        if (_state != next)
        {
            _state = next;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
