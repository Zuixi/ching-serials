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
        PortPickerButton.Focus(FocusState.Programmatic);
        if (PortPickerButton.IsEnabled && ViewModel.HasPorts)
        {
            PortPickerFlyout.ShowAt(PortPickerButton);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        WeakReferenceMessenger.Default.Register(this);

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        WeakReferenceMessenger.Default.UnregisterAll(this);

    private void OnToolShelfToggleClicked(object sender, RoutedEventArgs e) =>
        ToolShelfToggleRequested?.Invoke(this, EventArgs.Empty);

    private void OnPortPickerFlyoutOpening(object? sender, object e)
    {
        var targetWidth = Math.Max(220, PortPickerButton.ActualWidth - 10);
        PortPickerListContainer.Width = targetWidth;
    }

    private void OnPortPickerFlyoutOpened(object? sender, object e)
    {
        if (ViewModel.SelectedPortItem is { } selected)
        {
            PortPickerListView.ScrollIntoView(selected);
            if (PortPickerListView.ContainerFromItem(selected) is Control container)
            {
                container.Focus(FocusState.Programmatic);
                return;
            }
        }

        if (ViewModel.HasPorts)
        {
            PortPickerListView.Focus(FocusState.Programmatic);
        }
    }

    private void OnPortPickerItemClicked(object sender, ItemClickEventArgs e)
    {
        if (ViewModel.IsConfigEditable && e.ClickedItem is PortPickerItem item)
        {
            ViewModel.SelectedPortItem = item;
        }

        PortPickerFlyout.Hide();
    }
}
