using System.ComponentModel;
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

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdatePrimaryActionStyle();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _messenger.UnregisterAll(this);
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectionBarViewModel.IsSessionActive) or nameof(ConnectionBarViewModel.SessionState))
        {
            UpdatePrimaryActionStyle();
        }
    }

    private void UpdatePrimaryActionStyle()
    {
        // Accent fill marks the primary "Connect" action; once open or reconnecting, demote "Close"
        // to the secondary button style so green never labels a disconnect action.
        var styleKey = ViewModel.IsSessionActive ? "DefaultButtonStyle" : "AccentButtonStyle";
        if (Application.Current.Resources.TryGetValue(styleKey, out var resource) && resource is Style style)
        {
            PrimaryActionButton.Style = style;
        }
    }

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
