using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

public sealed class PortLeaseRegistry : IPortLeaseRegistry
{
    private const string VirtualDemoPortPrefix = "DEMO-";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, PortLeaseEntry> _leases = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler? Changed;

    public bool TryAcquire(
        string portName,
        Guid tabId,
        string tabTitle,
        SessionState initialState,
        out PortLeaseEntry existingOwner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        if (tabId == Guid.Empty)
        {
            throw new ArgumentException("Tab identifier must not be empty.", nameof(tabId));
        }

        var normalizedPort = DeviceIdentityParser.NormalizePortName(portName);
        if (string.IsNullOrWhiteSpace(normalizedPort))
        {
            throw new ArgumentException("Port name must contain a non-empty identifier after normalization.", nameof(portName));
        }

        if (IsVirtualNonExclusivePort(normalizedPort))
        {
            existingOwner = default;
            return true;
        }

        var normalizedTitle = tabTitle ?? string.Empty;
        var changed = false;

        lock (_lock)
        {
            if (_leases.TryGetValue(normalizedPort, out var current))
            {
                if (current.OwnerTabId != tabId)
                {
                    existingOwner = current;
                    return false;
                }

                var updated = new PortLeaseEntry(normalizedPort, tabId, normalizedTitle, initialState);
                if (updated != current)
                {
                    _leases[normalizedPort] = updated;
                    changed = true;
                }

                existingOwner = default;
            }
            else
            {
                _leases[normalizedPort] = new PortLeaseEntry(normalizedPort, tabId, normalizedTitle, initialState);
                existingOwner = default;
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return true;
    }

    public void UpdateState(string portName, Guid tabId, string tabTitle, SessionState state)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return;
        }

        var normalizedPort = DeviceIdentityParser.NormalizePortName(portName);
        if (string.IsNullOrWhiteSpace(normalizedPort) || IsVirtualNonExclusivePort(normalizedPort))
        {
            return;
        }

        var normalizedTitle = tabTitle ?? string.Empty;
        var changed = false;

        lock (_lock)
        {
            if (_leases.TryGetValue(normalizedPort, out var current) && current.OwnerTabId == tabId)
            {
                var updated = new PortLeaseEntry(normalizedPort, tabId, normalizedTitle, state);
                if (updated != current)
                {
                    _leases[normalizedPort] = updated;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Release(string portName, Guid tabId)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return;
        }

        var normalizedPort = DeviceIdentityParser.NormalizePortName(portName);
        if (string.IsNullOrWhiteSpace(normalizedPort) || IsVirtualNonExclusivePort(normalizedPort))
        {
            return;
        }

        var changed = false;

        lock (_lock)
        {
            if (_leases.TryGetValue(normalizedPort, out var current) && current.OwnerTabId == tabId)
            {
                _leases.Remove(normalizedPort);
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ReleaseAllForTab(Guid tabId)
    {
        var changed = false;

        lock (_lock)
        {
            List<string>? toRemove = null;
            foreach (var (key, entry) in _leases)
            {
                if (entry.OwnerTabId == tabId)
                {
                    toRemove ??= [];
                    toRemove.Add(key);
                }
            }

            if (toRemove is not null)
            {
                for (var i = 0; i < toRemove.Count; i++)
                {
                    _leases.Remove(toRemove[i]);
                }

                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public PortLeaseEntry? TryGetOwner(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return null;
        }

        var normalizedPort = DeviceIdentityParser.NormalizePortName(portName);
        if (string.IsNullOrWhiteSpace(normalizedPort) || IsVirtualNonExclusivePort(normalizedPort))
        {
            return null;
        }

        lock (_lock)
        {
            return _leases.TryGetValue(normalizedPort, out var entry) ? entry : null;
        }
    }

    public IReadOnlyList<PortLeaseEntry> GetAll()
    {
        lock (_lock)
        {
            return [.. _leases.Values];
        }
    }

    private static bool IsVirtualNonExclusivePort(string normalizedPort) =>
        normalizedPort.StartsWith(VirtualDemoPortPrefix, StringComparison.OrdinalIgnoreCase);
}
