using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.Modbus;

public sealed partial class ModbusDecoderView : UserControl
{
    public ModbusDecoderView(ModbusDecoderViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        ViewModel = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public ModbusDecoderViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Visibility == Visibility.Visible)
        {
            ViewModel.Activate();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => ViewModel.Deactivate();

    private void OnCopyHexClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ModbusDecodedItemViewModel item })
        {
            ModbusDecoderViewModel.CopyHex(item);
        }
    }
}
