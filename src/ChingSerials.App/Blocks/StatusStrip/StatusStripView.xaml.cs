using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.StatusStrip;

public sealed partial class StatusStripView : UserControl
{
    public StatusStripView(StatusStripViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public StatusStripViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DispatcherQueue is not null)
        {
            ViewModel.StartPolling(DispatcherQueue);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        ViewModel.PausePolling();

    private void OnResetCountersClicked(object sender, RoutedEventArgs e) =>
        FlashResetIconAsync().Forget();

    private async Task FlashResetIconAsync()
    {
        ResetCountersIcon.Glyph = "\uE73E";
        await Task.Delay(700);
        if (IsLoaded)
        {
            ResetCountersIcon.Glyph = "\uE777";
        }
    }
}
