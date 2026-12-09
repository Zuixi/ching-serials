using System.ComponentModel;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using ChingSerials.App.Shell;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportView : UserControl, IDisposable
{
    private readonly IMessenger _messenger;
    private bool _handlersAttached;
    private bool _disposed;

    public ReceiveViewportView(ReceiveViewportViewModel viewModel, IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(messenger);

        ViewModel = viewModel;
        _messenger = messenger;
        InitializeComponent();

        LogCanvas.BindBuffer(ViewModel.Frames);
        SyncCanvasConfiguration();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public ReceiveViewportViewModel ViewModel { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachHandlers();

        if (DispatcherQueue is null || DispatcherQueue.HasThreadAccess)
        {
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
        }

        LogCanvas.Dispose();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!_handlersAttached)
        {
            _handlersAttached = true;
            ViewModel.FramesAppended += OnFramesAppended;
            ViewModel.BufferReplaced += OnBufferReplaced;
            ViewModel.BufferCleared += OnBufferCleared;
            ViewModel.JumpToBottomRequested += OnJumpToBottomRequested;
            ViewModel.ScrollToIndexRequested += OnScrollToIndexRequested;
            ViewModel.FocusSearchBoxRequested += OnFocusSearchBoxRequested;
            ViewModel.SearchHighlightChanged += OnSearchHighlightChanged;
            ViewModel.DisplayConfigurationChanged += OnDisplayConfigurationChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;

            LogCanvas.FollowStateChanged += OnCanvasFollowStateChanged;
            LogCanvas.ZoomDeltaRequested += OnCanvasZoomDeltaRequested;
            LogCanvas.ZoomResetRequested += OnCanvasZoomResetRequested;
            LogCanvas.CopyTextRequested += OnCanvasCopyTextRequested;
            LogCanvas.CopyRowRequested += OnCanvasCopyRowRequested;
            LogCanvas.ClearRequested += OnCanvasClearRequested;
        }

        SyncCanvasConfiguration();
        LogCanvas.SetFrozen(ViewModel.IsScrollPaused);
        LogCanvas.UpdateSearchState(ViewModel.CompiledSearchFilter, ViewModel.ActiveMatchRowIndex);
        ViewModel.IsAnchored = LogCanvas.FollowState == LogScrollFollowState.Anchored;

        if (DispatcherQueue is not null)
        {
            ViewModel.StartBatchPump(DispatcherQueue);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachHandlers();

    private void DetachHandlers()
    {
        ViewModel.PauseBatchPump();
        if (!_handlersAttached)
        {
            return;
        }

        _handlersAttached = false;
        ViewModel.FramesAppended -= OnFramesAppended;
        ViewModel.BufferReplaced -= OnBufferReplaced;
        ViewModel.BufferCleared -= OnBufferCleared;
        ViewModel.JumpToBottomRequested -= OnJumpToBottomRequested;
        ViewModel.ScrollToIndexRequested -= OnScrollToIndexRequested;
        ViewModel.FocusSearchBoxRequested -= OnFocusSearchBoxRequested;
        ViewModel.SearchHighlightChanged -= OnSearchHighlightChanged;
        ViewModel.DisplayConfigurationChanged -= OnDisplayConfigurationChanged;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        LogCanvas.FollowStateChanged -= OnCanvasFollowStateChanged;
        LogCanvas.ZoomDeltaRequested -= OnCanvasZoomDeltaRequested;
        LogCanvas.ZoomResetRequested -= OnCanvasZoomResetRequested;
        LogCanvas.CopyTextRequested -= OnCanvasCopyTextRequested;
        LogCanvas.CopyRowRequested -= OnCanvasCopyRowRequested;
        LogCanvas.ClearRequested -= OnCanvasClearRequested;
    }

    private void OnDisplayConfigurationChanged(object? sender, EventArgs e) =>
        SyncCanvasConfiguration();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReceiveViewportViewModel.IsScrollPaused))
        {
            LogCanvas.SetFrozen(ViewModel.IsScrollPaused);
        }
    }

    private void SyncCanvasConfiguration()
    {
        var (aliasA, aliasB) = ViewModel.GetChannelAliasesForRender();
        LogCanvas.UpdateDisplayConfiguration(
            fontSize: ViewModel.ViewportFontSize,
            fontFamily: ViewModel.ViewportFontFamily,
            showTimestamps: ViewModel.ShowTimestamps,
            isBusMonitor: ViewModel.IsBusMonitor,
            wrapsPayload: ViewModel.WrapsPayload,
            channelAAlias: aliasA,
            channelBAlias: aliasB);
    }

    private void OnFramesAppended(object? sender, (int AddedCount, int EvictedCount) delta) =>
        LogCanvas.NotifyFramesAppended(delta.AddedCount, delta.EvictedCount);

    private void OnBufferReplaced(object? sender, bool clearSelection)
    {
        SyncCanvasConfiguration();
        LogCanvas.NotifyBufferReplaced(clearSelection);
    }

    private void OnBufferCleared(object? sender, EventArgs e) =>
        LogCanvas.NotifyBufferCleared();

    private void OnCopyVisibleClicked(object sender, RoutedEventArgs e) =>
        FlashCopyIconAsync().Forget();

    private async Task FlashCopyIconAsync()
    {
        CopyVisibleIcon.Glyph = "\uE73E";
        await Task.Delay(700);
        if (IsLoaded)
        {
            CopyVisibleIcon.Glyph = "\uE8C8";
        }
    }

    private void OnJumpToBottomRequested(object? sender, EventArgs e) =>
        LogCanvas.JumpToBottom();

    private void OnScrollToIndexRequested(object? sender, int index) =>
        LogCanvas.ScrollToRowIndex(index);

    private void OnSearchHighlightChanged(object? sender, EventArgs e) =>
        LogCanvas.UpdateSearchState(ViewModel.CompiledSearchFilter, ViewModel.ActiveMatchRowIndex);

    private void OnFocusSearchBoxRequested(object? sender, EventArgs e)
    {
        SearchQueryBox.Focus(FocusState.Programmatic);
        SearchQueryBox.SelectAll();
    }

    private void OnCanvasFollowStateChanged(object? sender, EventArgs e) =>
        ViewModel.IsAnchored = LogCanvas.FollowState == LogScrollFollowState.Anchored;

    private void OnCanvasZoomDeltaRequested(object? sender, double delta) =>
        _messenger.Send(new ZoomViewportMessage(delta));

    private void OnCanvasZoomResetRequested(object? sender, EventArgs e) =>
        _messenger.Send(new ZoomViewportMessage(0, Reset: true));

    private void OnCanvasCopyTextRequested(object? sender, string text) =>
        ViewModel.CopyTextToClipboard(text);

    private void OnCanvasCopyRowRequested(object? sender, RenderedFrameItem item) =>
        ViewModel.CopyRow(item);

    private void OnCanvasClearRequested(object? sender, EventArgs e) =>
        ViewModel.ClearViewport();

    private void OnOpenFontSettingsClicked(object sender, RoutedEventArgs e)
    {
        ViewportFontFlyout.Hide();
        ViewModel.OpenFontSettings();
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
}
