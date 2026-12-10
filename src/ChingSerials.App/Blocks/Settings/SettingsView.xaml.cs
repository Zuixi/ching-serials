using System.ComponentModel;
using ChingSerials.App.Services;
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

    private readonly AppearanceSettingsView _appearanceView;
    private readonly AiMcpSettingsView _aiMcpView;
    private readonly AboutSettingsViewModel _aboutViewModel;
    private AboutSettingsView? _aboutView;
    private double _lastAppliedWidth;
    private bool _hasAppliedSidebarWidth;
    private bool _sidebarUpdateQueued;

    public SettingsView(
        SettingsViewModel viewModel,
        AiMcpSettingsViewModel aiMcpViewModel,
        AboutSettingsViewModel aboutViewModel,
        IDialogService dialogService)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(aiMcpViewModel);
        ArgumentNullException.ThrowIfNull(aboutViewModel);
        ArgumentNullException.ThrowIfNull(dialogService);
        ViewModel = viewModel;
        _aboutViewModel = aboutViewModel;
        InitializeComponent();
        _appearanceView = new AppearanceSettingsView(viewModel);
        AppearanceSectionHost.Content = _appearanceView;
        _aiMcpView = new AiMcpSettingsView(aiMcpViewModel, dialogService);
        AiMcpSectionHost.Content = _aiMcpView;
        _aboutViewModel.SettingsSaved += OnAboutSettingsSaved;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        EnsureAboutViewIfSelected();
        Unloaded += OnUnloaded;
    }

    public SettingsViewModel ViewModel { get; }

    public void RefreshState()
    {
        ViewModel.RefreshFromCurrentState();
        _aiMcpView.Activate();
        EnsureAboutViewIfSelected();
        _aboutView?.Activate();
    }

    public void Cleanup()
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _aboutViewModel.SettingsSaved -= OnAboutSettingsSaved;
        _appearanceView.Cleanup();
        AppearanceSectionHost.Content = null;
        _aiMcpView.Cleanup();
        AiMcpSectionHost.Content = null;
        _aboutView?.Cleanup();
        AboutSectionHost.Content = null;
        _aboutView = null;
        Bindings.StopTracking();
    }

    private void OnNavItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsNavItem item })
        {
            ViewModel.SelectSection(item.Kind);
            EnsureAboutViewIfSelected();
        }
    }

    private void EnsureAboutViewIfSelected()
    {
        if (ViewModel.ActiveSection == SettingsSectionKind.About && _aboutView is null)
        {
            _aboutView = new AboutSettingsView(_aboutViewModel);
            AboutSectionHost.Content = _aboutView;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.ActiveSection) or nameof(SettingsViewModel.IsAboutSection))
        {
            EnsureAboutViewIfSelected();
        }
    }

    private void OnAboutSettingsSaved(object? sender, EventArgs e) =>
        ViewModel.NotifyExternalSettingSaved();

    private void OnHistoryLimitOptionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsOptionItem item })
        {
            ViewModel.SelectHistoryLimit(item.Key);
        }
    }

    private void OnDefaultLineEndingOptionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsOptionItem item })
        {
            ViewModel.SelectDefaultLineEnding(item.Key);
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
