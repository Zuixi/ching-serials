using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ChingSerials.App.Blocks.BusMonitorBar;

public sealed partial class BusMonitorBarView : UserControl
{
    public BusMonitorBarView(BusMonitorBarViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        ViewModel = viewModel;
        InitializeComponent();
    }

    public BusMonitorBarViewModel ViewModel { get; }

    private void OnToggleMonitoringAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.ToggleMonitoringAsync().Forget();
    }

    private void OnPortAItemClicked(object sender, ItemClickEventArgs e)
    {
        if (ViewModel.IsConfigEditable && e.ClickedItem is BusChannelPortItem { IsSelectable: true } item)
        {
            ViewModel.SelectedPortAItem = item;
        }

        PortAFlyout.Hide();
    }

    private void OnPortBItemClicked(object sender, ItemClickEventArgs e)
    {
        if (ViewModel.IsConfigEditable && e.ClickedItem is BusChannelPortItem { IsSelectable: true } item)
        {
            ViewModel.SelectedPortBItem = item;
        }

        PortBFlyout.Hide();
    }
}
