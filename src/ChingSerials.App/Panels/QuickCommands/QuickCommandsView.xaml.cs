using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed partial class QuickCommandsView : UserControl
{
    public QuickCommandsView(QuickCommandsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public QuickCommandsViewModel ViewModel { get; }

    private void OnSendItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommandListItem item })
        {
            _ = ViewModel.SendCommandItemCommand.ExecuteAsync(item);
        }
    }

    private void OnLoadComposerClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommandListItem item })
        {
            ViewModel.LoadIntoComposer(item);
        }
    }

    private void OnEditItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommandListItem item })
        {
            _ = ViewModel.EditCommandCommand.ExecuteAsync(item);
        }
    }

    private void OnDeleteItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommandListItem item })
        {
            _ = ViewModel.DeleteCommandCommand.ExecuteAsync(item);
        }
    }
}
