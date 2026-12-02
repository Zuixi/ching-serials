using System.ComponentModel;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace ChingSerials.App.Shell;

public sealed partial class WorkbenchHost : UserControl
{
    private const double OverlayThreshold = 900;
    private const double MinShelfWidth = 240;
    private const double MaxShelfWidth = 560;
    private const double DefaultShelfWidth = 320;
    private const double MaxOverlayShelfWidth = 520;
    private const double MinOverlayScrimWidth = 120;
    private const double MinViewportWidth = 440;
    private const double ShelfSizerWidth = 10;

    private double _preferredDockedWidth = DefaultShelfWidth;
    private double _overlayShelfWidth = DefaultShelfWidth;
    private bool _isOverlayMode;

    public WorkbenchHost()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<WorkbenchHostViewModel>();
        InitializeComponent();

        // VirtualKey has no named OemComma member in WinRT XAML, so register Ctrl+, in code-behind.
        var settingsAccelerator = new KeyboardAccelerator
        {
            Key = (VirtualKey)188,
            Modifiers = VirtualKeyModifiers.Control,
        };
        settingsAccelerator.Invoked += OnToggleSettingsAccelerator;
        RootLayout.KeyboardAccelerators.Add(settingsAccelerator);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public WorkbenchHostViewModel ViewModel { get; }

    public void InitializeAfterSettingsLoaded(AppSettings settings)
    {
        ConnectionBar.ViewModel.InitializeFromSettings(settings);
        ViewModel.ApplySavedLayout(settings);
        _preferredDockedWidth = Math.Clamp(ViewModel.ToolShelfWidth, MinShelfWidth, MaxShelfWidth);
        UpdateShelfLayout();
    }

    private void OnToolShelfToggleRequested(object? sender, EventArgs e) =>
        ViewModel.ToggleToolShelf();

