using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ChingSerials.App.Blocks.Settings;

public sealed partial class SettingsView : UserControl
{
    private const double CompactThresholdWidth = 700.0;
    private const double CompactSidebarWidth = 156.0;
    private const double DefaultSidebarWidth = 188.0;

    private readonly AiMcpSettingsView _aiMcpView;
    private double _lastAppliedWidth;
    private bool _hasAppliedSidebarWidth;
    private bool _sidebarUpdateQueued;

    public SettingsView(SettingsViewModel viewModel, AiMcpSettingsViewModel aiMcpViewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(aiMcpViewModel);
        ViewModel = viewModel;
        InitializeComponent();
        _aiMcpView = new AiMcpSettingsView(aiMcpViewModel);
        AiMcpSectionHost.Content = _aiMcpView;
        Unloaded += OnUnloaded;
    }

    public SettingsViewModel ViewModel { get; }

    public void RefreshState()
    {
        ViewModel.RefreshFromCurrentState();
        _aiMcpView.Activate();
    }

    public void Cleanup()
    {
        _aiMcpView.Cleanup();
        AiMcpSectionHost.Content = null;
        Bindings.StopTracking();
    }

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

    private void OnSettingsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var roundedWidth = Math.Floor(e.NewSize.Width);
        if (!double.IsFinite(roundedWidth) || roundedWidth <= 0)
        {
            return;
        }

        if (_hasAppliedSidebarWidth && Math.Abs(roundedWidth - _lastAppliedWidth) < 1.0)
        {
            return;
        }

        if (_sidebarUpdateQueued || DispatcherQueue is not { } queue)
        {
            return;
        }

        _sidebarUpdateQueued = true;
        if (!queue.TryEnqueue(DispatcherQueuePriority.Low, ApplyQueuedSidebarWidth))
        {
            _sidebarUpdateQueued = false;
        }
    }

    private void ApplyQueuedSidebarWidth()
    {
        _sidebarUpdateQueued = false;
        if (!IsLoaded)
        {
            return;
        }

        var roundedWidth = Math.Floor(ActualWidth);
        if (!double.IsFinite(roundedWidth) || roundedWidth <= 0)
        {
            return;
        }

        _lastAppliedWidth = roundedWidth;
        _hasAppliedSidebarWidth = true;

        var targetWidth = roundedWidth < CompactThresholdWidth ? CompactSidebarWidth : DefaultSidebarWidth;
        if (SidebarColumn.Width.GridUnitType != GridUnitType.Pixel
            || Math.Abs(SidebarColumn.Width.Value - targetWidth) >= 0.5)
        {
            SidebarColumn.Width = new GridLength(targetWidth);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        _sidebarUpdateQueued = false;

    private void OnEscapeAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.CloseSettings();
    }
}
