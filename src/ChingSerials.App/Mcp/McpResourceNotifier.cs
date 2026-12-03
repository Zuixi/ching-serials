using ChingSerials.App.Shell;
using ChingSerials.Core.Discovery;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.App.Mcp;

/// <summary>
/// Translates workbench lifecycle events into debounced <c>notifications/resources/updated</c> calls
/// for the two static MCP resources (Spec 12 §6.7). Only event subscriptions live here; no file,
/// pipe, or HTTP side effects are possible.
/// </summary>
public sealed class McpResourceNotifier : IDisposable
{
    private readonly ITabShellCoordinator _coordinator;
    private readonly IPortDiscoveryService _discovery;
    private readonly McpResourceSubscriptionHub _hub;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TabSubscriptions> _tabs = [];
    private bool _started;
    private bool _disposed;

    public McpResourceNotifier(
        ITabShellCoordinator coordinator,
        IPortDiscoveryService discovery,
        McpResourceSubscriptionHub hub)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(hub);

        _coordinator = coordinator;
        _discovery = discovery;
        _hub = hub;
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            _started = true;
        }

        _coordinator.TabsChanged += OnTabsChanged;
        _discovery.PortsChanged += OnPortsChanged;
        RewireTabs();
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
        }

        _coordinator.TabsChanged -= OnTabsChanged;
        _discovery.PortsChanged -= OnPortsChanged;
        UnwireAllTabs();
    }

    /// <summary>Raised after the open-tab set changed (post rewire).</summary>
    public event EventHandler? OpenTabsChanged;

    /// <summary>Raised with the tab id when its MCP authorization state changed.</summary>
    public event EventHandler<Guid>? AuthorizationChanged;

    /// <summary>Requests a sessions-resource update for state changes not covered by tab events (captures).</summary>
    public void NotifySessionsChanged()
    {
        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return;
            }
        }

        _hub.NotifyChanged(McpResourceSubscriptionHub.SessionsUri);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e) =>
        _hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);

    private void OnTabsChanged(object? sender, EventArgs e)
    {
        RewireTabs();
        _hub.NotifyChanged(McpResourceSubscriptionHub.SessionsUri);
        OpenTabsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RewireTabs()
    {
        if (!_started)
        {
            return;
        }

        IReadOnlyList<ITabWorkspaceBase> tabs;
        try
        {
            tabs = _coordinator.OpenTabs;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var liveIds = tabs.Select(static tab => tab.TabId).ToHashSet();

        lock (_gate)
        {
            foreach (var stale in _tabs.Keys.Where(id => !liveIds.Contains(id)).ToArray())
            {
                UnwireLocked(stale);
            }
        }

        foreach (var tab in tabs)
        {
            lock (_gate)
            {
                if (!_started || _disposed)
                {
                    return;
                }

                if (_tabs.ContainsKey(tab.TabId))
                {
                    continue;
                }

                EventHandler metadataHandler = (_, _) =>
                    _hub.NotifyChanged(McpResourceSubscriptionHub.SessionsUri);
                EventHandler mcpHandler = (_, _) =>
                {
                    _hub.NotifyChanged(McpResourceSubscriptionHub.SessionsUri);
                    AuthorizationChanged?.Invoke(this, tab.TabId);
                };

                tab.TabMetadataChanged += metadataHandler;
                tab.McpStateChanged += mcpHandler;
                _tabs[tab.TabId] = new TabSubscriptions(tab, metadataHandler, mcpHandler);
            }
        }
    }

    private void UnwireAllTabs()
    {
        lock (_gate)
        {
            foreach (var id in _tabs.Keys.ToArray())
            {
                UnwireLocked(id);
            }
        }
    }

    private void UnwireLocked(Guid tabId)
    {
        if (!_tabs.Remove(tabId, out var subscriptions))
        {
            return;
        }

        subscriptions.Tab.TabMetadataChanged -= subscriptions.MetadataHandler;
        subscriptions.Tab.McpStateChanged -= subscriptions.McpHandler;
    }

    private sealed record TabSubscriptions(
        ITabWorkspaceBase Tab,
        EventHandler MetadataHandler,
        EventHandler McpHandler);
}
