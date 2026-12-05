using System.ComponentModel;
using ChingSerials.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class AppearanceSettingsView : UserControl
{
    public AppearanceSettingsView(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
        ApplyPreviewFontFamily(ViewModel.PreviewFontFamilySource);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public SettingsViewModel ViewModel { get; }

    public void Cleanup()
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.PreviewFontFamilySource))
        {
            ApplyPreviewFontFamily(ViewModel.PreviewFontFamilySource);
        }
    }

    private void ApplyPreviewFontFamily(string fontFamilySource)
    {
        var font = ViewportFontResolver.CreateFontFamily(fontFamilySource);
        PreviewLine1Timestamp.FontFamily = font;
        PreviewLine1Badge.FontFamily = font;
        PreviewLine1Payload.FontFamily = font;
        PreviewLine2Timestamp.FontFamily = font;
        PreviewLine2Badge.FontFamily = font;
        PreviewLine2Payload.FontFamily = font;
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

    private void OnFontPresetClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsOptionItem item })
        {
            ViewModel.SelectFontSizePreset(item.Key);
        }
    }
}
