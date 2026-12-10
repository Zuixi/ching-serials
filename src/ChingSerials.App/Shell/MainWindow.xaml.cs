using System.ComponentModel;
using System.Diagnostics;
using ChingSerials.App.Services;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Core.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation.Collections;

namespace ChingSerials.App.Shell;

public sealed partial class MainWindow : Window
{
    private const int DefaultWindowWidthDip = 1080;
    private const int DefaultWindowHeightDip = 700;
    private const int MinWindowWidthDip = 720;
    private const int MinWindowHeightDip = 480;

    private readonly IUiDispatcher _dispatcher;
    private readonly ILocalizationService _localization;
    private readonly IThemeService _themeService;
    private readonly IDialogService _dialogService;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly TabShellCoordinator _tabCoordinator;
    private readonly IPortDiscoveryService _discovery;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IDeviceProfileStore _profileStore;
    private readonly IQuickCommandStore _quickCommandStore;
    private readonly IAutoReplyRuleStore _autoReplyRuleStore;
    private readonly IForwardRuleStore _forwardRuleStore;
    private readonly ISendHistoryStore _sendHistoryStore;
    private readonly ISequenceDefinitionStore _sequenceDefinitionStore;
    private readonly IModbusConfigStore _modbusConfigStore;
    private readonly IStoragePaths _storagePaths;
    private readonly IUpdateStateStore _updateStateStore;
    private readonly IUpdateCoordinator _updateCoordinator;
    private readonly ChingSerials.App.Mcp.McpHostManager _mcpHostManager;
    private readonly Dictionary<Guid, TabBinding> _tabBindings = [];

    private bool _postActivationStarted;
    private bool _isMinimizedLaunch;
    private bool _isClosing;
    private int _lastRenderedDownloadPercent = -1;
    private bool _isSyncingTabs;
    private bool _isSyncingSelection;
    private bool _xamlRootSubscribed;
    private WindowBounds? _lastNormalBounds;
    private bool _applyingSavedBounds;
    private int _appliedMinWidth = -1;
    private int _appliedMinHeight = -1;

    public MainWindow(
        IUiDispatcher dispatcher,
        ILocalizationService localization,
        IThemeService themeService,
        IDialogService dialogService,
        ISettingsWindowService settingsWindowService,
        TabShellCoordinator tabCoordinator,
        IPortDiscoveryService discovery,
        IAppSettingsStore settingsStore,
        IDeviceProfileStore profileStore,
        IQuickCommandStore quickCommandStore,
        IAutoReplyRuleStore autoReplyRuleStore,
        IForwardRuleStore forwardRuleStore,
        ISendHistoryStore sendHistoryStore,
        ISequenceDefinitionStore sequenceDefinitionStore,
        IModbusConfigStore modbusConfigStore,
        IStoragePaths storagePaths,
        IUpdateStateStore updateStateStore,
        IUpdateCoordinator updateCoordinator,
        ChingSerials.App.Mcp.McpHostManager mcpHostManager)
    {
        _dispatcher = dispatcher;
        _localization = localization;
        _themeService = themeService;
        _dialogService = dialogService;
        _settingsWindowService = settingsWindowService;
        _tabCoordinator = tabCoordinator;
        _discovery = discovery;
        _settingsStore = settingsStore;
        _profileStore = profileStore;
        _quickCommandStore = quickCommandStore;
        _autoReplyRuleStore = autoReplyRuleStore;
        _forwardRuleStore = forwardRuleStore;
        _sendHistoryStore = sendHistoryStore;
        _sequenceDefinitionStore = sequenceDefinitionStore;
        _modbusConfigStore = modbusConfigStore;
        _storagePaths = storagePaths;
        _updateStateStore = updateStateStore;
        _updateCoordinator = updateCoordinator;
        _mcpHostManager = mcpHostManager;

        InitializeComponent();

        _dispatcher.Initialize(DispatcherQueue);
        _dialogService.AttachWindow(this);
        _themeService.AttachWindow(this);
        _settingsWindowService.AttachOwnerWindow(this);

        ConfigureWindowChrome();

        _tabCoordinator.TabsChanged += OnCoordinatorTabsChanged;
        _tabCoordinator.ActiveTabChanged += OnCoordinatorActiveTabChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        _updateCoordinator.StateChanged += OnUpdateStateChanged;
        Activated += OnWindowActivated;

        _ = _tabCoordinator.CreateSerialTab(activate: true);
        SyncTabsToView();
        SyncActiveTabSelection();
        UpdateWindowTitle();
        RefreshUpdateMenuUi(_updateCoordinator.CurrentState, force: true);
    }

