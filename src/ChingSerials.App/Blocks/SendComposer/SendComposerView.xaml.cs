using System.ComponentModel;
using ChingSerials.App.Services;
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
    private readonly IMessenger _messenger;

    public SendComposerView(SendComposerViewModel viewModel, IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(messenger);

        ViewModel = viewModel;
        _messenger = messenger;
        InitializeComponent();
        ApplyInputFontFamily(ViewModel.InputFontFamilySource);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public SendComposerViewModel ViewModel { get; }

    public void Receive(FocusSendComposerMessage message)
    {
        ComposerInputBox.Focus(FocusState.Programmatic);
        ComposerInputBox.SelectionStart = ComposerInputBox.Text.Length;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_messenger.IsRegistered<FocusSendComposerMessage>(this))
        {
            _messenger.Register(this);
        }

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyInputFontFamily(ViewModel.InputFontFamilySource);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _messenger.UnregisterAll(this);
    }

    private void OnComposerInputGotFocus(object sender, RoutedEventArgs e) =>
        ComposerFocusBorder.Visibility = Visibility.Visible;

    private void OnComposerInputLostFocus(object sender, RoutedEventArgs e) =>
        ComposerFocusBorder.Visibility = Visibility.Collapsed;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SendComposerViewModel.InputFontFamilySource))
        {
            ApplyInputFontFamily(ViewModel.InputFontFamilySource);
        }
    }

    private void ApplyInputFontFamily(string fontFamilySource) =>
        ComposerInputBox.FontFamily = ViewportFontResolver.CreateFontFamily(fontFamilySource);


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
                if (ViewModel.CanSend && !ViewModel.IsSendInFlight)
                {
                    ViewModel.SendAsync().Forget();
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
