using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.StatusStrip;
using ChingSerials.App.Blocks.Waveform;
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
    private const double MinPaneRatio = 0.15;
    private const double MaxPaneRatio = 0.85;

    private readonly IMessenger _messenger;
    private readonly ISessionWorkspace _workspace;
    private readonly ConnectionBarView _connectionBar;

    public WorkbenchHost(IServiceProvider tabServices)
    {
        ArgumentNullException.ThrowIfNull(tabServices);

        _messenger = tabServices.GetRequiredService<IMessenger>();
        _workspace = tabServices.GetRequiredService<ISessionWorkspace>();
        ViewModel = tabServices.GetRequiredService<WorkbenchHostViewModel>();
        _connectionBar = tabServices.GetRequiredService<ConnectionBarView>();
        var receiveViewport = tabServices.GetRequiredService<ReceiveViewportView>();
        var waveformViewport = tabServices.GetRequiredService<WaveformViewportView>();
        var sendComposer = tabServices.GetRequiredService<SendComposerView>();
        var statusStrip = tabServices.GetRequiredService<StatusStripView>();

        InitializeComponent();

        _connectionBar.ToolShelfToggleRequested += OnToolShelfToggleRequested;
        ConnectionBarSlot.Content = _connectionBar;
        ReceiveViewportSlot.Content = receiveViewport;
        WaveformSlot.Content = waveformViewport;
        SendComposerSlot.Content = sendComposer;
        StatusStripSlot.Content = statusStrip;

        WaveformSplitter.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnWaveformSplitterPointerReleased), true);
        WaveformSplitter.AddHandler(KeyUpEvent, new KeyEventHandler(OnWaveformSplitterKeyUp), true);
        _workspace.CenterLayoutChanged += OnCenterLayoutChanged;
        ApplyCenterLayout(_workspace.CenterLayout, _workspace.WaveformSplitRatio);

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

        // Seed only this tab; other open tabs keep their own live layout.
        _workspace.SetCenterLayout(ParseCenterLayout(settings.DefaultCenterLayout));
        _workspace.WaveformSplitRatio = settings.DefaultWaveformSplitRatio;
        ApplyCenterLayout(_workspace.CenterLayout, _workspace.WaveformSplitRatio);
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

    private void OnCycleWaveformLayoutAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        var next = _workspace.CenterLayout switch
        {
            CenterLayoutMode.LogOnly => CenterLayoutMode.Split,
            CenterLayoutMode.Split => CenterLayoutMode.PlotOnly,
            _ => CenterLayoutMode.LogOnly,
        };
        _workspace.SetCenterLayout(next);
    }

    private void OnCenterLayoutChanged(object? sender, CenterLayoutMode mode)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            ApplyCenterLayout(mode, _workspace.WaveformSplitRatio);
            return;
        }

        DispatcherQueue.TryEnqueue(() => ApplyCenterLayout(mode, _workspace.WaveformSplitRatio));
    }

    private void ApplyCenterLayout(CenterLayoutMode mode, double ratio)
    {
        var clamped = Math.Clamp(ratio, MinPaneRatio, MaxPaneRatio);
        WaveformContainer.Height = double.NaN;
        switch (mode)
        {
            case CenterLayoutMode.Split:
                LogRow.Height = new GridLength(1 - clamped, GridUnitType.Star);
                LogRow.MinHeight = 120;
                PlotRow.Height = new GridLength(clamped, GridUnitType.Star);
                PlotRow.MinHeight = 120;
                ReceiveViewportSlot.Visibility = Visibility.Visible;
                WaveformContainer.Visibility = Visibility.Visible;
                WaveformSplitter.Visibility = Visibility.Visible;
                break;

            case CenterLayoutMode.PlotOnly:
                LogRow.Height = new GridLength(0);
                LogRow.MinHeight = 0;
                PlotRow.Height = new GridLength(1, GridUnitType.Star);
                PlotRow.MinHeight = 120;
                ReceiveViewportSlot.Visibility = Visibility.Collapsed;
                WaveformContainer.Visibility = Visibility.Visible;
                WaveformSplitter.Visibility = Visibility.Collapsed;
                break;

            default:
                LogRow.Height = new GridLength(1, GridUnitType.Star);
                LogRow.MinHeight = 120;
                PlotRow.Height = new GridLength(0);
                PlotRow.MinHeight = 0;
                ReceiveViewportSlot.Visibility = Visibility.Visible;
                WaveformContainer.Visibility = Visibility.Collapsed;
                WaveformSplitter.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void OnWaveformSplitterPointerReleased(object sender, PointerRoutedEventArgs e) =>
        CommitSplitRatio();

    private void OnWaveformSplitterKeyUp(object sender, KeyRoutedEventArgs e) =>
        CommitSplitRatio();

    private void CommitSplitRatio()
    {
        if (_workspace.CenterLayout != CenterLayoutMode.Split)
        {
            return;
        }

        var total = LogRow.ActualHeight + PlotRow.ActualHeight;
        if (total <= 0)
        {
            return;
        }

        _workspace.WaveformSplitRatio = Math.Clamp(PlotRow.ActualHeight / total, MinPaneRatio, MaxPaneRatio);
    }

    private static CenterLayoutMode ParseCenterLayout(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "SPLIT" => CenterLayoutMode.Split,
            "PLOTONLY" => CenterLayoutMode.PlotOnly,
            _ => CenterLayoutMode.LogOnly,
        };
}
