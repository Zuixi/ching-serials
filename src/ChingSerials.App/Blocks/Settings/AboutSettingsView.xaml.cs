using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class AboutSettingsView : UserControl
{
    public AboutSettingsView(AboutSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppLogo.png");
        if (!File.Exists(logoPath))
        {
            logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        }

        if (File.Exists(logoPath))
        {
            AppLogoImage.Source = new BitmapImage(new Uri(logoPath));
        }

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public AboutSettingsViewModel ViewModel { get; }

    public void Activate() => ViewModel.OnViewOpened();

    public void Cleanup()
    {
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        ViewModel.OnViewClosed();
        Bindings.StopTracking();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ViewModel.OnViewOpened();

    private void OnUnloaded(object sender, RoutedEventArgs e) => ViewModel.OnViewClosed();

    private void OnPrimaryActionClicked(object sender, RoutedEventArgs e) =>
        ViewModel.ExecutePrimaryActionAsync(XamlRoot).Forget();
}