    public Task<bool> ConfirmWindowCloseAsync(XamlRoot? targetXamlRoot = null) =>
        _tabCoordinator.ConfirmCloseAllTabsAsync(targetXamlRoot);

    public void MarkMinimizedLaunch() => _isMinimizedLaunch = true;

    public async Task PrepareForInstallerLaunchAsync()
    {
        try
        {
            await _settingsWindowService.CancelPendingPersistenceAsync();
            await _tabCoordinator.CancelPendingTabPersistenceAsync();
            await PersistWorkspaceSettingsAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed saving workspace state before update launch: {ex.Message}");
        }

        try
        {
            await _mcpHostManager.StopAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed stopping MCP host before update launch: {ex.Message}");
        }

        await _tabCoordinator.DisconnectAllTabsForUpdateAsync();
    }

    /// <summary>
    /// Starts post-activation initialization explicitly. Used by <c>--minimized</c>, where the
    /// window is shown without activation so <see cref="OnWindowActivated"/> may never fire.
    /// </summary>
    public void StartInitialization()
    {
        if (_postActivationStarted)
        {
            return;
        }

        _postActivationStarted = true;
        InitializeWorkspaceAsync().Forget();
    }

    public async Task ShutdownGracefullyAsync()
    {
        _isClosing = true;
        _tabCoordinator.TabsChanged -= OnCoordinatorTabsChanged;
        _tabCoordinator.ActiveTabChanged -= OnCoordinatorActiveTabChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _updateCoordinator.StateChanged -= OnUpdateStateChanged;
        Activated -= OnWindowActivated;
        AppWindow.Changed -= OnAppWindowChanged;

        ShellTabView.Loaded -= OnTabViewLoaded;
        ShellTabView.SizeChanged -= OnTabViewSizeChanged;
        ShellTabView.SelectionChanged -= OnTabSelectionChanged;
        ShellTabView.TabItemsChanged -= OnTabItemsChanged;
        TabStripHeaderRegion.SizeChanged -= OnDragRegionSizeChanged;
        CustomDragRegion.SizeChanged -= OnDragRegionSizeChanged;
        DetachTabStripLayoutWatchers();

        if (_xamlRootSubscribed && ShellTabView.XamlRoot is { } xamlRoot)
        {
            xamlRoot.Changed -= OnXamlRootChanged;
            _xamlRootSubscribed = false;
        }

        _settingsWindowService.CloseIfOpen();

        try
        {
            await _settingsWindowService.CancelPendingPersistenceAsync();
            await _tabCoordinator.CancelPendingTabPersistenceAsync();
            await PersistWorkspaceSettingsAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed saving workspace state during shutdown: {ex.Message}");
        }

        DetachAllTabBindings();

        try
        {
            await _mcpHostManager.StopAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed stopping the MCP host: {ex.Message}");
        }

        try
        {
            await _tabCoordinator.ShutdownAllTabsAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed shutting down open tabs: {ex.Message}");
        }

        try
        {
            _discovery.StopWatching();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed stopping port discovery during shutdown: {ex.Message}");
        }
    }

    private void OnTabViewLoaded(object sender, RoutedEventArgs e)
    {
        if (!_xamlRootSubscribed && ShellTabView.XamlRoot is { } xamlRoot)
        {
            xamlRoot.Changed += OnXamlRootChanged;
            _xamlRootSubscribed = true;
        }

        AttachTabStripLayoutWatchers();
        UpdateTabDragCapability();
        ScheduleDragRectanglesUpdate();
    }

