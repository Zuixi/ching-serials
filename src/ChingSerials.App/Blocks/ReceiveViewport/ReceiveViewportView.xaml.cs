using System.ComponentModel;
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
    private const double BottomStickyThreshold = 24.0;
    private readonly IMessenger _messenger;
    private bool _scrollToBottomQueued;

    public ReceiveViewportView(ReceiveViewportViewModel viewModel, IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(messenger);

        ViewModel = viewModel;
        _messenger = messenger;
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public ReceiveViewportViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
        ViewModel.ScrollToIndexRequested += OnScrollToIndexRequested;
        ViewModel.FocusSearchBoxRequested += OnFocusSearchBoxRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        FramesScrollViewer.FontSize = ViewModel.ViewportFontSize;

        if (DispatcherQueue is not null)
        {
            ViewModel.StartBatchPump(DispatcherQueue);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
        ViewModel.ScrollToIndexRequested -= OnScrollToIndexRequested;
        ViewModel.FocusSearchBoxRequested -= OnFocusSearchBoxRequested;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReceiveViewportViewModel.ViewportFontSize))
        {
            FramesScrollViewer.FontSize = ViewModel.ViewportFontSize;
        }
    }

    private void OnScrollToBottomRequested(object? sender, EventArgs e)
    {
        if (_scrollToBottomQueued)
        {
            return;
        }

        _scrollToBottomQueued = true;
        // Coalesce onto low-priority UI pass so WinUI completes layout naturally without 30 Hz forced UpdateLayout().
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _scrollToBottomQueued = false;
            if (!ViewModel.IsScrollPaused && !ViewModel.IsUserScrolledUp)
            {
                FramesScrollViewer.ChangeView(null, FramesScrollViewer.ScrollableHeight, null, disableAnimation: true);
            }
        }))
        {
            _scrollToBottomQueued = false;
        }
    }

    private void OnScrollToIndexRequested(object? sender, int index)
    {
        if (index < 0 || index >= ViewModel.Items.Count)
        {
            return;
        }

        var element = FramesRepeater.GetOrCreateElement(index);
        element?.StartBringIntoView();
    }

    private void OnFocusSearchBoxRequested(object? sender, EventArgs e)
    {
        SearchQueryBox.Focus(FocusState.Programmatic);
        SearchQueryBox.SelectAll();
    }

    private void OnScrollViewerViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        var distanceFromBottom = FramesScrollViewer.ScrollableHeight - FramesScrollViewer.VerticalOffset;
        ViewModel.NotifyUserScrollPosition(distanceFromBottom <= BottomStickyThreshold);
    }

    private void OnScrollViewerPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrlDown)
        {
            return;
        }

        var delta = e.GetCurrentPoint(FramesScrollViewer).Properties.MouseWheelDelta;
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

    private void OnCopyRowClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RenderedFrameItem item })
        {
            ViewModel.CopyRow(item);
        }
    }
}
