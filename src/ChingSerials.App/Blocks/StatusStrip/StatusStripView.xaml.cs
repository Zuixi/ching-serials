using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.StatusStrip;

public sealed partial class StatusStripView : UserControl
{
    public StatusStripView(StatusStripViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    public StatusStripViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DispatcherQueue is not null)
        {
            ViewModel.StartPolling(DispatcherQueue);
        }
    }
}
