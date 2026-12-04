using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace ChingSerials.App.Blocks.Waveform;

public sealed partial class WaveformViewportView : UserControl
{
    private MenuFlyout? _contextMenu;
    private MenuFlyoutItem? _autoScaleMenuItem;
    private MenuFlyoutItem? _exportPngMenuItem;

    public WaveformViewportView(WaveformViewportViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        ViewModel = viewModel;
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        WavePlot.ActualThemeChanged += OnPlotThemeChanged;
        WavePlot.FramePresented += OnPlotFramePresented;
        WavePlot.CrosshairReadoutReady += OnPlotCrosshairReadoutReady;
        WavePlot.CrosshairExited += OnPlotCrosshairExited;
        WavePlot.ContextMenuRequested += OnPlotContextMenuRequested;
        WavePlot.ManualYInteractionRequested += OnPlotManualYInteractionRequested;
        WavePlot.PauseToggleRequested += OnPlotPauseToggleRequested;
        WavePlot.RenderWorkerFaulted += OnPlotRenderWorkerFaulted;
    }

    public WaveformViewportViewModel ViewModel { get; }

    public void SetInteractiveResizeActive(bool active) =>
        WavePlot.SetInteractiveResizeActive(active);

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        ViewModel.AttachPlot(WavePlot);

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        ViewModel.SuspendPlot();

    private void OnPlotThemeChanged(FrameworkElement sender, object args) =>
        ViewModel.ApplyTheme(sender.ActualTheme == ElementTheme.Dark);

    private void OnPlotFramePresented(object? sender, PlotFrameSnapshot snapshot) =>
        ViewModel.NotifyFramePresented(snapshot);

    private void OnPlotCrosshairReadoutReady(object? sender, CrosshairReadoutSnapshot readout) =>
        ViewModel.NotifyCrosshairReadout(readout);

    private void OnPlotCrosshairExited(object? sender, EventArgs e) =>
        ViewModel.NotifyCrosshairExited();

    private void OnPlotManualYInteractionRequested(object? sender, EventArgs e) =>
        ViewModel.NotifyManualYInteraction();

    private void OnPlotPauseToggleRequested(object? sender, EventArgs e) =>
        ViewModel.TogglePauseCommand.Execute(null);

    private void OnPlotRenderWorkerFaulted(object? sender, Exception exception) =>
        ViewModel.NotifyRenderWorkerFaulted(exception);

    private void OnPlotContextMenuRequested(object? sender, Point positionDip)
    {
        if (_contextMenu is null)
        {
            _autoScaleMenuItem = new MenuFlyoutItem();
            _autoScaleMenuItem.Click += (_, _) => ViewModel.AutoScaleYCommand.Execute(null);

            _exportPngMenuItem = new MenuFlyoutItem();
            _exportPngMenuItem.Click += (_, _) => ViewModel.ExportPngCommand.Execute(null);

            _contextMenu = new MenuFlyout();
            _contextMenu.Items.Add(_autoScaleMenuItem);
            _contextMenu.Items.Add(_exportPngMenuItem);
        }

        var (autoScaleLabel, exportPngLabel) = ViewModel.GetContextMenuLabels();
        _autoScaleMenuItem!.Text = autoScaleLabel;
        _exportPngMenuItem!.Text = exportPngLabel;
        _contextMenu.ShowAt(WavePlot, new FlyoutShowOptions { Position = positionDip });
    }

    private void OnFocusChannelClicked(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            ViewModel.FocusChannel(item.Index);
        }
    }

    private void OnToggleChannelVisibilityClicked(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            ViewModel.ToggleChannelVisibility(item);
        }
    }

    private void OnChannelNameLostFocus(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            ViewModel.CommitChannelRename(item);
        }
    }

    private void OnChannelNameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        if (GetItem(sender) is { } item)
        {
            ViewModel.CommitChannelRename(item);
        }
    }

    private static WaveformChannelItem? GetItem(object sender) =>
        (sender as FrameworkElement)?.DataContext as WaveformChannelItem;
}
