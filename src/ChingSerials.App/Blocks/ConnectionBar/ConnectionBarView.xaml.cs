using ChingSerials.App.Shell;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.ConnectionBar;

public sealed partial class ConnectionBarView : UserControl, IRecipient<FocusPortPickerMessage>
{
    public ConnectionBarView()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<ConnectionBarViewModel>();
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public ConnectionBarViewModel ViewModel { get; }

    public event EventHandler? ToolShelfToggleRequested;

    public void Receive(FocusPortPickerMessage message)
    {
        PortPickerComboBox.Focus(FocusState.Programmatic);
        if (PortPickerComboBox.IsEnabled && ViewModel.Ports.Count > 0)
        {
            PortPickerComboBox.IsDropDownOpen = true;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        WeakReferenceMessenger.Default.Register(this);

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        WeakReferenceMessenger.Default.UnregisterAll(this);

    private void OnToolShelfToggleClicked(object sender, RoutedEventArgs e) =>
        ToolShelfToggleRequested?.Invoke(this, EventArgs.Empty);
}
