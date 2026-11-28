using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class SettingsView : UserControl
{
    public SettingsView()
    {
        ViewModel = App.CurrentApp.Services.GetRequiredService<SettingsViewModel>();
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    public void RefreshState() => ViewModel.RefreshFromCurrentState();

    private void OnNavItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsNavItem item })
        {
            ViewModel.SelectSection(item.Kind);
        }
    }

    private void OnThemeOptionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsOptionItem item })
        {
            ViewModel.SelectTheme(item.Key);
        }
    }

    private void OnLanguageOptionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsOptionItem item })
        {
            ViewModel.SelectLanguage(item.Key);
        }
    }

    private void OnHistoryLimitOptionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsOptionItem item })
        {
            ViewModel.SelectHistoryLimit(item.Key);
        }
    }

    private void OnFontPresetClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsOptionItem item })
        {
            ViewModel.SelectFontSizePreset(item.Key);
        }
    }

    private void OnSettingsSizeChanged(object sender, SizeChangedEventArgs e) =>
        SidebarColumn.Width = new GridLength(e.NewSize.Width < 700 ? 156 : 188);

    private void OnEscapeAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.CloseSettings();
    }
}
