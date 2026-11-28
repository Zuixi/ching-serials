using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.LineSignals;

public sealed partial class LineSignalsView : UserControl
{
    public LineSignalsView(LineSignalsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public LineSignalsViewModel ViewModel { get; }
}
