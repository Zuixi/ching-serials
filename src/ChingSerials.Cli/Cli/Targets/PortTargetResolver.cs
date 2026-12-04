using ChingSerials.Core.Discovery;

namespace ChingSerials.Cli.Cli.Targets;

internal enum TargetKind : byte
{
    Omitted = 0,
    Empty,
    ExactPortName,
    VidPid,
    Last,
    Substring,
}

/// <summary>
/// A classified <c>connect</c> target. <see cref="Value"/> is the normalized port name for
/// <see cref="TargetKind.ExactPortName"/> and the upper-case <c>VVVV:PPPP</c> pair for
/// <see cref="TargetKind.VidPid"/>.
/// </summary>
internal sealed record TargetSpec(TargetKind Kind, string Value);

internal enum TargetResolutionStatus : byte
{
    Resolved = 0,
    NotFound,
    Ambiguous,
    NoLastDevice,
}

internal sealed record TargetResolution(
    TargetResolutionStatus Status,
    PortDescriptor? Port,
    IReadOnlyList<PortDescriptor> Candidates)
{
    public bool IsResolved => Status == TargetResolutionStatus.Resolved;

    public static TargetResolution ForNoLastDevice() =>
        new(TargetResolutionStatus.NoLastDevice, null, Array.Empty<PortDescriptor>());
}

/// <summary>
/// Classifies and resolves a <c>connect</c> target against a discovery snapshot, and applies the
/// Spec 13 §3 reconnect match rule. It never opens a port and never touches a store.
/// </summary>
internal static class PortTargetResolver
{
    /// <summary>
    /// Classifies <paramref name="target"/> without resolving it. Exact port names (including virtual
    /// <c>CNCA0</c> style names) win over the VID:PID and substring forms; a
    /// <c>COMn</c>/<c>\\.\COMn</c>/<c>CNC[AB]n</c> shape stays an exact-name target even when absent so
    /// reconnect and <c>--wait</c> obey the exact-name rule.
    /// </summary>
    public static TargetSpec Classify(string? target, IReadOnlyList<PortDescriptor> currentPorts)
    {
        ArgumentNullException.ThrowIfNull(currentPorts);

        if (target is null)
        {
            return new TargetSpec(TargetKind.Omitted, string.Empty);
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return new TargetSpec(TargetKind.Empty, string.Empty);
        }

        var trimmed = target.Trim();
        if (string.Equals(trimmed, "last", StringComparison.OrdinalIgnoreCase))
        {
            return new TargetSpec(TargetKind.Last, "last");
        }

        var normalized = DeviceIdentityParser.NormalizePortName(trimmed);
        foreach (var port in currentPorts)
        {
            if (string.Equals(
                    DeviceIdentityParser.NormalizePortName(port.PortName),
                    normalized,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new TargetSpec(TargetKind.ExactPortName, normalized);
            }
        }

        if (IsVidPid(trimmed))
        {
            return new TargetSpec(TargetKind.VidPid, trimmed.ToUpperInvariant());
        }

        return IsExactPortNameShape(normalized)
            ? new TargetSpec(TargetKind.ExactPortName, normalized)
            : new TargetSpec(TargetKind.Substring, trimmed);
    }

    /// <summary>
    /// Resolves a classified target against the current ports. <c>last</c> without a recorded
    /// fingerprint is <see cref="TargetResolutionStatus.NoLastDevice"/> immediately, even under
    /// <c>--wait</c>.
    /// </summary>
    public static TargetResolution Resolve(
        TargetSpec target,
        IReadOnlyList<PortDescriptor> ports,
        string? lastDeviceFingerprint)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(ports);

        return target.Kind switch
        {
            TargetKind.Omitted => FromMatches(ports),
            TargetKind.Empty => new TargetResolution(TargetResolutionStatus.NotFound, null, Array.Empty<PortDescriptor>()),
            TargetKind.ExactPortName => FromMatches(FindExactPortName(ports, target.Value)),
            TargetKind.VidPid => FromMatches(FindVidPid(ports, target.Value)),
            TargetKind.Last => ResolveLast(ports, lastDeviceFingerprint),
            _ => FromMatches(FindSubstring(ports, target.Value)),
        };
    }

    /// <summary>
    /// Applies the Spec 13 §3 reconnect rule: an explicit <c>COMn</c>/port-name target matches only by
    /// port name (a renumbered port is never a match), every other form matches by the initially
    /// resolved identity fingerprint, and an omitted target matches only while the port list is unique.
    /// </summary>
    public static bool MatchesForReconnect(
        TargetSpec target,
        PortDescriptor initialResolved,
        IReadOnlyList<PortDescriptor> currentPorts)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(initialResolved);
        ArgumentNullException.ThrowIfNull(currentPorts);

