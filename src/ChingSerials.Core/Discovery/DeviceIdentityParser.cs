using System.Globalization;
using System.Text.RegularExpressions;

namespace ChingSerials.Core.Discovery;

public static partial class DeviceIdentityParser
{
    private static readonly HashSet<string> _placeholderSerials = new(StringComparer.OrdinalIgnoreCase)
    {
        "0000",
        "0001",
        "000000",
        "00000000",
        "00000001",
        "1234",
        "123456",
        "12345678",
        "01234567",
        "0123456789",
        "ABCDEF",
        "ABCDEF01",
        "SERIAL",
        "NONE",
        "DEFAULT",
    };

    public static string NormalizePortName(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return string.Empty;
        }

        var trimmed = portName.Trim();
        if (trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            trimmed = trimmed[4..];
        }

        return trimmed.ToUpperInvariant();
    }

    public static string CleanDisplayName(string? friendlyName, string portName, string? description = null)
    {
        var normalizedPort = NormalizePortName(portName);
        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            var cleaned = RemovePortSuffix(friendlyName.Trim(), normalizedPort);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned;
            }
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            var cleanedDesc = RemovePortSuffix(description.Trim(), normalizedPort);
            if (!string.IsNullOrWhiteSpace(cleanedDesc))
            {
                return cleanedDesc;
            }
        }

        return normalizedPort;
    }

    /// <summary>
    /// Builds user-facing labels for a port list. Entries whose <see cref="PortDescriptor.DisplayName"/>
    /// is shared with another port (for example multiple "Standard Serial over Bluetooth link" adapters)
    /// get the COM name appended so every item remains distinguishable.
    /// </summary>
    public static IReadOnlyList<string> DisambiguateDisplayNames(IReadOnlyList<PortDescriptor> ports)
    {
        ArgumentNullException.ThrowIfNull(ports);

        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in ports)
        {
            nameCounts[port.DisplayName] = nameCounts.GetValueOrDefault(port.DisplayName) + 1;
        }

        var labels = new string[ports.Count];
        for (var i = 0; i < ports.Count; i++)
        {
            var port = ports[i];
            labels[i] = nameCounts[port.DisplayName] > 1
                && !port.DisplayName.Contains(port.PortName, StringComparison.OrdinalIgnoreCase)
                    ? $"{port.DisplayName} ({port.PortName})"
                    : port.DisplayName;
        }

        return labels;
    }

    public static (bool IsUsb, DeviceIdentity Identity) Parse(
        string portName,
        string? deviceInstanceId,
        string? parentDeviceInstanceId = null,
        string? locationPath = null)
    {
        var normalizedPort = NormalizePortName(portName);
        var trimmedInstance = string.IsNullOrWhiteSpace(deviceInstanceId) ? null : deviceInstanceId.Trim();
        var trimmedParent = string.IsNullOrWhiteSpace(parentDeviceInstanceId) ? null : parentDeviceInstanceId.Trim();
        var trimmedLocation = string.IsNullOrWhiteSpace(locationPath) ? null : locationPath.Trim();

        var isUsb = IsUsbInstance(trimmedInstance) || IsUsbInstance(trimmedParent);
        var vid = ExtractHexGroup(VidRegex(), trimmedInstance) ?? ExtractHexGroup(VidRegex(), trimmedParent);
        var pid = ExtractHexGroup(PidRegex(), trimmedInstance) ?? ExtractHexGroup(PidRegex(), trimmedParent);
        var usbInterface = ExtractUsbInterface(trimmedInstance);

        if (vid is not null && pid is not null)
        {
            isUsb = true;
        }

        string? serial = null;
        if (isUsb)
        {
            serial = ExtractUsbSerial(trimmedInstance, trimmedParent);
        }

        if (isUsb && vid is not null && pid is not null)
        {
            var ifaceSuffix = usbInterface is not null ? $":{usbInterface}" : string.Empty;

            if (serial is not null)
            {
                var fp = $"usb:{vid}:{pid}:sn:{serial}{ifaceSuffix}";
                return (true, new DeviceIdentity(
                    fp,
                    DeviceIdentityConfidence.SerialNumber,
                    vid,
                    pid,
                    serial,
                    usbInterface,
                    trimmedLocation));
            }

            if (trimmedLocation is not null)
            {
                var fp = $"usb:{vid}:{pid}:loc:{trimmedLocation.ToUpperInvariant()}{ifaceSuffix}";
                return (true, new DeviceIdentity(
                    fp,
                    DeviceIdentityConfidence.TopologyPath,
                    vid,
                    pid,
                    null,
                    usbInterface,
                    trimmedLocation));
            }
        }

        if (trimmedInstance is not null)
        {
            var fp = $"pnp:{trimmedInstance.ToUpperInvariant()}";
            return (isUsb, new DeviceIdentity(
                fp,
                DeviceIdentityConfidence.InstanceId,
                vid,
                pid,
                serial,
                usbInterface,
                trimmedLocation));
        }

        return (false, new DeviceIdentity(
            $"port:{normalizedPort}",
            DeviceIdentityConfidence.PortNameOnly,
            null,
            null,
            null,
            null,
            trimmedLocation));
    }

    public static int ComparePortNames(string? left, string? right)
    {
        var normLeft = NormalizePortName(left ?? string.Empty);
        var normRight = NormalizePortName(right ?? string.Empty);

        var leftIsCom = TryParseComNumber(normLeft, out var leftNum);
        var rightIsCom = TryParseComNumber(normRight, out var rightNum);

        if (leftIsCom && rightIsCom)
        {
            return leftNum.CompareTo(rightNum);
        }

        if (leftIsCom)
        {
            return -1;
        }

        if (rightIsCom)
        {
            return 1;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(normLeft, normRight);
    }

    public static bool IsPlaceholderSerial(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return true;
        }

        var trimmed = serial.Trim();
        if (trimmed.Contains('&', StringComparison.Ordinal))
        {
            return true;
        }

        if (_placeholderSerials.Contains(trimmed))
        {
            return true;
        }

        // All identical characters (e.g. "0000000", "FFFFFFF") are non-unique placeholders.
        if (trimmed.Length >= 4)
        {
            var first = char.ToUpperInvariant(trimmed[0]);
            var allSame = true;
            for (var i = 1; i < trimmed.Length; i++)
            {
                if (char.ToUpperInvariant(trimmed[i]) != first)
                {
                    allSame = false;
                    break;
                }
            }

            if (allSame)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseComNumber(string normalizedPort, out int number)
    {
        if (normalizedPort.Length > 3
            && normalizedPort.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(normalizedPort.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out number))
        {
            return true;
        }

        number = 0;
        return false;
    }

    private static string RemovePortSuffix(string text, string normalizedPort)
    {
        if (string.IsNullOrEmpty(normalizedPort))
        {
            return text;
        }

        var pattern = $"({normalizedPort})";
        var idx = text.LastIndexOf(pattern, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var before = text[..idx].TrimEnd();
            var after = text[(idx + pattern.Length)..].TrimStart();
            if (string.IsNullOrEmpty(after))
            {
                return before;
            }

            return string.IsNullOrEmpty(before) ? after : $"{before} {after}";
        }

        return text;
    }

    private static bool IsUsbInstance(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId))
        {
            return false;
        }

        return instanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
            || instanceId.StartsWith(@"FTDIBUS\", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractHexGroup(Regex regex, string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return null;
        }

        var match = regex.Match(input);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string? ExtractUsbInterface(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return null;
        }

        var match = MiRegex().Match(input);
        return match.Success ? $"MI_{match.Groups[1].Value.ToUpperInvariant()}" : null;
    }

    private static string? ExtractUsbSerial(string? instanceId, string? parentInstanceId)
    {
        var childCandidate = ExtractCandidateSerialFromInstance(instanceId);
        if (!IsPlaceholderSerial(childCandidate))
        {
            return childCandidate!.Trim().ToUpperInvariant();
        }

        var parentCandidate = ExtractCandidateSerialFromInstance(parentInstanceId);
        if (!IsPlaceholderSerial(parentCandidate))
        {
            return parentCandidate!.Trim().ToUpperInvariant();
        }

        return null;
    }

    private static string? ExtractCandidateSerialFromInstance(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        var segments = instanceId.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3)
        {
            return null;
        }

        // FTDIBUS format: FTDIBUS\VID_0403+PID_6001+<SERIAL>\0000
        if (segments[0].Equals("FTDIBUS", StringComparison.OrdinalIgnoreCase))
        {
            var plusParts = segments[1].Split('+', StringSplitOptions.RemoveEmptyEntries);
            if (plusParts.Length >= 3)
            {
                return plusParts[2];
            }

            return null;
        }

        if (segments[0].Equals("USB", StringComparison.OrdinalIgnoreCase))
        {
            return segments[2];
        }

        return null;
    }

    [GeneratedRegex(@"VID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VidRegex();

    [GeneratedRegex(@"PID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PidRegex();

    [GeneratedRegex(@"MI_([0-9A-Fa-f]{2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MiRegex();
}
