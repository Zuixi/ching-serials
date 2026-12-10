using System.ComponentModel;
using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.StatusStrip;
using ChingSerials.App.Blocks.Waveform;
using ChingSerials.App.Controls;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using UiDispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace ChingSerials.App.Shell;

public sealed partial class WorkbenchHost : UserControl
{
    private const double MinPaneRatio = 0.15;
    private const double MaxPaneRatio = 0.85;
    private const double OverlayThreshold = 900;
    private const double MinShelfWidth = 240;
    private const double MaxShelfWidth = 560;
    private const double DefaultShelfWidth = 320;
    private const double MaxOverlayShelfWidth = 520;
    private const double MinOverlayScrimWidth = 120;
    private const double MinViewportWidth = 440;
    private const double ShelfSizerWidth = 10;
    private const double ActivityRailWidth = 40;
    private const double LayoutDimensionEpsilon = 0.5;

    private readonly IMessenger _messenger;
    private readonly ISessionWorkspace _workspace;
    private readonly ConnectionBarView _connectionBar;
    private readonly ReceiveViewportView _receiveViewport;
    private readonly WaveformViewportView _waveformViewport;

    private double _preferredDockedWidth = DefaultShelfWidth;
    private double _overlayShelfWidth = DefaultShelfWidth;
    private double _lastAppliedHostWidth;
    private bool _hasAppliedShelfLayout;
    private bool _shelfLayoutUpdateQueued;
    private bool _isOverlayMode;