        return FindReconnectMatch(target, initialResolved, currentPorts) is not null;
    }

    /// <summary>Reconnect counterpart of <see cref="MatchesForReconnect"/> that returns the port to open.</summary>
    public static PortDescriptor? FindReconnectMatch(
        TargetSpec target,
        PortDescriptor initialResolved,
        IReadOnlyList<PortDescriptor> currentPorts)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(initialResolved);
        ArgumentNullException.ThrowIfNull(currentPorts);

        switch (target.Kind)
        {
            case TargetKind.ExactPortName:
                foreach (var port in currentPorts)
                {
                    if (string.Equals(
                            DeviceIdentityParser.NormalizePortName(port.PortName),
                            target.Value,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return port;
                    }
                }

                return null;

            case TargetKind.Omitted:
                return currentPorts.Count == 1
                    && string.Equals(
                        currentPorts[0].Identity.Fingerprint,
                        initialResolved.Identity.Fingerprint,
                        StringComparison.OrdinalIgnoreCase)
                    ? currentPorts[0]
                    : null;

            default:
                foreach (var port in currentPorts)
                {
                    if (string.Equals(
                            port.Identity.Fingerprint,
                            initialResolved.Identity.Fingerprint,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return port;
                    }
                }

                return null;
        }
    }

    private static TargetResolution ResolveLast(IReadOnlyList<PortDescriptor> ports, string? lastDeviceFingerprint)
    {
        if (string.IsNullOrWhiteSpace(lastDeviceFingerprint))
        {
            return TargetResolution.ForNoLastDevice();
        }

        return FromMatches(FindFingerprint(ports, lastDeviceFingerprint.Trim()));
    }

    private static TargetResolution FromMatches(IReadOnlyList<PortDescriptor> matches) => matches.Count switch
    {
        0 => new TargetResolution(TargetResolutionStatus.NotFound, null, matches),
        1 => new TargetResolution(TargetResolutionStatus.Resolved, matches[0], matches),
        _ => new TargetResolution(TargetResolutionStatus.Ambiguous, null, matches),
    };

    private static List<PortDescriptor> FindExactPortName(IReadOnlyList<PortDescriptor> ports, string normalized)
    {
        var matches = new List<PortDescriptor>();
        foreach (var port in ports)
        {
            if (string.Equals(
                    DeviceIdentityParser.NormalizePortName(port.PortName),
                    normalized,
                    StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(port);
            }
        }

        return matches;
    }

    private static List<PortDescriptor> FindVidPid(IReadOnlyList<PortDescriptor> ports, string vidPid)
    {
        var separator = vidPid.IndexOf(':', StringComparison.Ordinal);
        var vendorId = vidPid[..separator];
        var productId = vidPid[(separator + 1)..];

        var matches = new List<PortDescriptor>();
        foreach (var port in ports)
        {
            if (string.Equals(port.Identity.VendorId, vendorId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(port.Identity.ProductId, productId, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(port);
            }
        }

        return matches;
    }

    private static List<PortDescriptor> FindFingerprint(IReadOnlyList<PortDescriptor> ports, string fingerprint)
    {
        var matches = new List<PortDescriptor>();
        foreach (var port in ports)
        {
            if (string.Equals(port.Identity.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(port);
            }
        }

        return matches;
    }

    private static List<PortDescriptor> FindSubstring(IReadOnlyList<PortDescriptor> ports, string text)
    {
        var matches = new List<PortDescriptor>();
        foreach (var port in ports)
        {
            if ((!string.IsNullOrEmpty(port.FriendlyName)
                 && port.FriendlyName.Contains(text, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(port.Description)
                    && port.Description.Contains(text, StringComparison.OrdinalIgnoreCase)))
            {
                matches.Add(port);
            }
        }

        return matches;
    }

    private static bool IsVidPid(string text) =>
        text.Length == 9
        && text[4] == ':'
        && IsHex(text.AsSpan(0, 4))
        && IsHex(text.AsSpan(5, 4));

    private static bool IsExactPortNameShape(string normalized)
    {
        if (normalized.StartsWith("COM", StringComparison.Ordinal)
            && normalized.Length > 3
            && AllDigits(normalized.AsSpan(3)))
        {
            return true;
        }

        return normalized.Length > 4
            && normalized.StartsWith("CNC", StringComparison.Ordinal)
            && (normalized[3] == 'A' || normalized[3] == 'B')
            && AllDigits(normalized.AsSpan(4));
    }

    private static bool IsHex(ReadOnlySpan<char> text)
    {
        foreach (var character in text)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AllDigits(ReadOnlySpan<char> text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var character in text)
        {
            if (character is not (>= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }
}
