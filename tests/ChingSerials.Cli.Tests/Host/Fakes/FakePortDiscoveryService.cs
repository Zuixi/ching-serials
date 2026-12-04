using ChingSerials.Core.Discovery;

namespace ChingSerials.Cli.Tests.Host.Fakes;

/// <summary>
/// Fake discovery service with deterministic port lists. <see cref="SetPorts"/> diffs the current
/// list and raises <see cref="PortsChanged"/> unless the caller deliberately suppresses the event
/// (used to exercise the reconnect controller's 1 s poll fallback).
/// </summary>
internal sealed class FakePortDiscoveryService : IPortDiscoveryService
{
    private readonly Lock _lock = new();
    private List<PortDescriptor> _ports = [];

    public int StartWatchingCount { get; private set; }

    public int StopWatchingCount { get; private set; }

    public bool Disposed { get; private set; }

    public event EventHandler<PortsChangedEventArgs>? PortsChanged;

    public IReadOnlyList<PortDescriptor> GetPorts()
    {
        lock (_lock)
        {
            return [.. _ports];
        }
    }

    public void SetPorts(IEnumerable<PortDescriptor> ports, bool raiseEvent = true)
    {
        ArgumentNullException.ThrowIfNull(ports);
        PortDescriptor[] next = [.. ports];

        PortDescriptor[] added;
        PortDescriptor[] removed;
        lock (_lock)
        {
            added = next.Where(candidate => !_ports.Any(existing => SamePort(existing, candidate))).ToArray();
            removed = _ports.Where(existing => !next.Any(candidate => SamePort(existing, candidate))).ToArray();
            _ports = [.. next];
        }

        if (!raiseEvent)
        {
            return;
        }

        PortsChanged?.Invoke(this, new PortsChangedEventArgs
        {
            CurrentPorts = next,
            Added = added,
            Removed = removed,
        });
    }

    public void Add(PortDescriptor port, bool raiseEvent = true)
    {
        ArgumentNullException.ThrowIfNull(port);
        PortDescriptor[] next;
        lock (_lock)
        {
            next = [.. _ports, port];
        }

        SetPorts(next, raiseEvent);
    }

    public void Remove(string portName, bool raiseEvent = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        SetPorts(GetPorts().Where(port => !string.Equals(port.PortName, portName, StringComparison.OrdinalIgnoreCase)), raiseEvent);
    }

    public void StartWatching() => StartWatchingCount++;

    public void StopWatching() => StopWatchingCount++;

    public void Dispose() => Disposed = true;

    private static bool SamePort(PortDescriptor left, PortDescriptor right) =>
        string.Equals(left.PortName, right.PortName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Identity.Fingerprint, right.Identity.Fingerprint, StringComparison.Ordinal);
}
