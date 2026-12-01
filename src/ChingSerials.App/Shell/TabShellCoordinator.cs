using System.Diagnostics;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.App.Shell;

public sealed class TabShellCoordinator : ITabShellCoordinator, IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPortLeaseRegistry _leaseRegistry;
    private readonly Lock _lock = new();
    private readonly List<TabEntry> _tabs = [];

    private TabEntry? _activeTab;
    private bool _initialDemoModeConsumed;
    private bool _disposed;

    public TabShellCoordinator(
        IServiceScopeFactory scopeFactory,
        IPortLeaseRegistry leaseRegistry)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(leaseRegistry);

        _scopeFactory = scopeFactory;
        _leaseRegistry = leaseRegistry;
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

        var scope = _scopeFactory.CreateAsyncScope();
        var workspaceResolved = false;
        try
        {
            var messenger = scope.ServiceProvider.GetRequiredService<IMessenger>();
            var workspace = scope.ServiceProvider.GetRequiredService<ISessionWorkspace>();
            workspaceResolved = true;

            var shouldApplyInitialDemo = false;
            lock (_lock)
            {
                if (InitialDemoMode && !_initialDemoModeConsumed)
                {
                    _initialDemoModeConsumed = true;
                    shouldApplyInitialDemo = true;
                }
            }

            if (shouldApplyInitialDemo)
            {
                workspace.IsDemoMode = true;
            }

            var entry = new TabEntry(workspace.TabId, scope, workspace, messenger);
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

            return entry.TabId;
        }
        catch
        {
            if (workspaceResolved)
            {
                // ISessionWorkspace implements IAsyncDisposable only; avoid sync scope.Dispose() masking the original error.
                _ = DisposeScopeInBackgroundAsync(scope);
            }
            else
            {
                scope.Dispose();
            }

            throw;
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
        TabEntry? removed;
        var activeChanged = false;

        lock (_lock)
        {
            var index = _tabs.FindIndex(t => t.TabId == tabId);
            if (index < 0)
            {
                return false;
            }

            removed = _tabs[index];
            _tabs.RemoveAt(index);

            if (ReferenceEquals(_activeTab, removed))
            {
                _activeTab = _tabs.Count > 0 ? _tabs[Math.Min(index, _tabs.Count - 1)] : null;
                activeChanged = true;
            }
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        if (activeChanged)
        {
            ActiveTabChanged?.Invoke(this, EventArgs.Empty);
        }

        await DisposeTabEntryAsync(removed);
        return true;
    }

    internal WorkbenchHost? GetOrCreateWorkbenchHost(Guid tabId)
    {
        TabEntry? entry;
        lock (_lock)
        {
            entry = _tabs.FirstOrDefault(t => t.TabId == tabId);
        }

        if (entry is null)
        {
            return null;
        }

        entry.HostView ??= new WorkbenchHost(entry.Scope.ServiceProvider);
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

    internal void InitializeOpenTabsFromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        TabEntry[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _tabs];
        }

        foreach (var entry in snapshot)
        {
            entry.Workspace.Frames.SetCapacity(Math.Max(500, settings.MaxBufferedFrames));
            entry.Workspace.UpdateDisplayOptions(d => d with
            {
                FontSize = settings.ViewportFontSize,
                ShowTimestamps = settings.ShowTimestamps,
                ShowTxFrames = settings.ShowTxFrames,
                ParseAnsiColors = settings.ParseAnsiColors,
            });

            if (entry.Workspace is ISessionWorkspace serial)
            {
                serial.EnterSends = settings.EnterSends;
                serial.Session.AutoReconnectEnabled = settings.AutoReconnect;
            }

            entry.HostView?.InitializeAfterSettingsLoaded(settings);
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

    private async Task DisposeTabEntryAsync(TabEntry entry)
    {
        try
        {
            if (entry.Workspace is ISessionWorkspace serial)
            {
                await serial.StopLoopbackFloodAsync();
                await serial.PeriodicSender.StopAsync();
                await serial.SequenceRunner.StopAsync();
                await serial.Recorder.StopAsync();
                await serial.PersistActiveProfileAsync();
                await serial.DisconnectAsync();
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
    }
}
