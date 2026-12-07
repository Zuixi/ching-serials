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
using UiDispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace ChingSerials.App.Blocks.SendComposer;

public sealed partial class SendComposerView : UserControl, IRecipient<FocusSendComposerMessage>
{
    private const double InputPaddingLeft = 8;
    private const double InputPaddingVertical = 5;
    private const double InputBorderHorizontalAllowance = 2;
    private const double TrailingInsetDefault = 60;
    private const double TrailingInsetGap = 20;
    private const double MinComposerTextAreaWidth = 48;
    private const double InsetEpsilon = 1.0;

    private readonly IMessenger _messenger;
    private double _lastInputWidth;
    private bool _trailingInsetUpdateQueued;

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

    // The byte-count / validation chips overlay the input's trailing edge; keep the text caret
    // clear of them by mirroring the widest visible chip into the input's right padding.
    // Deferring off SizeChanged prevents synchronous sibling padding mutations from looping
    // inside the same XAML Measure/Arrange pass at fractional DPI scales.
    private void OnOverlayChipSizeChanged(object sender, SizeChangedEventArgs e) =>
        ScheduleInputTrailingInsetUpdate();

    private void OnComposerInputSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var roundedWidth = Math.Floor(e.NewSize.Width);
        if (!double.IsFinite(roundedWidth) || roundedWidth <= 0)
        {
            return;
        }

        if (Math.Abs(roundedWidth - _lastInputWidth) < InsetEpsilon)
        {
            return;
        }

        _lastInputWidth = roundedWidth;
        ScheduleInputTrailingInsetUpdate();
    }

    private void ScheduleInputTrailingInsetUpdate()
    {
        if (_trailingInsetUpdateQueued || DispatcherQueue is not { } queue)
        {
            return;
        }

        _trailingInsetUpdateQueued = true;
        if (!queue.TryEnqueue(UiDispatcherQueuePriority.Low, ApplyQueuedInputTrailingInset))
        {
            _trailingInsetUpdateQueued = false;
        }
    }

    private void ApplyQueuedInputTrailingInset()
    {
        _trailingInsetUpdateQueued = false;
        if (!IsLoaded)
        {
            return;
        }

        UpdateInputTrailingInset();
    }

    private void UpdateInputTrailingInset()
    {
        var inset = TrailingInsetDefault;
        if (ByteCountChip is { Visibility: Visibility.Visible, ActualWidth: > 0 })
        {
            inset = Math.Max(inset, Math.Ceiling(ByteCountChip.ActualWidth + TrailingInsetGap));
        }

        if (ValidationErrorChip is { Visibility: Visibility.Visible, ActualWidth: > 0 })
        {
            inset = Math.Max(inset, Math.Ceiling(ValidationErrorChip.ActualWidth + TrailingInsetGap));
        }

        var boxWidth = ComposerInputBox.ActualWidth;
        if (double.IsFinite(boxWidth) && boxWidth > 0)
        {
            var maxInset = Math.Max(
                0,
                Math.Floor(boxWidth - InputPaddingLeft - InputBorderHorizontalAllowance - MinComposerTextAreaWidth));
            inset = Math.Min(inset, maxInset);
        }

        if (Math.Abs(ComposerInputBox.Padding.Right - inset) < InsetEpsilon)
        {
            return;
        }

        ComposerInputBox.Padding = new Thickness(InputPaddingLeft, InputPaddingVertical, inset, InputPaddingVertical);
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
        UpdateInputTrailingInset();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _trailingInsetUpdateQueued = false;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _messenger.UnregisterAll(this);
    }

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