    public WorkbenchHost(IServiceProvider tabServices)
    {
        ArgumentNullException.ThrowIfNull(tabServices);

        _messenger = tabServices.GetRequiredService<IMessenger>();
        _workspace = tabServices.GetRequiredService<ISessionWorkspace>();
        ViewModel = tabServices.GetRequiredService<WorkbenchHostViewModel>();
        _connectionBar = tabServices.GetRequiredService<ConnectionBarView>();
        _receiveViewport = tabServices.GetRequiredService<ReceiveViewportView>();
        _waveformViewport = tabServices.GetRequiredService<WaveformViewportView>();
        var sendComposer = tabServices.GetRequiredService<SendComposerView>();
        var statusStrip = tabServices.GetRequiredService<StatusStripView>();
        var updateBanner = tabServices.GetRequiredService<UpdateBanner>();

        InitializeComponent();

        _connectionBar.ToolShelfToggleRequested += OnToolShelfToggleRequested;
        ConnectionBarSlot.Content = _connectionBar;
        UpdateBannerSlot.Content = updateBanner;
        ReceiveViewportSlot.Content = _receiveViewport;
        WaveformSlot.Content = _waveformViewport;
        SendComposerSlot.Content = sendComposer;
        StatusStripSlot.Content = statusStrip;

        WaveformSplitter.AddHandler(ManipulationStartedEvent, new ManipulationStartedEventHandler(OnWaveformSplitterManipulationStarted), true);
        WaveformSplitter.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnWaveformSplitterPointerEnded), true);
        WaveformSplitter.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnWaveformSplitterPointerEnded), true);
        WaveformSplitter.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnWaveformSplitterPointerEnded), true);
        WaveformSplitter.AddHandler(ManipulationCompletedEvent, new ManipulationCompletedEventHandler(OnWaveformSplitterManipulationCompleted), true);
        WaveformSplitter.AddHandler(KeyUpEvent, new KeyEventHandler(OnWaveformSplitterKeyUp), true);
        _workspace.CenterLayoutChanged += OnCenterLayoutChanged;
        ApplyCenterLayout(_workspace.CenterLayout, _workspace.WaveformSplitRatio);

        // VirtualKey has no named OemComma member in WinRT XAML, so register Ctrl+, in code-behind.
        var settingsAccelerator = new KeyboardAccelerator
        {
            Key = (VirtualKey)188,
            Modifiers = VirtualKeyModifiers.Control,
        };
        settingsAccelerator.Invoked += OnToggleSettingsAccelerator;
        RootLayout.KeyboardAccelerators.Add(settingsAccelerator);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public WorkbenchHostViewModel ViewModel { get; }

    internal Task CancelPendingZoomPersistenceAsync() =>
        _receiveViewport.ViewModel.CancelPendingZoomPersistenceAsync();

    public void InitializeAfterSettingsLoaded(AppSettings settings, IReadOnlyList<PortDescriptor>? preloadedPorts = null)
    {
        _connectionBar.ViewModel.InitializeFromSettings(settings, preloadedPorts);
        ViewModel.ApplySavedLayout(settings);

        // Seed this tab only; other open tabs keep their own live layout. This must not write
        // settings.json back on startup or when a new tab is created.
        if (_workspace is SessionWorkspace workspace)
        {
            workspace.ApplySeededLayout(settings);
        }

        ApplyCenterLayout(_workspace.CenterLayout, _workspace.WaveformSplitRatio);
        _preferredDockedWidth = Math.Clamp(ViewModel.ToolShelfWidth, MinShelfWidth, MaxShelfWidth);
        UpdateShelfLayout();
    }

    private void OnToolShelfToggleRequested(object? sender, EventArgs e) =>
        ViewModel.ToggleToolShelf();

    private void OnToolPanelTabClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string panelId })
        {
            ViewModel.SelectToolPanel(panelId);
        }
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var roundedWidth = Math.Floor(e.NewSize.Width);
        if (!double.IsFinite(roundedWidth) || roundedWidth <= 0)
        {
            return;
        }

        // Ignore height-only and sub-pixel resizes; defer width-driven shelf transitions off
        // SizeChanged so Grid.ColumnSpan / Width writes never re-enter the active layout pass.
        if (_hasAppliedShelfLayout && Math.Abs(roundedWidth - _lastAppliedHostWidth) < 1.0)
        {
            return;
        }

        ScheduleShelfLayoutUpdate();
    }

    private void ScheduleShelfLayoutUpdate()
    {
        if (_shelfLayoutUpdateQueued || DispatcherQueue is not { } queue)
        {
            return;
        }

        _shelfLayoutUpdateQueued = true;
        if (!queue.TryEnqueue(UiDispatcherQueuePriority.Low, ApplyQueuedShelfLayout))
        {
            _shelfLayoutUpdateQueued = false;
        }
    }

    private void ApplyQueuedShelfLayout()
    {
        _shelfLayoutUpdateQueued = false;
        if (!IsLoaded)
        {
            return;
        }

        UpdateShelfLayout();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateShelfLayout();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _shelfLayoutUpdateQueued = false;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkbenchHostViewModel.IsToolShelfOpen))
        {
            return;
        }

        if (DispatcherQueue is null || DispatcherQueue.HasThreadAccess)
        {
            UpdateShelfLayout();
        }
        else
        {
            DispatcherQueue.TryEnqueue(UpdateShelfLayout);
        }
    }

    private void OnShelfScrimTapped(object sender, TappedRoutedEventArgs e) =>
        ViewModel.ToggleToolShelf();

    private void OnToolShelfSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Docked width changes from layout clamping must not touch the preference.
        // Overlay width stays in memory only.
        if (!ViewModel.IsToolShelfOpen || !_isOverlayMode || e.NewSize.Width < MinShelfWidth)
        {
            return;
        }

        _overlayShelfWidth = Math.Round(Math.Clamp(e.NewSize.Width, MinShelfWidth, MaxOverlayShelfWidth));
    }

    private void OnShelfResizeCompleted(object? sender, EventArgs e)
    {
        if (_isOverlayMode || !ViewModel.IsToolShelfOpen)
        {
            return;
        }

        // Width is already the sizer's applied value. Keyboard steps raise this
        // before SizeChanged, so do not read a field that only SizeChanged updates.
        var requested = ToolShelfContainer.Width;
        if (!double.IsFinite(requested))
        {
            return;
        }

        _preferredDockedWidth = Math.Round(Math.Clamp(requested, MinShelfWidth, MaxShelfWidth));
        ViewModel.CommitToolShelfWidth(_preferredDockedWidth);
    }

    private void OnShelfResetRequested(object? sender, EventArgs e)
    {
        if (!ViewModel.IsToolShelfOpen)
        {
            return;
        }

        if (_isOverlayMode)
        {
            _overlayShelfWidth = DefaultShelfWidth;
            UpdateShelfLayout();
            return;
        }

        _preferredDockedWidth = DefaultShelfWidth;
        UpdateShelfLayout();
        ViewModel.CommitToolShelfWidth(_preferredDockedWidth);
    }

    private void UpdateShelfLayout()
    {
        var width = Math.Floor(ActualWidth);
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }

        var isOpen = ViewModel.IsToolShelfOpen;
        var isOverlay = width < OverlayThreshold;

        SetVisibilityIfChanged(ToolShelfContainer, isOpen ? Visibility.Visible : Visibility.Collapsed);
        SetVisibilityIfChanged(ShelfSizer, isOpen ? Visibility.Visible : Visibility.Collapsed);
        SetVisibilityIfChanged(ShelfScrim, isOpen && isOverlay ? Visibility.Visible : Visibility.Collapsed);

        if (isOverlay)
        {
            var availableWidth = Math.Max(0, width - ActivityRailWidth);
            var maxOverlayWidth = Math.Floor(Math.Max(
                MinShelfWidth,
                Math.Min(MaxOverlayShelfWidth, availableWidth - MinOverlayScrimWidth - ShelfSizerWidth)));
            var defaultOverlayWidth = Math.Floor(Math.Clamp(
                availableWidth - MinViewportWidth,
                MinShelfWidth,
                Math.Min(DefaultShelfWidth, maxOverlayWidth)));
            _overlayShelfWidth = _isOverlayMode
                ? Math.Round(Math.Clamp(_overlayShelfWidth, MinShelfWidth, maxOverlayWidth))
                : defaultOverlayWidth;

            SetColumnSpanIfChanged(CenterPane, 3);
            SetDimensionIfChanged(ToolShelfContainer, FrameworkElement.MinWidthProperty, ToolShelfContainer.MinWidth, MinShelfWidth);
            SetDimensionIfChanged(ToolShelfContainer, FrameworkElement.MaxWidthProperty, ToolShelfContainer.MaxWidth, maxOverlayWidth);
            SetDimensionIfChanged(ToolShelfContainer, FrameworkElement.WidthProperty, ToolShelfContainer.Width, _overlayShelfWidth);
            SetBorderChromeIfChanged(ShelfSizer, new Thickness(1, 1, 0, 1), new CornerRadius(8, 0, 0, 8));
            SetBorderChromeIfChanged(ToolShelfContainer, new Thickness(0, 1, 0, 1), new CornerRadius(0));
        }
        else
        {
            var availableWidth = Math.Max(0, width - ActivityRailWidth);
            var maxDockedWidth = Math.Floor(Math.Max(
                MinShelfWidth,
                Math.Min(MaxShelfWidth, availableWidth - MinViewportWidth - ShelfSizerWidth)));
            var effectiveDockedWidth = Math.Round(Math.Clamp(_preferredDockedWidth, MinShelfWidth, maxDockedWidth));

            SetColumnSpanIfChanged(CenterPane, 1);
            SetDimensionIfChanged(ToolShelfContainer, FrameworkElement.MinWidthProperty, ToolShelfContainer.MinWidth, MinShelfWidth);
            SetDimensionIfChanged(ToolShelfContainer, FrameworkElement.MaxWidthProperty, ToolShelfContainer.MaxWidth, maxDockedWidth);
            SetDimensionIfChanged(ToolShelfContainer, FrameworkElement.WidthProperty, ToolShelfContainer.Width, effectiveDockedWidth);
            SetBorderChromeIfChanged(ShelfSizer, new Thickness(1, 0, 0, 0), new CornerRadius(0));
            SetBorderChromeIfChanged(ToolShelfContainer, new Thickness(0), new CornerRadius(0));
        }

        _isOverlayMode = isOverlay;
        _lastAppliedHostWidth = width;
        _hasAppliedShelfLayout = true;
    }

    private static void SetVisibilityIfChanged(UIElement element, Visibility target)
    {
        if (element.Visibility != target)
        {
            element.Visibility = target;
        }
    }

    private static void SetColumnSpanIfChanged(FrameworkElement element, int target)
    {
        if (Grid.GetColumnSpan(element) != target)
        {
            Grid.SetColumnSpan(element, target);
        }
    }

    private static void SetDimensionIfChanged(
        FrameworkElement element,
        DependencyProperty property,
        double current,
        double target)
    {
        if (!double.IsFinite(current) || Math.Abs(current - target) >= LayoutDimensionEpsilon)
        {
            element.SetValue(property, target);
        }
    }

    private static void SetBorderChromeIfChanged(Control control, Thickness borderThickness, CornerRadius cornerRadius)
    {
        if (control.BorderThickness != borderThickness)
        {
            control.BorderThickness = borderThickness;
        }

        if (control.CornerRadius != cornerRadius)
        {
            control.CornerRadius = cornerRadius;
        }
    }

    private static void SetBorderChromeIfChanged(Border border, Thickness borderThickness, CornerRadius cornerRadius)
    {
        if (border.BorderThickness != borderThickness)
        {
            border.BorderThickness = borderThickness;
        }

        if (border.CornerRadius != cornerRadius)
        {
            border.CornerRadius = cornerRadius;
        }
    }

    private void OnToggleSettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.ToggleSettings();
    }

    private void OnToggleConnectAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new ToggleConnectMessage());
    }

    private void OnFocusPortPickerAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new FocusPortPickerMessage());
    }

    private void OnClearViewportAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new ClearViewportMessage());
    }

    private void OnFocusSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new FocusSearchMessage());
    }

    private void OnTogglePauseAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new TogglePauseScrollMessage());
    }

    private void OnCommandPaletteAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OpenCommandPaletteUi();
    }

    private void OnCommandPaletteButtonClicked(object sender, RoutedEventArgs e) =>
        OpenCommandPaletteUi();

    private void OpenCommandPaletteUi()
    {
        if (ViewModel.IsCommandPaletteOpen)
        {
            ViewModel.CloseCommandPalette();
            return;
        }

        ViewModel.OpenCommandPalette();
        if (ViewModel.FilteredPaletteItems.Count > 0)
        {
            CommandPaletteListView.SelectedIndex = 0;
        }

        DispatcherQueue?.TryEnqueue(() =>
        {
            CommandPaletteSearchBox.Focus(FocusState.Programmatic);
            CommandPaletteSearchBox.SelectAll();
        });
    }

    private void OnCommandPaletteScrimTapped(object sender, TappedRoutedEventArgs e) =>
        ViewModel.CloseCommandPalette();

    private void OnCommandPaletteItemClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CommandPaletteItem item)
        {
            ViewModel.ExecuteCommandPaletteItem(item);
        }
    }

    private void OnCommandPaletteSearchPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            ViewModel.CloseCommandPalette();
            return;
        }

        var count = ViewModel.FilteredPaletteItems.Count;
        if (e.Key == VirtualKey.Down && count > 0)
        {
            e.Handled = true;
            var next = (CommandPaletteListView.SelectedIndex + 1) % count;
            CommandPaletteListView.SelectedIndex = next;
            CommandPaletteListView.ScrollIntoView(ViewModel.FilteredPaletteItems[next]);
            return;
        }

        if (e.Key == VirtualKey.Up && count > 0)
        {
            e.Handled = true;
            var prev = CommandPaletteListView.SelectedIndex <= 0 ? count - 1 : CommandPaletteListView.SelectedIndex - 1;
            CommandPaletteListView.SelectedIndex = prev;
            CommandPaletteListView.ScrollIntoView(ViewModel.FilteredPaletteItems[prev]);
            return;
        }

        if (e.Key == VirtualKey.Enter && count > 0)
        {
            e.Handled = true;
            var index = Math.Clamp(CommandPaletteListView.SelectedIndex, 0, count - 1);
            ViewModel.ExecuteCommandPaletteItem(ViewModel.FilteredPaletteItems[index]);
        }
    }

    private void OnFocusSendComposerAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new FocusSendComposerMessage());
    }

    private void OnQuickSlotAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var slot = sender.Key switch
        {
            VirtualKey.Number1 => 1,
            VirtualKey.Number2 => 2,
            VirtualKey.Number3 => 3,
            VirtualKey.Number4 => 4,
            VirtualKey.Number5 => 5,
            VirtualKey.Number6 => 6,
            VirtualKey.Number7 => 7,
            VirtualKey.Number8 => 8,
            VirtualKey.Number9 => 9,
            _ => 0,
        };

        if (slot > 0)
        {
            args.Handled = true;
            _messenger.Send(new TriggerQuickCommandSlotMessage(slot));
        }
    }

    private void OnCycleWaveformLayoutAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        var next = _workspace.CenterLayout switch
        {
            CenterLayoutMode.LogOnly => CenterLayoutMode.Split,
            CenterLayoutMode.Split => CenterLayoutMode.PlotOnly,
            _ => CenterLayoutMode.LogOnly,
        };
        _workspace.SetCenterLayout(next);
    }

    private void OnSendCtrlCAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _messenger.Send(new SendControlKeyMessage(0x03));
    }

    private void OnCenterLayoutChanged(object? sender, CenterLayoutMode mode)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            ApplyCenterLayout(mode, _workspace.WaveformSplitRatio);
            return;
        }

        DispatcherQueue.TryEnqueue(() => ApplyCenterLayout(mode, _workspace.WaveformSplitRatio));
    }

    private void ApplyCenterLayout(CenterLayoutMode mode, double ratio)
    {
        var clamped = Math.Clamp(ratio, MinPaneRatio, MaxPaneRatio);
        switch (mode)
        {
            case CenterLayoutMode.Split:
                LogRow.Height = new GridLength(1 - clamped, GridUnitType.Star);
                LogRow.MinHeight = 120;
                PlotRow.Height = new GridLength(clamped, GridUnitType.Star);
                PlotRow.MinHeight = 120;
                ReceiveViewportSlot.Visibility = Visibility.Visible;
                WaveformContainer.Visibility = Visibility.Visible;
                WaveformSplitter.Visibility = Visibility.Visible;
                break;

            case CenterLayoutMode.PlotOnly:
                LogRow.Height = new GridLength(0);
                LogRow.MinHeight = 0;
                PlotRow.Height = new GridLength(1, GridUnitType.Star);
                PlotRow.MinHeight = 120;
                ReceiveViewportSlot.Visibility = Visibility.Collapsed;
                WaveformContainer.Visibility = Visibility.Visible;
                WaveformSplitter.Visibility = Visibility.Collapsed;
                break;

            default:
                LogRow.Height = new GridLength(1, GridUnitType.Star);
                LogRow.MinHeight = 120;
                PlotRow.Height = new GridLength(0);
                PlotRow.MinHeight = 0;
                ReceiveViewportSlot.Visibility = Visibility.Visible;
                WaveformContainer.Visibility = Visibility.Collapsed;
                WaveformSplitter.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void OnWaveformSplitterManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e) =>
        _waveformViewport.SetInteractiveResizeActive(true);

    private void OnWaveformSplitterPointerEnded(object sender, PointerRoutedEventArgs e) =>
        EndWaveformSplitterResize();

    private void OnWaveformSplitterManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e) =>
        EndWaveformSplitterResize();

    private void EndWaveformSplitterResize()
    {
        _waveformViewport.SetInteractiveResizeActive(false);
        CommitSplitRatio();
    }

    private void OnWaveformSplitterKeyUp(object sender, KeyRoutedEventArgs e) =>
        CommitSplitRatio();

    private void CommitSplitRatio()
    {
        if (_workspace.CenterLayout != CenterLayoutMode.Split)
        {
            return;
        }

        var total = LogRow.ActualHeight + PlotRow.ActualHeight;
        if (total <= 0)
        {
            return;
        }

        _workspace.WaveformSplitRatio = Math.Clamp(PlotRow.ActualHeight / total, MinPaneRatio, MaxPaneRatio);
    }
}
