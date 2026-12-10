using System.Diagnostics;
using System.Runtime.InteropServices;
using ChingSerials.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class AiMcpSettingsView : UserControl
{
    private readonly IDialogService _dialogService;

    public AiMcpSettingsView(AiMcpSettingsViewModel viewModel, IDialogService dialogService)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(dialogService);
        ViewModel = viewModel;
        _dialogService = dialogService;
        InitializeComponent();
    }

    public AiMcpSettingsViewModel ViewModel { get; }

    public void Activate()
    {
        ViewModel.ConfirmLanExposureAsync = ConfirmLanExposureAsync;
        ViewModel.OnViewOpened();
    }

    public void Cleanup()
    {
        ViewModel.ConfirmLanExposureAsync = null;
        ViewModel.OnViewClosed();
        AuditEntriesRepeater.ItemsSource = null;
        Bindings.StopTracking();
    }

    private void OnSegmentedToggleClicked(object sender, RoutedEventArgs e)
    {
        // Segmented ToggleButtons represent mutually exclusive options; clicking an already-selected
        // segment must never leave the group visually unchecked (WinUI mutates IsChecked locally
        // before running the Command, and unchanged ViewModel values will not re-fire OneWay x:Bind).
        if (sender is not ToggleButton toggle)
        {
            return;
        }

        if (toggle.IsChecked != true)
        {
            toggle.IsChecked = true;
            return;
        }

        // Clear sibling segments inside the same segmented container immediately so two options
        // never appear checked at once (including behind an async confirmation modal).
        if (VisualTreeHelper.GetParent(toggle) is Panel container)
        {
            foreach (var child in container.Children)
            {
                if (child is ToggleButton sibling && !ReferenceEquals(sibling, toggle))
                {
                    sibling.IsChecked = false;
                }
            }
        }
    }

    private async Task<bool> ConfirmLanExposureAsync()
    {
        if (XamlRoot is null)
        {
            SyncBindModeToggles();
            return false;
        }

        var dialog = new ContentDialog
        {
            Title = ViewModel.GetLocalizedString("McpSettings_HttpLanConfirmTitle"),
            Content = ViewModel.GetLocalizedString("McpSettings_HttpLanConfirmBody"),
            PrimaryButtonText = ViewModel.GetLocalizedString("McpSettings_HttpLanConfirmAction"),
            CloseButtonText = ViewModel.GetLocalizedString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        var approved = false;
        try
        {
            var result = await _dialogService.ShowContentDialogAsync(dialog, XamlRoot);
            approved = result == ContentDialogResult.Primary;
            return approved;
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Trace.TraceError($"[AiMcpSettings] LAN confirmation dialog failed: {ex}");
            return false;
        }
        finally
        {
            if (!approved)
            {
                SyncBindModeToggles();
            }
        }
    }

    private void SyncBindModeToggles()
    {
        LoopbackBindToggle.IsChecked = ViewModel.IsLoopbackBindMode;
        LanBindToggle.IsChecked = ViewModel.IsLanBindMode;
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
