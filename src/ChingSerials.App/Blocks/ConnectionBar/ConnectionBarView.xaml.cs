using ChingSerials.App.Shell;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.ConnectionBar;

public sealed partial class ConnectionBarView : UserControl, IRecipient<FocusPortPickerMessage>
{
    private readonly IMessenger _messenger;

    public ConnectionBarView(ConnectionBarViewModel viewModel, IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(messenger);

        ViewModel = viewModel;
        _messenger = messenger;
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

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_messenger.IsRegistered<FocusPortPickerMessage>(this))
        {
            _messenger.Register(this);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        _messenger.UnregisterAll(this);

    private void OnToolShelfToggleClicked(object sender, RoutedEventArgs e) =>
        ToolShelfToggleRequested?.Invoke(this, EventArgs.Empty);

    private void OnPortPickerFlyoutOpening(object? sender, object e)
    {
        var targetWidth = Math.Max(340, PortPickerButton.ActualWidth);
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
        if (ViewModel.IsConfigEditable && e.ClickedItem is PortPickerItem { IsSelectable: true } item)
        {
            ViewModel.SelectedPortItem = item;
        }

        PortPickerFlyout.Hide();
    }
}
