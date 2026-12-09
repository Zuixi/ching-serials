using ChingSerials.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ChingSerials.App.Blocks.StatusStrip;

public sealed partial class StatusStripView : UserControl
{
    public StatusStripView(StatusStripViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public StatusStripViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DispatcherQueue is not null)
        {
            ViewModel.StartPolling(DispatcherQueue);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        ViewModel.PausePolling();

    private void OnDragSpacerPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            WindowDpiHelper.BeginNativeWindowDrag(XamlRoot);
        }
    }
}
