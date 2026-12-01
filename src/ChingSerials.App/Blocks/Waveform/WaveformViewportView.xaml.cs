using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace ChingSerials.App.Blocks.Waveform;

public sealed partial class WaveformViewportView : UserControl
{
    public WaveformViewportView(WaveformViewportViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        ViewModel = viewModel;
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        WavePlot.ActualThemeChanged += OnPlotThemeChanged;
    }

    public WaveformViewportViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        ViewModel.AttachPlot(WavePlot);

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        ViewModel.DetachPlot();

    private void OnPlotThemeChanged(FrameworkElement sender, object args) =>
        ViewModel.ApplyTheme(sender.ActualTheme == ElementTheme.Dark);

    private void OnPlotPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(WavePlot).Position;
        var scale = WavePlot.DisplayScale <= 0 ? 1.0 : WavePlot.DisplayScale;
        ViewModel.NotifyPointerMoved(position.X, position.Y, scale);
    }

    private void OnPlotPointerExited(object sender, PointerRoutedEventArgs e) =>
        ViewModel.NotifyPointerExited();

    private void OnPlotPointerWheelChanged(object sender, PointerRoutedEventArgs e) =>
        ViewModel.NotifyManualYInteraction();

    private void OnPlotPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(WavePlot).Properties.IsRightButtonPressed)
        {
            ViewModel.NotifyManualYInteraction();
        }
    }

    private void OnPlotKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Space)
        {
            return;
        }

        e.Handled = true;
        ViewModel.TogglePauseCommand.Execute(null);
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
