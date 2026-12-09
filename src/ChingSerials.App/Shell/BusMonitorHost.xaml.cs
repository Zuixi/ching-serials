using System.ComponentModel;
using ChingSerials.App.Blocks.BusMonitorBar;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.StatusStrip;
using ChingSerials.App.Blocks.Waveform;
using ChingSerials.App.Controls;
using ChingSerials.App.Panels.Modbus;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace ChingSerials.App.Shell;

/// <summary>
/// Bus Monitor tab host: BusMonitorBar + ReceiveViewport + optional Waveform split + StatusStrip.
/// SendComposer and the tool shelf are deliberately absent to keep the monitor strictly passive.
/// </summary>
public sealed partial class BusMonitorHost : UserControl
{
    private const double MinPaneRatio = 0.15;
    private const double MaxPaneRatio = 0.85;
    private const double DefaultModbusDrawerWidth = 360.0;

    private readonly IServiceProvider _tabServices;
    private readonly IMessenger _messenger;
    private readonly IBusMonitorWorkspace _workspace;
    private readonly BusMonitorBarView _busMonitorBar;
    private readonly ReceiveViewportView _receiveViewport;
    private readonly WaveformViewportView _waveformViewport;
    private ModbusDecoderView? _modbusDecoderView;

    public BusMonitorHost(IServiceProvider tabServices)
    {
        ArgumentNullException.ThrowIfNull(tabServices);

        _tabServices = tabServices;
        _messenger = tabServices.GetRequiredService<IMessenger>();
        _workspace = tabServices.GetRequiredService<IBusMonitorWorkspace>();
        ViewModel = tabServices.GetRequiredService<BusMonitorHostViewModel>();
        _busMonitorBar = tabServices.GetRequiredService<BusMonitorBarView>();
        _receiveViewport = tabServices.GetRequiredService<ReceiveViewportView>();
        _waveformViewport = tabServices.GetRequiredService<WaveformViewportView>();
        var statusStrip = tabServices.GetRequiredService<StatusStripView>();
        var updateBanner = tabServices.GetRequiredService<UpdateBanner>();

        InitializeComponent();

        BusMonitorBarSlot.Content = _busMonitorBar;
        UpdateBannerSlot.Content = updateBanner;
        ReceiveViewportSlot.Content = _receiveViewport;
        WaveformSlot.Content = _waveformViewport;
        StatusStripSlot.Content = statusStrip;

        WaveformSplitter.AddHandler(ManipulationStartedEvent, new ManipulationStartedEventHandler(OnWaveformSplitterManipulationStarted), true);
        WaveformSplitter.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnWaveformSplitterPointerEnded), true);
        WaveformSplitter.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnWaveformSplitterPointerEnded), true);
        WaveformSplitter.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnWaveformSplitterPointerEnded), true);
        WaveformSplitter.AddHandler(ManipulationCompletedEvent, new ManipulationCompletedEventHandler(OnWaveformSplitterManipulationCompleted), true);
        WaveformSplitter.AddHandler(KeyUpEvent, new KeyEventHandler(OnWaveformSplitterKeyUp), true);
        _workspace.CenterLayoutChanged += OnCenterLayoutChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyCenterLayout(_workspace.CenterLayout, _workspace.WaveformSplitRatio);
        ApplyModbusDrawerState(ViewModel.IsModbusDecoderOpen);

        // VirtualKey has no named OemComma member in WinRT XAML, so register Ctrl+, in code-behind.
        var settingsAccelerator = new KeyboardAccelerator
        {
            Key = (VirtualKey)188,
            Modifiers = VirtualKeyModifiers.Control,
        };
        settingsAccelerator.Invoked += OnOpenSettingsAccelerator;
        RootLayout.KeyboardAccelerators.Add(settingsAccelerator);
    }

    public BusMonitorHostViewModel ViewModel { get; }

    internal Task CancelPendingZoomPersistenceAsync() =>
        _receiveViewport.ViewModel.CancelPendingZoomPersistenceAsync();

    public void InitializeAfterSettingsLoaded(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _busMonitorBar.ViewModel.InitializeFromSettings(settings);

        if (_workspace is BusMonitorWorkspace workspace)
        {
            workspace.ApplySeededLayout(settings);
        }

        ApplyCenterLayout(_workspace.CenterLayout, _workspace.WaveformSplitRatio);
    }

    private void OnOpenSettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _busMonitorBar.ViewModel.OpenSettingsDialog();
    }

    private void OnToggleMonitorAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new ToggleConnectMessage());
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

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BusMonitorHostViewModel.IsModbusDecoderOpen))
        {
            ApplyModbusDrawerState(ViewModel.IsModbusDecoderOpen);
        }
    }

    private void ApplyModbusDrawerState(bool isOpen)
    {
        if (isOpen)
        {
            if (_modbusDecoderView is null)
            {
                _modbusDecoderView = _tabServices.GetRequiredService<ModbusDecoderView>();
                ModbusDecoderSlot.Content = _modbusDecoderView;
            }

            _modbusDecoderView.ViewModel.Activate();
            ModbusColumn.MinWidth = 260;
            ModbusColumn.MaxWidth = 560;
            ModbusColumn.Width = new GridLength(DefaultModbusDrawerWidth, GridUnitType.Pixel);
            ModbusSplitter.Visibility = Visibility.Visible;
            ModbusDrawerBorder.Visibility = Visibility.Visible;
        }
        else
        {
            _modbusDecoderView?.ViewModel.Deactivate();
            ModbusColumn.MinWidth = 0;
            ModbusColumn.MaxWidth = double.PositiveInfinity;
            ModbusColumn.Width = new GridLength(0, GridUnitType.Pixel);
            ModbusSplitter.Visibility = Visibility.Collapsed;
            ModbusDrawerBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyCenterLayout(CenterLayoutMode mode, double ratio)
    {
        var clamped = Math.Clamp(ratio, MinPaneRatio, MaxPaneRatio);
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

    private void OnWaveformSplitterManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e) =>
        _waveformViewport.SetInteractiveResizeActive(true);

    private void OnWaveformSplitterPointerEnded(object sender, PointerRoutedEventArgs e) =>
        EndWaveformSplitterResize();

    private void OnWaveformSplitterManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e) =>
        EndWaveformSplitterResize();

    private void EndWaveformSplitterResize()
    {
        _waveformViewport.SetInteractiveResizeActive(false);
        CommitSplitRatio();
    }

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
}
