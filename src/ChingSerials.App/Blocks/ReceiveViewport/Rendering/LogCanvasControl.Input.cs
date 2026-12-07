using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using UiDispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

public sealed partial class LogCanvasControl
{
    private const long DoubleClickMaxIntervalMs = 500;
    private const double DoubleClickMaxDistanceDip = 5.0;

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(InputSurface);
        var props = point.Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        Focus(FocusState.Pointer);

        if (_buffer.IsEmpty)
        {
            return;
        }

        var pos = point.Position;
        var hit = HitTestSurfacePoint(pos);
        if (hit is null)
        {
            return;
        }

        var (item, charOffset, payloadLocalX, isGutter) = hit.Value;
        var shiftDown = IsKeyDown(VirtualKey.Shift);
        var altDown = IsKeyDown(VirtualKey.Menu);

        // Anchor sticky auto-scroll while pointer is held down so live incoming data cannot yank
        // rows under the cursor; a plain click without selection resumes Following on release.
        _wasFollowingBeforePointerPress = _scroll.IsFollowing;
        _pointerPressDidDragScroll = false;
        _scroll.OnUserDragSelectionStarted();

        if (isGutter)
        {
            _clickStreak = 1;
            _selection.BeginFullRowSelection(item.SequenceId, extendRange: shiftDown);
        }
        else if (altDown)
        {
            _clickStreak = 1;
            _selection.BeginColumnSelection(item.SequenceId, payloadLocalX);
        }
        else if (shiftDown && _selection.Kind != LogSelectionKind.None)
        {
            _clickStreak = 1;
            _selection.ExtendStreamSelection(new LogTextPoint(item.SequenceId, charOffset), item.PlainText);
        }
        else
        {
            var nowMs = Environment.TickCount64;
            var withinTime = nowMs - _lastClickTimestampMs <= DoubleClickMaxIntervalMs;
            var withinDist = Math.Abs(pos.X - _lastClickPoint.X) <= DoubleClickMaxDistanceDip
                && Math.Abs(pos.Y - _lastClickPoint.Y) <= DoubleClickMaxDistanceDip;

            _clickStreak = withinTime && withinDist ? (_clickStreak % 3) + 1 : 1;
            _lastClickTimestampMs = nowMs;
            _lastClickPoint = pos;

            if (_clickStreak == 2)
            {
                _selection.SelectWordAt(item.SequenceId, item.PlainText, charOffset);
            }
            else if (_clickStreak == 3)
            {
                _selection.SelectLineAt(item.SequenceId, item.PlainText);
            }
            else
            {
                _selection.BeginStreamSelection(new LogTextPoint(item.SequenceId, charOffset));
            }
        }

        _isPointerSelecting = true;
        _lastDragPoint = pos;
        InputSurface.CapturePointer(e.Pointer);
        e.Handled = true;
        RequestRender();
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(InputSurface).Position;

        if (_isPointerSelecting)
        {
            _lastDragPoint = pos;
            UpdateDragSelectionAt(pos);
            UpdateDragAutoScrollTimer(pos);
            e.Handled = true;
            return;
        }

