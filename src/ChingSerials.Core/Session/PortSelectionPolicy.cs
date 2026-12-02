using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

/// <summary>
/// Pure, UI-free port picker selection rules. A port that is not selectable (e.g. leased by another tab)
/// is never returned, so the picker cannot enter a "selected but unusable" state.
/// </summary>
public static class PortSelectionPolicy
{
    /// <summary>
    /// Picks the index of the port to select, or <c>-1</c> when no port is selectable.
    /// Priority: preferred name, preferred fingerprint, current name, first selectable port.
    /// </summary>
    public static int Choose(
        IReadOnlyList<PortDescriptor> ports,
        Func<PortDescriptor, bool> isSelectable,
        string? preferredPortName,
        string? preferredFingerprint,
        string? currentPortName = null)
    {
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentNullException.ThrowIfNull(isSelectable);

        var index = FindByName(ports, isSelectable, preferredPortName);
        if (index >= 0)
        {
            return index;
        }

        if (!string.IsNullOrWhiteSpace(preferredFingerprint))
        {
            for (var i = 0; i < ports.Count; i++)
            {
                if (isSelectable(ports[i])
                    && ports[i].Identity.Fingerprint.Equals(preferredFingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        index = FindByName(ports, isSelectable, currentPortName);
        if (index >= 0)
        {
            return index;
        }

        for (var i = 0; i < ports.Count; i++)
        {
            if (isSelectable(ports[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindByName(IReadOnlyList<PortDescriptor> ports, Func<PortDescriptor, bool> isSelectable, string? portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return -1;
        }

        for (var i = 0; i < ports.Count; i++)
        {
            if (isSelectable(ports[i]) && ports[i].PortName.Equals(portName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}
