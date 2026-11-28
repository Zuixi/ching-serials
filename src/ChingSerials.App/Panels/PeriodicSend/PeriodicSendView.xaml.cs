using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.PeriodicSend;

public sealed partial class PeriodicSendView : UserControl
{
    public PeriodicSendView(PeriodicSendViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public PeriodicSendViewModel ViewModel { get; }
}
