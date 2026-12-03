using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class AiMcpSettingsView : UserControl
{
    public AiMcpSettingsView(AiMcpSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
    }

    public AiMcpSettingsViewModel ViewModel { get; }

    public void Activate() => ViewModel.OnViewOpened();

    public void Cleanup()
    {
        ViewModel.OnViewClosed();
        AuditEntriesRepeater.ItemsSource = null;
        Bindings.StopTracking();
    }

    private void OnCopyTemplateClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string text })
        {
            CopyToClipboard(text);
        }
    }

    private void OnCopyHttpTemplateClicked(object sender, RoutedEventArgs e) =>
        CopyToClipboard(ViewModel.GetCopyableHttpTemplate());

    private void OnCopyTokenClicked(object sender, RoutedEventArgs e)
    {
        var token = ViewModel.CopyBearerToken();
        if (!string.IsNullOrEmpty(token))
        {
            CopyToClipboard(token);
        }
    }

    private static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
