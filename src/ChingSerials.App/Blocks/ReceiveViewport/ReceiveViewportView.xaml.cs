using System.ComponentModel;
using ChingSerials.App.Controls;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportView : UserControl
{
    private const double StickyThresholdLineFactor = 2.5;

    private readonly IMessenger _messenger;
    private readonly AutoScrollController _autoScroll;
    private readonly PointerEventHandler _zoomWheelHandler;
    private RenderedFrameItem? _hoveredItem;

    public ReceiveViewportView(ReceiveViewportViewModel viewModel, IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(messenger);

        ViewModel = viewModel;
        _messenger = messenger;
        InitializeComponent();

        // Lifetime is bound to this view: the controller only subscribes to FramesScrollView.
        _autoScroll = new AutoScrollController(FramesScrollView);
        _autoScroll.StateChanged += OnScrollFollowStateChanged;
        _zoomWheelHandler = OnScrollViewPointerWheelChanged;
        ApplyViewportMetrics(ViewModel.ViewportFontSize, ViewModel.ViewportFontFamily);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public ReceiveViewportViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _autoScroll.Attach();
        FramesScrollView.AddHandler(UIElement.PointerWheelChangedEvent, _zoomWheelHandler, handledEventsToo: true);
        ViewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
        ViewModel.PinToBottomRequested += OnPinToBottomRequested;
        ViewModel.ScrollToIndexRequested += OnScrollToIndexRequested;
        ViewModel.FocusSearchBoxRequested += OnFocusSearchBoxRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        _autoScroll.SetFrozen(ViewModel.IsScrollPaused);
        ViewModel.IsAnchored = _autoScroll.State == ScrollFollowState.Anchored;

        if (DispatcherQueue is not null)
        {
            ViewModel.StartBatchPump(DispatcherQueue);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PauseBatchPump();
        FramesScrollView.RemoveHandler(UIElement.PointerWheelChangedEvent, _zoomWheelHandler);
        ViewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
        ViewModel.PinToBottomRequested -= OnPinToBottomRequested;
        ViewModel.ScrollToIndexRequested -= OnScrollToIndexRequested;
        ViewModel.FocusSearchBoxRequested -= OnFocusSearchBoxRequested;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _autoScroll.Detach();
        ClearHoveredItem();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ReceiveViewportViewModel.ViewportFontSize) or nameof(ReceiveViewportViewModel.ViewportFontFamily))
        {
            ApplyViewportMetrics(ViewModel.ViewportFontSize, ViewModel.ViewportFontFamily);
        }
        else if (e.PropertyName == nameof(ReceiveViewportViewModel.IsScrollPaused))
        {
            _autoScroll.SetFrozen(ViewModel.IsScrollPaused);
        }
    }

    private void OnScrollToBottomRequested(object? sender, ContentAppendedEventArgs e)
    {
        _autoScroll.NotifyContentAppended(e.LayoutShiftExpected);
    }

    private void OnPinToBottomRequested(object? sender, ContentAppendedEventArgs e)
    {
        // Never call FramesRepeater.GetOrCreateElement(lastIndex) before scrolling: without an
        // immediate StartBringIntoView(), ItemsRepeater pins the tail as RecommendedAnchorIndex
        // while the ScrollView is still scrolled up, causing StackLayout to clear the visible
        // range and realize backward across the entire gap (stalling the UI and drifting layout
        // bounds so scrolling back up shows blank space). Let ScrollView.ScrollTo move the viewport
        // first; EffectiveViewportChanged realizes the tail on demand and ScrollView.ExtentChanged
        // re-pins if the measured extent adjusts.
        _autoScroll.RequestPin(e.LayoutShiftExpected);
    }

    private void OnScrollToIndexRequested(object? sender, int index)
    {
        if (index < 0 || index >= ViewModel.Items.Count)
        {
            return;
        }

        _autoScroll.Anchor();
        var element = FramesRepeater.GetOrCreateElement(index);
        element?.StartBringIntoView();
    }

    private void OnFocusSearchBoxRequested(object? sender, EventArgs e)
    {
        SearchQueryBox.Focus(FocusState.Programmatic);
        SearchQueryBox.SelectAll();
    }

    private void OnScrollFollowStateChanged(object? sender, EventArgs e) =>
        ViewModel.IsAnchored = _autoScroll.State == ScrollFollowState.Anchored;

    private void ApplyViewportMetrics(double fontSize, string fontFamily)
    {
        FramesScrollView.FontSize = fontSize;
        FramesScrollView.FontFamily = ViewportFontResolver.CreateFontFamily(fontFamily);
        _autoScroll.StickyThreshold = fontSize * StickyThresholdLineFactor;
    }

    private void OnOpenFontSettingsClicked(object sender, RoutedEventArgs e)
    {
        ViewportFontFlyout.Hide();
        ViewModel.OpenFontSettings();
    }

    private void OnScrollViewPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrlDown)
        {
            return;
        }

        var delta = e.GetCurrentPoint(FramesScrollView).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            e.Handled = true;
            _messenger.Send(new ZoomViewportMessage(delta > 0 ? 1.0 : -1.0));
        }
    }

    private void OnViewportPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrlDown)
        {
            return;
        }

        if (e.Key == VirtualKey.C && ViewModel.CopySelectedRows())
        {
            e.Handled = true;
        }
        else if (e.Key is VirtualKey.Add or (VirtualKey)187)
        {
            e.Handled = true;
            _messenger.Send(new ZoomViewportMessage(1.0));
        }
        else if (e.Key is VirtualKey.Subtract or (VirtualKey)189)
        {
            e.Handled = true;
            _messenger.Send(new ZoomViewportMessage(-1.0));
        }
        else if (e.Key is VirtualKey.Number0 or VirtualKey.NumberPad0)
        {
            e.Handled = true;
            _messenger.Send(new ZoomViewportMessage(0, Reset: true));
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            ViewModel.CloseSearch();
        }
        else if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (shiftDown)
            {
                ViewModel.FindPreviousMatch();
            }
            else
            {
                ViewModel.FindNextMatch();
            }
        }
    }

    private void OnRowPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RenderedFrameItem item })
        {
            var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            ViewModel.ToggleRowSelection(item, multiSelect: ctrlDown);
        }
    }

    private void OnRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RenderedFrameItem item })
        {
            if (!ReferenceEquals(_hoveredItem, item))
            {
                ClearHoveredItem();
                _hoveredItem = item;
            }

            item.IsHovered = true;
        }
    }

    private void OnRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        // Exited also bubbles when moving onto a child (the copy button); keep the row hovered
        // while the pointer is still inside its bounds.
        if (sender is FrameworkElement { DataContext: RenderedFrameItem item } row)
        {
            var inside = IsPointerInside(row, e);
            item.IsHovered = inside;
            if (!inside && ReferenceEquals(_hoveredItem, item))
            {
                _hoveredItem = null;
            }
        }
    }

    private void OnScrollViewPointerExited(object sender, PointerRoutedEventArgs e) =>
        ClearHoveredItem();

    private void OnFramesRepeaterElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is FrameworkElement { DataContext: RenderedFrameItem item })
        {
            item.IsHovered = false;
            if (ReferenceEquals(_hoveredItem, item))
            {
                _hoveredItem = null;
            }
        }
    }

    private void ClearHoveredItem()
    {
        if (_hoveredItem is not null)
        {
            _hoveredItem.IsHovered = false;
            _hoveredItem = null;
        }
    }

    private void OnRowCopyGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RenderedFrameItem item })
        {
            item.IsActionFocused = true;
        }
    }

    private void OnRowCopyLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RenderedFrameItem item })
        {
            item.IsActionFocused = false;
        }
    }

    private static bool IsPointerInside(FrameworkElement element, RoutedEventArgs e)
    {
        if (e is not PointerRoutedEventArgs pointerArgs)
        {
            return false;
        }

        var position = pointerArgs.GetCurrentPoint(element).Position;
        return position.X >= 0
            && position.Y >= 0
            && position.X <= element.ActualWidth
            && position.Y <= element.ActualHeight;
    }

    private void OnCopyRowClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RenderedFrameItem item })
        {
            ViewModel.CopyRow(item);
        }
    }
}
