using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.Modbus;

public sealed partial class ModbusView : UserControl
{
    public ModbusView(ModbusViewModel viewModel, ModbusDecoderView decoderView)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(decoderView);

        ViewModel = viewModel;
        InitializeComponent();
        DecoderSlot.Content = decoderView;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public ModbusViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e) => ViewModel.OnViewLoaded();

    private void OnUnloaded(object sender, RoutedEventArgs e) => ViewModel.OnViewUnloaded();

    private void OnRowWriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ModbusPointRowViewModel row })
        {
            ViewModel.HandleRowWriteAsync(row).Forget();
        }
    }
}
