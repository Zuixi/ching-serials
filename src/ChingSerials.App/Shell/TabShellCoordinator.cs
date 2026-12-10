using System.Diagnostics;
using ChingSerials.App.Services;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

public sealed class TabShellCoordinator : ITabShellCoordinator, IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPortLeaseRegistry _leaseRegistry;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IDialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly Lock _lock = new();
    private readonly List<TabEntry> _tabs = [];
    private readonly HashSet<Guid> _closingTabIds = [];

    private TabEntry? _activeTab;
    private bool _initialDemoModeConsumed;
    private bool _settingsLoaded;
    private bool _disposed;

    public TabShellCoordinator(
        IServiceScopeFactory scopeFactory,
        IPortLeaseRegistry leaseRegistry,
        IAppSettingsStore settingsStore,
        IDialogService dialogService,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(leaseRegistry);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(localization);

        _scopeFactory = scopeFactory;
        _leaseRegistry = leaseRegistry;
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _localization = localization;
    }

    internal bool InitialDemoMode { get; set; }

    public IReadOnlyList<ITabWorkspaceBase> OpenTabs
    {
        get
        {
            lock (_lock)
            {
                return _tabs.Select(static t => t.Workspace).ToArray();
            }
        }
    }

    public ITabWorkspaceBase? ActiveTab
    {
        get
        {
            lock (_lock)
            {
                return _activeTab?.Workspace;
            }
        }
    }

    public ISessionWorkspace? ActiveSerialWorkspace => ActiveTab as ISessionWorkspace;

    public IMessenger? ActiveTabMessenger
    {
        get
        {
            lock (_lock)
            {
                return _activeTab?.Messenger;
            }
        }
    }

    public event EventHandler? ActiveTabChanged;

    public event EventHandler? TabsChanged;

    public Guid CreateSerialTab(bool activate = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var entry = CreateTabEntry(TabKind.SerialSession, allowInitialDemoMode: true);
        AddTabEntry(entry, activate);
        return entry.TabId;
    }

    public Guid CreateBusMonitorTab(bool activate = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var entry = CreateTabEntry(TabKind.BusMonitor, allowInitialDemoMode: false);
        AddTabEntry(entry, activate);
        return entry.TabId;
    }

    private void AddTabEntry(TabEntry entry, bool activate)
    {
        var activeChanged = false;
        lock (_lock)
        {
            _tabs.Add(entry);
            if (activate || _activeTab is null)
            {
                _activeTab = entry;
                activeChanged = true;
            }
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        if (activeChanged)
        {
            ActiveTabChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool ActivateTab(Guid tabId)
    {
        var changed = false;
        lock (_lock)
        {
            var target = _tabs.FirstOrDefault(t => t.TabId == tabId);
            if (target is null)
            {
                return false;
            }

            if (!ReferenceEquals(_activeTab, target))
            {
                _activeTab = target;
                changed = true;
            }
        }

        if (changed)
        {
            ActiveTabChanged?.Invoke(this, EventArgs.Empty);
        }

        return true;
    }

    public async Task<bool> RequestCloseTabAsync(Guid tabId)
    {
        TabEntry? target;
        lock (_lock)
        {
            if (_disposed || !_closingTabIds.Add(tabId))
            {
                return false;
            }

            target = _tabs.FirstOrDefault(t => t.TabId == tabId);
            if (target is null)
            {
                _closingTabIds.Remove(tabId);
                return false;
            }
        }

        try
        {
            if (target.Workspace.HasActiveWorkForCloseConfirmation)
            {
                var confirmed = await ConfirmCloseSingleTabAsync(target.Workspace.TabTitle);
                if (!confirmed)
                {
                    return false;
                }
            }

            var needsReplacement = false;
            lock (_lock)
            {
                if (_disposed || !_tabs.Contains(target))
                {
                    return false;
                }

                needsReplacement = _tabs.Count == 1;
            }

            TabEntry? replacement = needsReplacement
                ? CreateTabEntry(TabKind.SerialSession, allowInitialDemoMode: false)
                : null;

            var activeChanged = false;
            var removed = false;
            lock (_lock)
            {
                var index = _tabs.IndexOf(target);
                if (!_disposed && index >= 0)
                {
                    if (_tabs.Count == 1)
                    {
                        replacement ??= CreateTabEntry(TabKind.SerialSession, allowInitialDemoMode: false);
                        _tabs[0] = replacement;
                        _activeTab = replacement;
                        activeChanged = true;
                        replacement = null;
                    }
                    else
                    {
                        _tabs.RemoveAt(index);
                        if (ReferenceEquals(_activeTab, target))
                        {
                            _activeTab = _tabs[Math.Min(index, _tabs.Count - 1)];
                            activeChanged = true;
                        }
                    }

                    removed = true;
                }
            }

            if (replacement is not null)
            {
                await DisposeTabEntryAsync(replacement);
            }

            if (!removed)
            {
                return false;
            }

            TabsChanged?.Invoke(this, EventArgs.Empty);
            if (activeChanged)
            {
                ActiveTabChanged?.Invoke(this, EventArgs.Empty);
            }

            await DisposeTabEntryAsync(target);
            return true;
        }
        finally
        {
            lock (_lock)
            {
                _closingTabIds.Remove(tabId);
            }
        }
    }

    internal bool ActivateAdjacentTab(int delta)
    {
        var changed = false;
        lock (_lock)
        {
            if (_tabs.Count <= 1)
            {
                return false;
            }

            var currentIndex = _activeTab is null ? 0 : _tabs.IndexOf(_activeTab);
            if (currentIndex < 0)
            {
                currentIndex = 0;
            }

            var nextIndex = ((currentIndex + delta) % _tabs.Count + _tabs.Count) % _tabs.Count;
            if (!ReferenceEquals(_activeTab, _tabs[nextIndex]))
            {
                _activeTab = _tabs[nextIndex];
                changed = true;
            }
        }

        if (changed)
        {
            ActiveTabChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    internal void SyncTabOrder(IReadOnlyList<Guid> orderedTabIds)
    {
        ArgumentNullException.ThrowIfNull(orderedTabIds);

        lock (_lock)
        {
            if (_tabs.Count <= 1 || orderedTabIds.Count == 0)
            {
                return;
            }

            var byId = _tabs.ToDictionary(static t => t.TabId);
            var reordered = new List<TabEntry>(_tabs.Count);
            foreach (var id in orderedTabIds)
            {
                if (byId.Remove(id, out var entry))
                {
                    reordered.Add(entry);
                }
            }

            foreach (var remaining in byId.Values)
            {
                reordered.Add(remaining);
            }

            if (reordered.Count == _tabs.Count)
            {
                _tabs.Clear();
                _tabs.AddRange(reordered);
            }
        }
    }

    internal async Task<bool> ConfirmCloseAllTabsAsync(XamlRoot? targetXamlRoot = null)
    {
        ITabWorkspaceBase[] activeWorkTabs;
        lock (_lock)
        {
            activeWorkTabs = _tabs
                .Select(static t => t.Workspace)
                .Where(static w => w.HasActiveWorkForCloseConfirmation)
                .ToArray();
        }

        if (activeWorkTabs.Length == 0)
        {
            return true;
        }

        var message = activeWorkTabs.Length == 1
            ? _localization.Format("Dialog_CloseWindowSingleActiveFormat", activeWorkTabs[0].TabTitle)
            : _localization.Format("Dialog_CloseWindowMultiActiveFormat", activeWorkTabs.Length);

        var dialog = new ContentDialog
        {
            Title = _localization.GetString("Dialog_CloseWindowTitle"),
            Content = message,
            PrimaryButtonText = _localization.GetString("Dialog_CloseWindowConfirm"),
            CloseButtonText = _localization.GetString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        return await _dialogService.ShowContentDialogAsync(dialog, targetXamlRoot) == ContentDialogResult.Primary;
    }

    internal async Task DisconnectAllTabsForUpdateAsync()
    {
        TabEntry[] snapshot;
        lock (_lock)
        {
            snapshot = _tabs.ToArray();
        }

        foreach (var entry in snapshot)
        {
            try
            {
                if (entry.Workspace is ISessionWorkspace serial)
                {
                    await serial.StopLoopbackFloodAsync();
                    await serial.PeriodicSender.StopAsync();
                    await serial.SequenceRunner.StopAsync();
                    await serial.StopInteractiveSequenceAsync();
                    await serial.StopForwardingAsync();
                    await serial.Recorder.StopAsync();
                    await serial.PersistActiveProfileAsync();
                    await serial.DisconnectAsync();
                }
                else if (entry.Workspace is IBusMonitorWorkspace bus)
                {
                    await bus.StopMonitoringAsync();
                    await bus.Recorder.StopAsync();
                }
                else
                {
                    await entry.Workspace.Recorder.StopAsync();
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[ChingSerials.App] Failed stopping active work on tab {entry.TabId} before update: {ex.Message}");
            }
        }
    }

    internal UserControl? GetOrCreateTabContent(Guid tabId)
    {
        TabEntry? entry;
        bool settingsLoaded;
        lock (_lock)
        {
            entry = _tabs.FirstOrDefault(t => t.TabId == tabId);
            settingsLoaded = _settingsLoaded;
        }

        if (entry is null)
        {
            return null;
        }

        if (entry.Workspace.Kind == TabKind.BusMonitor)
        {
            if (entry.BusHostView is null)
            {
                var host = new BusMonitorHost(entry.Scope.ServiceProvider);
                entry.BusHostView = host;
                if (settingsLoaded)
                {
                    host.InitializeAfterSettingsLoaded(_settingsStore.Current);
                }
            }

            return entry.BusHostView;
        }

        if (entry.HostView is null)
        {
            var host = new WorkbenchHost(entry.Scope.ServiceProvider);
            entry.HostView = host;
            if (settingsLoaded)
            {
                host.InitializeAfterSettingsLoaded(_settingsStore.Current);
            }
        }

        return entry.HostView;
    }

    internal WorkbenchHost? GetActiveWorkbenchHost()
    {
        TabEntry? entry;
        lock (_lock)
        {
            entry = _activeTab;
        }

        return entry?.HostView;
    }

    internal void InitializeOpenTabsFromSettings(AppSettings settings, IReadOnlyList<PortDescriptor>? preloadedPorts = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        TabEntry[] snapshot;
        lock (_lock)
        {
            _settingsLoaded = true;
            snapshot = [.. _tabs];
        }

        foreach (var entry in snapshot)
        {
            entry.Workspace.Frames.SetCapacity(Math.Max(500, settings.MaxBufferedFrames));
            entry.Workspace.UpdateDisplayOptions(d => d with
            {
                FontSize = settings.ViewportFontSize,
                FontFamily = settings.ViewportFontFamily,
                ShowTimestamps = settings.ShowTimestamps,
                ShowTxFrames = settings.ShowTxFrames,
                ParseAnsiColors = settings.ParseAnsiColors,
            });

            if (entry.Workspace is ISessionWorkspace serial)
            {
                serial.EnterSends = settings.EnterSends;
                serial.Session.AutoReconnectEnabled = settings.AutoReconnect;
            }
            else if (entry.Workspace is IBusMonitorWorkspace bus)
            {
                bus.MonitorSession.AutoReconnectEnabled = settings.AutoReconnect;
            }

            entry.HostView?.InitializeAfterSettingsLoaded(settings, preloadedPorts);
            entry.BusHostView?.InitializeAfterSettingsLoaded(settings);
        }
    }

    internal async Task CancelPendingTabPersistenceAsync()
    {
        TabEntry[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _tabs];
        }

        foreach (var entry in snapshot)
        {
            if (entry.HostView is { } host)
            {
                await host.ViewModel.CancelPendingShelfPersistenceAsync();
                await host.CancelPendingZoomPersistenceAsync();
            }

            if (entry.BusHostView is { } busHost)
            {
                await busHost.CancelPendingZoomPersistenceAsync();
            }
        }
    }

    internal async Task ShutdownAllTabsAsync()
    {
        TabEntry[] snapshot;
        var hadActive = false;

        lock (_lock)
        {
            snapshot = [.. _tabs];
            _tabs.Clear();
            hadActive = _activeTab is not null;
            _activeTab = null;
        }

        foreach (var entry in snapshot)
        {
            await DisposeTabEntryAsync(entry);
        }

        if (snapshot.Length > 0)
        {
            TabsChanged?.Invoke(this, EventArgs.Empty);
        }

        if (hadActive)
        {
            ActiveTabChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await ShutdownAllTabsAsync();
    }

    private TabEntry CreateTabEntry(TabKind kind, bool allowInitialDemoMode)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        var workspaceResolved = false;
        try
        {
            // Tell the scoped ITabWorkspaceBase factory which concrete workspace this tab owns.
            scope.ServiceProvider.GetRequiredService<TabScopeContext>().Kind = kind;
            var messenger = scope.ServiceProvider.GetRequiredService<IMessenger>();
            var workspace = scope.ServiceProvider.GetRequiredService<ITabWorkspaceBase>();
            workspaceResolved = true;

            var shouldApplyInitialDemo = false;
            if (allowInitialDemoMode && kind == TabKind.SerialSession)
            {
                lock (_lock)
                {
                    if (InitialDemoMode && !_initialDemoModeConsumed)
                    {
                        _initialDemoModeConsumed = true;
                        shouldApplyInitialDemo = true;
                    }
                }
            }

            if (shouldApplyInitialDemo && workspace is ISessionWorkspace serialWorkspace)
            {
                serialWorkspace.IsDemoMode = true;
            }

            return new TabEntry(workspace.TabId, scope, workspace, messenger);
        }
        catch
        {
            if (workspaceResolved)
            {
                // Workspaces implement IAsyncDisposable only; avoid sync scope.Dispose() masking the original error.
                DisposeScopeInBackgroundAsync(scope).Forget();
            }
            else
            {
                scope.Dispose();
            }

            throw;
        }
    }

    private async Task<bool> ConfirmCloseSingleTabAsync(string tabTitle)
    {
        var displayTitle = string.IsNullOrWhiteSpace(tabTitle)
            ? _localization.GetString("Tab_NewSessionTitle")
            : tabTitle;

        var dialog = new ContentDialog
        {
            Title = _localization.GetString("Dialog_CloseTabTitle"),
            Content = _localization.Format("Dialog_CloseTabActiveWorkFormat", displayTitle),
            PrimaryButtonText = _localization.GetString("Dialog_CloseTabConfirm"),
            CloseButtonText = _localization.GetString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        return await _dialogService.ShowContentDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task DisposeTabEntryAsync(TabEntry entry)
    {
        try
        {
            if (entry.Workspace is ISessionWorkspace serial)
            {
                await serial.StopLoopbackFloodAsync();
                await serial.PeriodicSender.StopAsync();
                await serial.SequenceRunner.StopAsync();
                await serial.StopInteractiveSequenceAsync();
                await serial.Recorder.StopAsync();
                await serial.PersistActiveProfileAsync();
                await serial.DisconnectAsync();
            }
            else if (entry.Workspace is IBusMonitorWorkspace bus)
            {
                await bus.StopMonitoringAsync();
                await bus.Recorder.StopAsync();
            }
            else
            {
                await entry.Workspace.Recorder.StopAsync();
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed graceful tab teardown for {entry.TabId}: {ex.Message}");
        }
        finally
        {
            _leaseRegistry.ReleaseAllForTab(entry.TabId);
            await entry.Scope.DisposeAsync();
        }
    }

    private static async Task DisposeScopeInBackgroundAsync(AsyncServiceScope scope)
    {
        try
        {
            await scope.DisposeAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed async scope rollback during tab creation: {ex.Message}");
        }
    }

    private sealed class TabEntry(
        Guid tabId,
        AsyncServiceScope scope,
        ITabWorkspaceBase workspace,
        IMessenger messenger)
    {
        public Guid TabId { get; } = tabId;

        public AsyncServiceScope Scope { get; } = scope;

        public ITabWorkspaceBase Workspace { get; } = workspace;

        public IMessenger Messenger { get; } = messenger;

        public WorkbenchHost? HostView { get; set; }

        public BusMonitorHost? BusHostView { get; set; }
    }
}
