using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.StatusStrip;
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
    private readonly IMessenger _messenger;
    private readonly ConnectionBarView _connectionBar;

    public WorkbenchHost(IServiceProvider tabServices)
    {
        ArgumentNullException.ThrowIfNull(tabServices);

        _messenger = tabServices.GetRequiredService<IMessenger>();
        ViewModel = tabServices.GetRequiredService<WorkbenchHostViewModel>();
        _connectionBar = tabServices.GetRequiredService<ConnectionBarView>();
        var receiveViewport = tabServices.GetRequiredService<ReceiveViewportView>();
        var sendComposer = tabServices.GetRequiredService<SendComposerView>();
        var statusStrip = tabServices.GetRequiredService<StatusStripView>();

        InitializeComponent();

        _connectionBar.ToolShelfToggleRequested += OnToolShelfToggleRequested;
        ConnectionBarSlot.Content = _connectionBar;
        ReceiveViewportSlot.Content = receiveViewport;
        SendComposerSlot.Content = sendComposer;
        StatusStripSlot.Content = statusStrip;

        // VirtualKey has no named OemComma member in WinRT XAML, so register Ctrl+, in code-behind.
        var settingsAccelerator = new KeyboardAccelerator
        {
            Key = (VirtualKey)188,
            Modifiers = VirtualKeyModifiers.Control,
        };
        settingsAccelerator.Invoked += OnToggleSettingsAccelerator;
        RootLayout.KeyboardAccelerators.Add(settingsAccelerator);
    }

    public WorkbenchHostViewModel ViewModel { get; }

    public void InitializeAfterSettingsLoaded(AppSettings settings)
    {
        _connectionBar.ViewModel.InitializeFromSettings(settings);
        ViewModel.ApplySavedLayout(settings);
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
    {
        if (e.NewSize.Width < 900 && ToolShelfContainer.Width > 280)
        {
            ToolShelfContainer.Width = 280;
        }
    }

    private void OnToggleSettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.ToggleSettings();
    }

    private void OnToggleConnectAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new ToggleConnectMessage());
    }

    private void OnFocusPortPickerAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new FocusPortPickerMessage());
    }

    private void OnClearViewportAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new ClearViewportMessage());
    }

    private void OnFocusSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new FocusSearchMessage());
    }

    private void OnTogglePauseAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new TogglePauseScrollMessage());
    }

    private void OnFocusSendComposerAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new FocusSendComposerMessage());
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
            _messenger.Send(new TriggerQuickCommandSlotMessage(slot));
        }
    }
}