    private void OnToolPanelTabClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string panelId })
        {
            ViewModel.SelectToolPanel(panelId);
        }
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateShelfLayout();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateShelfLayout();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkbenchHostViewModel.IsToolShelfOpen))
        {
            return;
        }

        if (DispatcherQueue is null || DispatcherQueue.HasThreadAccess)
        {
            UpdateShelfLayout();
        }
        else
        {
            DispatcherQueue.TryEnqueue(UpdateShelfLayout);
        }
    }

    private void OnShelfScrimTapped(object sender, TappedRoutedEventArgs e) =>
        ViewModel.ToggleToolShelf();

    private void OnToolShelfSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Docked width changes from layout clamping must not touch the preference.
        // Overlay width stays in memory only.
        if (!ViewModel.IsToolShelfOpen || !_isOverlayMode || e.NewSize.Width < MinShelfWidth)
        {
            return;
        }

        _overlayShelfWidth = Math.Clamp(e.NewSize.Width, MinShelfWidth, MaxOverlayShelfWidth);
    }

    private void OnShelfResizeCompleted(object? sender, EventArgs e)
    {
        if (_isOverlayMode || !ViewModel.IsToolShelfOpen)
        {
            return;
        }

        // Width is already the sizer's applied value. Keyboard steps raise this
        // before SizeChanged, so do not read a field that only SizeChanged updates.
        var requested = ToolShelfContainer.Width;
        if (!double.IsFinite(requested))
        {
            return;
        }

        _preferredDockedWidth = Math.Clamp(requested, MinShelfWidth, MaxShelfWidth);
        ViewModel.CommitToolShelfWidth(_preferredDockedWidth);
    }

    private void OnShelfResetRequested(object? sender, EventArgs e)
    {
        if (!ViewModel.IsToolShelfOpen)
        {
            return;
        }

        if (_isOverlayMode)
        {
            _overlayShelfWidth = DefaultShelfWidth;
            UpdateShelfLayout();
            return;
        }

        _preferredDockedWidth = DefaultShelfWidth;
        UpdateShelfLayout();
        ViewModel.CommitToolShelfWidth(_preferredDockedWidth);
    }

    private void UpdateShelfLayout()
    {
        var width = ActualWidth;
        if (width <= 0)
        {
            return;
        }

        var isOpen = ViewModel.IsToolShelfOpen;
        var isOverlay = width < OverlayThreshold;

        ToolShelfContainer.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
        ShelfSizer.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
        ShelfScrim.Visibility = isOpen && isOverlay ? Visibility.Visible : Visibility.Collapsed;

        if (isOverlay)
        {
            var maxOverlayWidth = Math.Max(
                MinShelfWidth,
                Math.Min(MaxOverlayShelfWidth, width - MinOverlayScrimWidth - ShelfSizerWidth));
            var defaultOverlayWidth = Math.Clamp(
                width - MinViewportWidth,
                MinShelfWidth,
                Math.Min(DefaultShelfWidth, maxOverlayWidth));
            _overlayShelfWidth = _isOverlayMode
                ? Math.Clamp(_overlayShelfWidth, MinShelfWidth, maxOverlayWidth)
                : defaultOverlayWidth;

            Grid.SetColumnSpan(ReceiveViewport, 3);
            ToolShelfContainer.MinWidth = MinShelfWidth;
            ToolShelfContainer.MaxWidth = maxOverlayWidth;
            ToolShelfContainer.Width = _overlayShelfWidth;
            ShelfSizer.BorderThickness = new Thickness(1, 1, 0, 1);
            ShelfSizer.CornerRadius = new CornerRadius(8, 0, 0, 8);
            ToolShelfContainer.BorderThickness = new Thickness(0, 1, 1, 1);
            ToolShelfContainer.CornerRadius = new CornerRadius(0);
        }
        else
        {
            var maxDockedWidth = Math.Max(
                MinShelfWidth,
                Math.Min(MaxShelfWidth, width - MinViewportWidth - ShelfSizerWidth));
            var effectiveDockedWidth = Math.Clamp(_preferredDockedWidth, MinShelfWidth, maxDockedWidth);

            Grid.SetColumnSpan(ReceiveViewport, 1);
            ToolShelfContainer.MinWidth = MinShelfWidth;
            ToolShelfContainer.MaxWidth = maxDockedWidth;
            ToolShelfContainer.Width = effectiveDockedWidth;
            ShelfSizer.BorderThickness = new Thickness(1, 0, 0, 0);
            ShelfSizer.CornerRadius = new CornerRadius(0);
            ToolShelfContainer.BorderThickness = new Thickness(0);
            ToolShelfContainer.CornerRadius = new CornerRadius(0);
        }

        _isOverlayMode = isOverlay;
    }

    private void OnToggleSettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.ToggleSettings();
    }

    // XAML compiler emits `this.Handler` for KeyboardAccelerator.Invoked, so these cannot be static.
#pragma warning disable CA1822
    private void OnToggleConnectAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        WeakReferenceMessenger.Default.Send(new ToggleConnectMessage());
    }

    private void OnFocusPortPickerAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        WeakReferenceMessenger.Default.Send(new FocusPortPickerMessage());
    }

    private void OnClearViewportAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        WeakReferenceMessenger.Default.Send(new ClearViewportMessage());
    }

    private void OnFocusSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        WeakReferenceMessenger.Default.Send(new FocusSearchMessage());
    }

    private void OnTogglePauseAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        WeakReferenceMessenger.Default.Send(new TogglePauseScrollMessage());
    }

    private void OnFocusSendComposerAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        WeakReferenceMessenger.Default.Send(new FocusSendComposerMessage());
    }

    private void OnQuickSlotAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var slot = sender.Key switch
        {
            VirtualKey.Number1 => 1,
            VirtualKey.Number2 => 2,
            VirtualKey.Number3 => 3,
            VirtualKey.Number4 => 4,
            VirtualKey.Number5 => 5,
            VirtualKey.Number6 => 6,
            VirtualKey.Number7 => 7,
            VirtualKey.Number8 => 8,
            VirtualKey.Number9 => 9,
            _ => 0,
        };

        if (slot > 0)
        {
            args.Handled = true;
            WeakReferenceMessenger.Default.Send(new TriggerQuickCommandSlotMessage(slot));
        }
    }
#pragma warning restore CA1822
}