    private void OnTabViewSizeChanged(object sender, SizeChangedEventArgs e) =>
        ScheduleDragRectanglesUpdate();

    private void OnDragRegionSizeChanged(object sender, SizeChangedEventArgs e) =>
        ScheduleDragRectanglesUpdate();

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdatePreferredMinimumForCurrentDisplay();
        ScheduleDragRectanglesUpdate();
    }

    private void OnAddTabButtonClick(TabView sender, object args) =>
        _ = _tabCoordinator.CreateSerialTab(activate: true);

    private void OnTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Tab?.Tag is Guid tabId)
        {
            _tabCoordinator.RequestCloseTabAsync(tabId).Forget();
        }
    }

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection)
        {
            return;
        }

        if (ShellTabView.SelectedItem is TabViewItem { Tag: Guid tabId })
        {
            _tabCoordinator.ActivateTab(tabId);
            UpdateWindowTitle();
        }
    }

    private void OnTabItemsChanged(TabView sender, IVectorChangedEventArgs args)
    {
        if (!_isSyncingTabs)
        {
            var orderedIds = ShellTabView.TabItems
                .OfType<TabViewItem>()
                .Select(static item => item.Tag)
                .OfType<Guid>()
                .ToArray();

            // WinUI raises ItemRemoved then ItemInserted during drag-reorder; wait until all tabs
            // are present before syncing order so the dragged tab isn't pushed to the end.
            if (orderedIds.Length == _tabCoordinator.OpenTabs.Count)
            {
                _tabCoordinator.SyncTabOrder(orderedIds);
            }
        }

        ScheduleDragRectanglesUpdate();
    }

    private void OnNewTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = _tabCoordinator.CreateSerialTab(activate: true);
    }

    private void OnShortcutsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ShowShortcutsAsync().Forget();
    }

    private void OnShortcutsMenuItemClick(object sender, RoutedEventArgs e) => ShowShortcutsAsync().Forget();

    private async Task ShowShortcutsAsync()
    {
        var rows = new StackPanel { Spacing = 4 };
        foreach (var line in _localization.GetString("Shortcuts_Body").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t', 2);
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var key = new TextBlock
            {
                Text = parts[0],
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            };
            var description = new TextBlock { Text = parts.Length > 1 ? parts[1] : string.Empty, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(description, 1);
            row.Children.Add(key);
            row.Children.Add(description);
            rows.Children.Add(row);
        }

        var dialog = new ContentDialog
        {
            Title = _localization.GetString("Shortcuts_DialogTitle"),
            CloseButtonText = _localization.GetString("Shortcuts_CloseButton"),
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = rows, MaxHeight = 420 },
        };
        await _dialogService.ShowContentDialogAsync(dialog);
    }

    private void OnNewBusMonitorTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = _tabCoordinator.CreateBusMonitorTab(activate: true);
    }

    private void OnNewSerialTabMenuItemClick(object sender, RoutedEventArgs e) =>
        _ = _tabCoordinator.CreateSerialTab(activate: true);

    private void OnNewBusMonitorTabMenuItemClick(object sender, RoutedEventArgs e) =>
        _ = _tabCoordinator.CreateBusMonitorTab(activate: true);

    private void OnNewWindowAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!_isClosing)
        {
            LaunchNewWindow();
        }
    }

    private void OnNewWindowMenuItemClick(object sender, RoutedEventArgs e) => LaunchNewWindow();

    private void OnSettingsMenuItemClick(object sender, RoutedEventArgs e) =>
        _settingsWindowService.ShowOrActivate();

    private void OnOpenDataFolderMenuItemClick(object sender, RoutedEventArgs e) =>
        _dialogService.OpenFolderInExplorer(_storagePaths.DataDirectory);

    private void OnUpdateMenuItemClick(object sender, RoutedEventArgs e)
    {
        var state = _updateCoordinator.CurrentState;
        var shouldTriggerCheck = state.Flavor != InstallationFlavor.Store
            && state.Status is UpdateUiStatus.Idle or UpdateUiStatus.UpToDate or UpdateUiStatus.Error;
        _settingsWindowService.ShowAbout(triggerUpdateCheck: shouldTriggerCheck);
    }

    private void OnHelpDocsMenuItemClick(object sender, RoutedEventArgs e) =>
        OpenExternalUrl(UpdateHostPolicy.DocsPageUri);

    private void OnReportIssueMenuItemClick(object sender, RoutedEventArgs e) =>
        OpenExternalUrl(UpdateHostPolicy.IssuesPageUri);

    private void OnAboutMenuItemClick(object sender, RoutedEventArgs e) =>
        _settingsWindowService.ShowAbout(triggerUpdateCheck: false);

    private static void LaunchNewWindow()
    {
        string? targetPath = null;
        if (WindowsPackageIdentity.Current.IsPackaged)
        {
            targetPath = WindowsPackageIdentity.TryResolveExistingAppExecutionAliasPath(
                WindowsPackageIdentity.AppExecutionAliasName);
        }

        if (targetPath is null)
        {
            var appExePath = Path.Combine(AppContext.BaseDirectory, "ChingSerials.App.exe");
            targetPath = File.Exists(appExePath) ? appExePath : null;
        }
        if (targetPath is null)
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath)
                && !string.Equals(Path.GetFileName(processPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                targetPath = processPath;
            }
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = false,
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed launching new window '{targetPath}': {ex.Message}");
        }
    }

    private static void OpenExternalUrl(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed opening URL '{uri}': {ex.Message}");
        }
    }

    private async Task PersistWorkspaceSettingsAsync()
    {
        var activeTab = _tabCoordinator.ActiveTab;
        var activeSerial = _tabCoordinator.ActiveSerialWorkspace;
        var activeHost = _tabCoordinator.GetActiveWorkbenchHost();
        var display = activeTab?.DisplayOptions;
        var capturedBounds = CaptureWindowBounds();

        var language = _localization.CurrentLanguage;
        var theme = _themeService.CurrentTheme;

        await _settingsStore.UpdateAsync(current => current with
        {
            Language = language,
            Theme = theme,
            ViewportFontSize = display?.FontSize ?? current.ViewportFontSize,
            ViewportFontFamily = display?.FontFamily ?? current.ViewportFontFamily,
            ShowTimestamps = display?.ShowTimestamps ?? current.ShowTimestamps,
            ShowTxFrames = activeSerial?.DisplayOptions.ShowTxFrames ?? current.ShowTxFrames,
            ParseAnsiColors = display?.ParseAnsiColors ?? current.ParseAnsiColors,
            EnterSends = activeSerial?.EnterSends ?? current.EnterSends,
            AutoReconnect = activeSerial?.Session.AutoReconnectEnabled ?? current.AutoReconnect,
            IsToolShelfOpen = activeHost?.ViewModel.IsToolShelfOpen ?? current.IsToolShelfOpen,
            ActiveToolPanelId = activeHost?.ViewModel.ActiveToolPanelId ?? current.ActiveToolPanelId,
            ToolShelfWidth = activeHost?.ViewModel.ToolShelfWidth ?? current.ToolShelfWidth,
            MainWindowBounds = capturedBounds ?? current.MainWindowBounds,
        });
    }

    private void OnCloseTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_tabCoordinator.ActiveTab is { } activeTab)
        {
            _tabCoordinator.RequestCloseTabAsync(activeTab.TabId).Forget();
        }
    }

    private void OnNextTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _tabCoordinator.ActivateAdjacentTab(+1);
    }

    private void OnPreviousTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _tabCoordinator.ActivateAdjacentTab(-1);
    }

    private void OnCoordinatorTabsChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            if (_isClosing)
            {
                return;
            }

            SyncTabsToView();
            SyncActiveTabSelection();
            UpdateWindowTitle();
            ScheduleDragRectanglesUpdate();
        });

    private void OnCoordinatorActiveTabChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            if (_isClosing)
            {
                return;
            }

            SyncActiveTabSelection();
            UpdateWindowTitle();
        });

    private void SyncTabsToView()
    {
        var openTabs = _tabCoordinator.OpenTabs;
        var openIds = openTabs.Select(static t => t.TabId).ToHashSet();
        var headerTemplate = (DataTemplate)RootGrid.Resources["ShellTabHeaderTemplate"];

        _isSyncingTabs = true;
        _isSyncingSelection = true;
        try
        {
            // Remove TabViewItems whose workspace was closed.
            for (var i = ShellTabView.TabItems.Count - 1; i >= 0; i--)
            {
                if (ShellTabView.TabItems[i] is TabViewItem { Tag: Guid existingId } && !openIds.Contains(existingId))
                {
                    ShellTabView.TabItems.RemoveAt(i);
                    DetachTabBinding(existingId);
                }
            }

            // Ensure every open tab has a TabViewItem in exact coordinator order.
            for (var i = 0; i < openTabs.Count; i++)
            {
                var workspace = openTabs[i];
                if (!_tabBindings.TryGetValue(workspace.TabId, out var binding))
                {
                    binding = CreateTabBinding(workspace, headerTemplate);
                    _tabBindings[workspace.TabId] = binding;
                }

                var currentIndex = ShellTabView.TabItems.IndexOf(binding.Item);
                if (currentIndex < 0)
                {
                    ShellTabView.TabItems.Insert(Math.Min(i, ShellTabView.TabItems.Count), binding.Item);
                }
                else if (currentIndex != i)
                {
                    ShellTabView.TabItems.RemoveAt(currentIndex);
                    ShellTabView.TabItems.Insert(Math.Min(i, ShellTabView.TabItems.Count), binding.Item);
                }
            }
        }
        finally
        {
            _isSyncingTabs = false;
            _isSyncingSelection = false;
        }

        UpdateTabDragCapability();
    }

    private void UpdateTabDragCapability()
    {
        var canReorder = _tabCoordinator.OpenTabs.Count > 1;
        if (ShellTabView.CanReorderTabs != canReorder)
        {
            ShellTabView.CanReorderTabs = canReorder;
        }

        if (ShellTabView.CanDragTabs)
        {
            ShellTabView.CanDragTabs = false;
        }
    }

    private void SyncActiveTabSelection()
    {
        var activeTab = _tabCoordinator.ActiveTab;
        if (activeTab is null || !_tabBindings.TryGetValue(activeTab.TabId, out var binding))
        {
            return;
        }

        if (ReferenceEquals(ShellTabView.SelectedItem, binding.Item))
        {
            return;
        }

        _isSyncingSelection = true;
        try
        {
            ShellTabView.SelectedItem = binding.Item;
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }

    private TabBinding CreateTabBinding(ITabWorkspaceBase workspace, DataTemplate headerTemplate)
    {
        var header = new ShellTabHeader(workspace.TabId);
        header.Refresh(workspace, _localization);

        var host = _tabCoordinator.GetOrCreateTabContent(workspace.TabId);
        var item = new TabViewItem
        {
            Tag = workspace.TabId,
            Header = header,
            HeaderTemplate = headerTemplate,
            Content = host,
            IsClosable = true,
        };

        void OnMetadataChanged(object? sender, EventArgs args) =>
            _dispatcher.Enqueue(() =>
            {
                if (!_isClosing && _tabBindings.ContainsKey(workspace.TabId))
                {
                    header.Refresh(workspace, _localization);
                    if (_tabCoordinator.ActiveTab?.TabId == workspace.TabId)
                    {
                        UpdateWindowTitle();
                    }
                }
            });

        workspace.TabMetadataChanged += OnMetadataChanged;
        return new TabBinding(workspace, header, item, OnMetadataChanged);
    }

    private void DetachTabBinding(Guid tabId)
    {
        if (_tabBindings.Remove(tabId, out var binding))
        {
            binding.Workspace.TabMetadataChanged -= binding.MetadataHandler;
            binding.Item.Content = null;
        }
    }

    private void DetachAllTabBindings()
    {
        _isSyncingTabs = true;
        _isSyncingSelection = true;
        try
        {
            ShellTabView.TabItems.Clear();
            foreach (var binding in _tabBindings.Values)
            {
                binding.Workspace.TabMetadataChanged -= binding.MetadataHandler;
                binding.Item.Content = null;
            }

            _tabBindings.Clear();
        }
        finally
        {
            _isSyncingTabs = false;
            _isSyncingSelection = false;
        }
    }

    private void UpdateWindowTitle()
    {
        var appName = _localization.GetString("App_DisplayName");
        var activeTitle = _tabCoordinator.ActiveTab?.TabTitle;
        Title = string.IsNullOrWhiteSpace(activeTitle)
            ? appName
            : $"{activeTitle} — {appName}";
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_postActivationStarted)
        {
            return;
        }

        _postActivationStarted = true;
        // Post-activation async initialization so the window paints first (< 600 ms budget).
        InitializeWorkspaceAsync().Forget();
    }

    private async Task InitializeWorkspaceAsync()
    {
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            // Phase 0 (critical path): load only what is required to render the workbench and
            // make the Connect button immediately usable, while enumerating ports off the UI thread.
            var settingsTask = _settingsStore.LoadAsync();
            var profilesTask = _profileStore.LoadAsync();
            var initialPortsTask = Task.Run(() => _discovery.GetPorts());

            // Phase 1 (deferred): kick off secondary panel/history/update stores in parallel
            // without blocking initial port readiness or first connect.
            var deferredStoresTask = Task.WhenAll(
                _updateStateStore.LoadAsync(),
                _quickCommandStore.LoadAsync(),
                _autoReplyRuleStore.LoadAsync(),
                _forwardRuleStore.LoadAsync(),
                _sendHistoryStore.LoadAsync(),
                _sequenceDefinitionStore.LoadAsync(),
                _modbusConfigStore.LoadAsync());

            await Task.WhenAll(settingsTask, profilesTask, initialPortsTask);
            var initialPorts = await initialPortsTask;
            var p0Ms = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            Trace.TraceInformation($"[ChingSerials.App] Startup P0 ready in {p0Ms:F1} ms ({initialPorts.Count} port(s)).");

            var settings = _settingsStore.Current;
            _dispatcher.Enqueue(() =>
            {
                if (_isClosing)
                {
                    return;
                }

                ApplySavedWindowBounds(settings.MainWindowBounds);
                _localization.SetLanguage(settings.Language);
                _themeService.ApplyTheme(settings.Theme);
                _tabCoordinator.InitializeOpenTabsFromSettings(settings, initialPorts);
                RefreshAllTabHeaders();
                UpdateWindowTitle();
                ScheduleDragRectanglesUpdate();
            });

            if (!_isClosing)
            {
                // Reuses the P0 discovery snapshot internally (zero duplicate CfgMgr32 pass).
                _discovery.StartWatching();

                // Warm up RJCP.SerialPortStream off the UI thread before the user clicks Connect.
                _ = Task.Run(SerialPortStreamTransport.WarmUp);

                await deferredStoresTask;
                var totalInitMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                Trace.TraceInformation($"[ChingSerials.App] Startup P1 complete in {totalInitMs:F1} ms.");

                if (!_isClosing)
                {
                    _updateCoordinator.ScheduleStartupCheckIfEligible(_isMinimizedLaunch);
                    try
                    {
                        await _mcpHostManager.StartAsync();
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceError($"[ChingSerials.App] Failed starting the MCP host: {ex}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.App] Post-activation initialization failed: {ex}");
        }
    }

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            if (_isClosing)
            {
                return;
            }

            RefreshAllTabHeaders();
            UpdateWindowTitle();
            RefreshUpdateMenuUi(_updateCoordinator.CurrentState, force: true);
        });

    private void OnUpdateStateChanged(object? sender, UpdateUiState state)
    {
        if (_isClosing)
        {
            return;
        }

        RefreshUpdateMenuUi(state, force: false);
    }

    private void RefreshUpdateMenuUi(UpdateUiState state, bool force)
    {
        if (state.Flavor == InstallationFlavor.Store)
        {
            _lastRenderedDownloadPercent = -1;
            UpdateIndicatorDot.Visibility = Visibility.Collapsed;
            UpdateMenuItem.Text = _localization.GetString("MainWindow_StoreUpdatesMenuItem");
            var storeBaseTooltip = _localization.GetString("MainWindow_AppMenuButton.ToolTipService.ToolTip");
            ToolTipService.SetToolTip(AppMenuButton, storeBaseTooltip);
            AutomationProperties.SetName(AppMenuButton, storeBaseTooltip);
            return;
        }

        var showDot = state.HasActiveIndicator;
        UpdateIndicatorDot.Visibility = showDot ? Visibility.Visible : Visibility.Collapsed;

        var versionText = state.AvailableRelease?.Version.ToString() ?? string.Empty;
        string itemText;
        switch (state.Status)
        {
            case UpdateUiStatus.UpdateAvailable when !string.IsNullOrEmpty(versionText):
                _lastRenderedDownloadPercent = -1;
                itemText = _localization.Format("MainWindow_UpdateAvailableMenuFormat", versionText);
                break;

            case UpdateUiStatus.Downloading when !string.IsNullOrEmpty(versionText):
                var percent = state.DownloadProgress?.Percent is { } rawPercent
                    ? (int)Math.Round(Math.Clamp(rawPercent, 0, 100))
                    : -2;
                if (!force && percent == _lastRenderedDownloadPercent)
                {
                    return;
                }

                _lastRenderedDownloadPercent = percent;
                itemText = percent >= 0
                    ? _localization.Format("MainWindow_UpdateDownloadingPercentMenuFormat", versionText, percent)
                    : _localization.Format("MainWindow_UpdateDownloadingMenuFormat", versionText);
                break;

            case UpdateUiStatus.Verifying when !string.IsNullOrEmpty(versionText):
                _lastRenderedDownloadPercent = -1;
                itemText = _localization.Format("MainWindow_UpdateVerifyingMenuFormat", versionText);
                break;

            case UpdateUiStatus.ReadyToApply when !string.IsNullOrEmpty(versionText):
                _lastRenderedDownloadPercent = -1;
                itemText = _localization.Format("MainWindow_UpdateReadyMenuFormat", versionText);
                break;

            default:
                _lastRenderedDownloadPercent = -1;
                itemText = _localization.GetString("MainWindow_CheckUpdatesMenuItem");
                break;
        }

        UpdateMenuItem.Text = itemText;

        var baseTooltip = _localization.GetString("MainWindow_AppMenuButton.ToolTipService.ToolTip");
        var fullTooltip = showDot ? $"{baseTooltip} — {itemText}" : baseTooltip;
        ToolTipService.SetToolTip(AppMenuButton, fullTooltip);
        AutomationProperties.SetName(AppMenuButton, fullTooltip);
    }

    private void RefreshAllTabHeaders()
    {
        foreach (var binding in _tabBindings.Values)
        {
            binding.Header.Refresh(binding.Workspace, _localization);
        }
    }

    private sealed class TabBinding(
        ITabWorkspaceBase workspace,
        ShellTabHeader header,
        TabViewItem item,
        EventHandler metadataHandler)
    {
        public ITabWorkspaceBase Workspace { get; } = workspace;

        public ShellTabHeader Header { get; } = header;

        public TabViewItem Item { get; } = item;

        public EventHandler MetadataHandler { get; } = metadataHandler;
    }
}