        UpdateHoverAt(pos);
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerSelecting)
        {
            return;
        }

        var pos = e.GetCurrentPoint(InputSurface).Position;
        UpdateDragSelectionAt(pos);
        EndPointerSelection(e.Pointer);
        e.Handled = true;
    }

    private void OnSurfacePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_isPointerSelecting)
        {
            EndPointerSelection(e.Pointer);
        }
    }

    private void OnSurfacePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isPointerSelecting = false;
        _wasFollowingBeforePointerPress = false;
        _pointerPressDidDragScroll = false;
        _dragScrollTimer?.Stop();
    }

    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_isPointerSelecting)
        {
            return;
        }

        var pos = e.GetCurrentPoint(SurfaceHost).Position;
        var insideHost = pos.X >= 0 && pos.Y >= 0 && pos.X <= SurfaceHost.ActualWidth && pos.Y <= SurfaceHost.ActualHeight;
        if (!insideHost)
        {
            ClearHoverState();
        }
    }

    private void OnSurfacePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(InputSurface).Properties;
        var delta = props.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        if (IsKeyDown(VirtualKey.Control))
        {
            e.Handled = true;
            ZoomDeltaRequested?.Invoke(this, delta > 0 ? 1.0 : -1.0);
            return;
        }

        var isHorizontal = props.IsHorizontalMouseWheel || (!_wrapsPayload && IsKeyDown(VirtualKey.Shift));
        if (isHorizontal)
        {
            if (!_wrapsPayload)
            {
                var stepX = -(delta / 120.0) * Math.Max(36.0, _metrics.CharAdvance * 6.0);
                _scroll.OnUserWheelHorizontal(stepX);
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
            }

            return;
        }

        var linesPerNotch = 3.0;
        var stepY = -(delta / 120.0) * (_metrics.LineHeight + _metrics.RowVerticalPadding) * linesPerNotch;
        _scroll.OnUserWheelVertical(stepY);
        SyncScrollBars();
        UpdateHoverCopyOverlay();
        RequestRender();
        e.Handled = true;
    }

    private void OnSurfaceRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        // ContextFlyout opens automatically via Border.ContextFlyout; preserve any active selection.
    }

    private void OnContextMenuOpening(object? sender, object e)
    {
        var hasSelection = _selection.HasSelection;
        ContextCopyItem.IsEnabled = hasSelection;
        ContextCopyMetaItem.IsEnabled = hasSelection;
        ContextSelectAllItem.IsEnabled = !_buffer.IsEmpty;
        ContextClearItem.IsEnabled = !_buffer.IsEmpty;
    }

    private void OnContextCopyClicked(object sender, RoutedEventArgs e) =>
        CopySelection(includeMetadata: false, showTimestampsForFullRows: _showTimestamps);

    private void OnContextCopyWithMetadataClicked(object sender, RoutedEventArgs e) =>
        CopySelection(includeMetadata: true, showTimestampsForFullRows: true);

    private void OnContextSelectAllClicked(object sender, RoutedEventArgs e) => SelectAll();

    private void OnContextClearClicked(object sender, RoutedEventArgs e) =>
        ClearRequested?.Invoke(this, EventArgs.Empty);

    private void OnControlPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrlDown = IsKeyDown(VirtualKey.Control);
        var shiftDown = IsKeyDown(VirtualKey.Shift);

        if (ctrlDown)
        {
            if (e.Key == VirtualKey.C)
            {
                if (CopySelection(includeMetadata: shiftDown, showTimestampsForFullRows: _showTimestamps))
                {
                    e.Handled = true;
                }

                return;
            }

            if (e.Key == VirtualKey.A && !_buffer.IsEmpty)
            {
                SelectAll();
                e.Handled = true;
                return;
            }

            if (e.Key is VirtualKey.Add or (VirtualKey)187)
            {
                ZoomDeltaRequested?.Invoke(this, 1.0);
                e.Handled = true;
                return;
            }

            if (e.Key is VirtualKey.Subtract or (VirtualKey)189)
            {
                ZoomDeltaRequested?.Invoke(this, -1.0);
                e.Handled = true;
                return;
            }

            if (e.Key is VirtualKey.Number0 or VirtualKey.NumberPad0)
            {
                ZoomResetRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;
            }

            if (e.Key == VirtualKey.Home)
            {
                _scroll.ScrollToTop();
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                return;
            }

            if (e.Key == VirtualKey.End)
            {
                _scroll.JumpToBottom();
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                return;
            }

            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Escape when _selection.HasSelection:
                ClearSelection();
                e.Handled = true;
                break;

            case VirtualKey.Up:
                _scroll.OnUserWheelVertical(-(_metrics.LineHeight + _metrics.RowVerticalPadding));
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                break;

            case VirtualKey.Down:
                _scroll.OnUserWheelVertical(_metrics.LineHeight + _metrics.RowVerticalPadding);
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                break;

            case VirtualKey.PageUp:
                _scroll.OnUserWheelVertical(-Math.Max(48.0, _scroll.ViewportHeight * 0.85));
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                break;

            case VirtualKey.PageDown:
                _scroll.OnUserWheelVertical(Math.Max(48.0, _scroll.ViewportHeight * 0.85));
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                break;

            case VirtualKey.Home:
                _scroll.ScrollToTop();
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                break;

            case VirtualKey.End:
                _scroll.JumpToBottom();
                SyncScrollBars();
                RequestRender();
                e.Handled = true;
                break;
        }
    }

    private void OnDragScrollTimerTick(UiDispatcherQueueTimer sender, object args)
    {
        if (!_isPointerSelecting || !_isLoaded || _isDisposed)
        {
            _dragScrollTimer?.Stop();
            return;
        }

        var height = SurfaceHost.ActualHeight;
        var width = SurfaceHost.ActualWidth;
        var prevV = _scroll.VerticalOffset;
        var prevH = _scroll.HorizontalOffset;

        if (_lastDragPoint.Y < 0.0)
        {
            var delta = Math.Clamp(_lastDragPoint.Y * 0.45, -72.0, -6.0);
            _scroll.OnUserWheelVertical(delta);
        }
        else if (_lastDragPoint.Y > height)
        {
            var delta = Math.Clamp((_lastDragPoint.Y - height) * 0.45, 6.0, 72.0);
            _scroll.OnUserWheelVertical(delta);
        }

        if (!_wrapsPayload)
        {
            if (_lastDragPoint.X < _metrics.PayloadX)
            {
                var delta = Math.Clamp((_lastDragPoint.X - _metrics.PayloadX) * 0.45, -48.0, -6.0);
                _scroll.OnUserWheelHorizontal(delta);
            }
            else if (_lastDragPoint.X > width)
            {
                var delta = Math.Clamp((_lastDragPoint.X - width) * 0.45, 6.0, 48.0);
                _scroll.OnUserWheelHorizontal(delta);
            }
        }

        var scrolledVertical = Math.Abs(_scroll.VerticalOffset - prevV) > 0.05;
        var scrolled = scrolledVertical
            || Math.Abs(_scroll.HorizontalOffset - prevH) > 0.05;

        if (scrolled)
        {
            if (scrolledVertical)
            {
                _pointerPressDidDragScroll = true;
            }

            SyncScrollBars();
            UpdateDragSelectionAt(_lastDragPoint);
            RequestRender();
        }
        else
        {
            _dragScrollTimer?.Stop();
        }
    }

    private void UpdateDragSelectionAt(Point pos)
    {
        if (_buffer.IsEmpty)
        {
            return;
        }

        var hit = HitTestSurfacePoint(pos);
        if (hit is null)
        {
            return;
        }

        var (item, charOffset, payloadLocalX, _) = hit.Value;
        switch (_selection.Kind)
        {
            case LogSelectionKind.FullRows:
                _selection.ExtendFullRowSelection(item.SequenceId);
                break;
            case LogSelectionKind.Column:
                _selection.ExtendColumnSelection(item.SequenceId, payloadLocalX);
                break;
            default:
                _selection.ExtendStreamSelection(new LogTextPoint(item.SequenceId, charOffset), item.PlainText);
                break;
        }

        RequestRender();
    }

    private void UpdateDragAutoScrollTimer(Point pos)
    {
        var outY = pos.Y < 0.0 || pos.Y > SurfaceHost.ActualHeight;
        var outX = !_wrapsPayload && (pos.X < _metrics.PayloadX || pos.X > SurfaceHost.ActualWidth);
        if (outY || outX)
        {
            if (_dragScrollTimer is { IsRunning: false })
            {
                _dragScrollTimer.Start();
            }
        }
        else
        {
            _dragScrollTimer?.Stop();
        }
    }

    private void EndPointerSelection(Pointer pointer)
    {
        var shouldResumeFollowing = _wasFollowingBeforePointerPress
            && !_pointerPressDidDragScroll
            && !_selection.HasSelection
            && _scroll.State == LogScrollFollowState.Anchored;

        _isPointerSelecting = false;
        _wasFollowingBeforePointerPress = false;
        _pointerPressDidDragScroll = false;
        _dragScrollTimer?.Stop();
        InputSurface.ReleasePointerCapture(pointer);

        if (shouldResumeFollowing)
        {
            _scroll.JumpToBottom();
            SyncScrollBars();
            UpdateHoverCopyOverlay();
            RequestRender();
        }

        RaiseSelectionChangedAutomationEvent();
    }

    private void UpdateHoverAt(Point pos)
    {
        if (_buffer.IsEmpty)
        {
            ClearHoverState();
            return;
        }

        var contentY = pos.Y + _scroll.VerticalOffset;
        if (contentY < 0.0 || contentY > _heights.TotalHeight)
        {
            ClearHoverState();
            return;
        }

        var rowIndex = _heights.FindRowAtY(contentY, out _);
        if (rowIndex < 0 || rowIndex >= _buffer.Count)
        {
            ClearHoverState();
            return;
        }

        var hoveredSeq = _buffer[rowIndex].SequenceId;
        var overPayload = !_metrics.IsInGutter(pos.X + _scroll.HorizontalOffset)
            && pos.X < SurfaceHost.ActualWidth - _metrics.CopyButtonWidth - 8.0;
        ProtectedCursor = overPayload ? _iBeamCursor : null;

        if (_hoveredSequenceId != hoveredSeq)
        {
            _hoveredSequenceId = hoveredSeq;
            UpdateHoverCopyOverlay();
            RequestRender();
        }
    }

    private (RenderedFrameItem Item, int CharOffset, double PayloadLocalX, bool IsGutter)? HitTestSurfacePoint(Point pos)
    {
        if (_buffer.IsEmpty || _heights.Count != _buffer.Count)
        {
            return null;
        }

        var contentY = Math.Clamp(pos.Y + _scroll.VerticalOffset, 0.0, Math.Max(0.0, _heights.TotalHeight - 0.1));
        var rowIndex = _heights.FindRowAtY(contentY, out var rowTopY);
        if (rowIndex < 0 || rowIndex >= _buffer.Count)
        {
            return null;
        }

        var item = _buffer[rowIndex];
        var contentX = pos.X + _scroll.HorizontalOffset;
        var isGutter = _metrics.IsInGutter(contentX);
        var mcpOffset = item.ShowMcpBadge ? _metrics.McpBadgeWidth : 0.0;
        var payloadLocalX = Math.Max(0.0, contentX - _metrics.PayloadX - mcpOffset);
        var rowLocalY = Math.Max(0.0, contentY - rowTopY);

        var charOffset = isGutter
            ? 0
            : _renderer.HitTestPayloadCharOffset(item, _metrics, _palette, payloadLocalX, rowLocalY);

        return (item, charOffset, payloadLocalX, isGutter);
    }

    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
