using ChingSerials.App.Shell;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace ChingSerials.App.Blocks.SendComposer;

public sealed partial class SendComposerView : UserControl, IRecipient<FocusSendComposerMessage>
{
    private const double TrailingInsetDefault = 60;
    private const double TrailingInsetGap = 20;

    private readonly IMessenger _messenger;

    public SendComposerView(SendComposerViewModel viewModel, IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(messenger);

        ViewModel = viewModel;
        _messenger = messenger;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public SendComposerViewModel ViewModel { get; }

    public void Receive(FocusSendComposerMessage message)
    {
        ComposerInputBox.Focus(FocusState.Programmatic);
        ComposerInputBox.SelectionStart = ComposerInputBox.Text.Length;
    }

    // The byte-count / validation chips overlay the input's trailing edge; keep the text caret
    // clear of them by mirroring the widest visible chip into the input's right padding.
    private void OnOverlayChipSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateInputTrailingInset();

    private void UpdateInputTrailingInset()
    {
        var inset = TrailingInsetDefault;
        foreach (var chip in new[] { ByteCountChip, ValidationErrorChip })
        {
            if (chip is { Visibility: Visibility.Visible, ActualWidth: > 0 })
            {
                inset = Math.Max(inset, chip.ActualWidth + TrailingInsetGap);
            }
        }

        ComposerInputBox.Padding = new Thickness(8, 5, inset, 5);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_messenger.IsRegistered<FocusSendComposerMessage>(this))
        {
            _messenger.Register(this);
        }

        UpdateInputTrailingInset();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        _messenger.UnregisterAll(this);


    private void OnInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

        if (e.Key == VirtualKey.Enter && !ctrlDown)
        {
            var shouldSend = ViewModel.EnterSends ? !shiftDown : shiftDown;
            if (shouldSend)
            {
                e.Handled = true;
                if (ViewModel.CanSend)
                {
                    ViewModel.SendCommand.ExecuteAsync(null).Forget();
                }
            }

            return;
        }

        if (!ctrlDown && !shiftDown && e.Key is VirtualKey.Up or VirtualKey.Down)
        {
            var isSingleLine = !ComposerInputBox.Text.Contains('\r', StringComparison.Ordinal)
                && !ComposerInputBox.Text.Contains('\n', StringComparison.Ordinal);
            if (isSingleLine)
            {
                e.Handled = true;
                ViewModel.NavigateHistory(older: e.Key == VirtualKey.Up);
                ComposerInputBox.SelectionStart = ComposerInputBox.Text.Length;
            }
        }
    }

    private void OnHistoryItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SendHistoryItemViewModel item)
        {
            ViewModel.SelectHistoryItem(item);
            HistoryFlyout.Hide();
            ComposerInputBox.Focus(FocusState.Programmatic);
            ComposerInputBox.SelectionStart = ComposerInputBox.Text.Length;
        }
    }

    private void OnPinHistoryItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SendHistoryItemViewModel item })
        {
            ViewModel.TogglePinHistoryItemCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnDeleteHistoryItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SendHistoryItemViewModel item })
        {
            ViewModel.DeleteHistoryItemCommand.ExecuteAsync(item).Forget();
        }
    }
}
