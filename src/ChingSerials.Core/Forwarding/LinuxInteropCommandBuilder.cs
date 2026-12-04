using System.Net;
using System.Net.Sockets;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Builds deterministic, copyable <c>socat</c>, <c>ssh -R</c>, and <c>pyserial</c> commands that
/// attach a Linux host to a running TCP forwarding rule. Scenario A commands are generated for
/// <see cref="ForwardMode.TcpServer"/> rules where the Windows side is the listener; <c>ssh -R</c>
/// assumes the listener is reachable at loopback and requires <see cref="ForwardMode.TcpServer"/>.
/// </summary>
public static class LinuxInteropCommandBuilder
{
    private const string DefaultSshTarget = "user@linux-host";
    private const string SocatPrefix = "socat pty,link=/tmp/vcom0,raw,echo=0 ";
    private const string SshReversePrefix = "ssh -R ";

    /// <summary>Builds all three commands from a rule and its live bound port.</summary>
    /// <param name="rule">The forwarding rule.</param>
    /// <param name="boundPort">The actual bound port (important when <c>ListenPort == 0</c>).</param>
    /// <param name="sshTarget">Optional SSH target; <c>null</c>/whitespace defaults to <c>user@linux-host</c>.</param>
    /// <param name="advertisedHost">Optional LAN address used when the rule binds a wildcard address.</param>
    public static LinuxInteropCommands Build(
        ForwardRule rule,
        int boundPort,
        string? sshTarget = null,
        string? advertisedHost = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        EnsureTcpServerForSsh(rule);
        ValidateAdvertisedHost(advertisedHost);

        var (publishHost, publishPort) = ResolveEndpoint(rule, boundPort, advertisedHost);

        // ssh -R runs on the Windows host and must target the listener as that host sees it, so a
        // wildcard bind resolves to loopback rather than the optionally advertised LAN address.
        var (sshHost, sshPort) = ResolveEndpoint(rule, boundPort, advertisedHost: null);
        var target = NormalizeSshTarget(sshTarget);

        return new LinuxInteropCommands(
            BuildSocatCore(publishHost, publishPort),
            BuildSshReverseCore(sshHost, sshPort, target),
            BuildPySerialCore(publishHost, publishPort));
    }

    /// <summary>Builds the <c>socat</c> pseudo-terminal bridge command.</summary>
    public static string BuildSocat(ForwardRule rule, int boundPort, string? advertisedHost = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        EnsureTcpSupported(rule);
        ValidateAdvertisedHost(advertisedHost);

        var (host, port) = ResolveEndpoint(rule, boundPort, advertisedHost);
        return BuildSocatCore(host, port);
    }

    /// <summary>Builds the reverse-SSH command used to expose the listener on a Linux host.</summary>
    public static string BuildSshReverse(ForwardRule rule, int boundPort, string? sshTarget = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        EnsureTcpServerForSsh(rule);

        var (host, port) = ResolveEndpoint(rule, boundPort, advertisedHost: null);
        return BuildSshReverseCore(host, port, NormalizeSshTarget(sshTarget));
    }

    /// <summary>Builds the pyserial socket URL snippet.</summary>
    public static string BuildPySerial(ForwardRule rule, int boundPort, string? advertisedHost = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        EnsureTcpSupported(rule);
        ValidateAdvertisedHost(advertisedHost);

        var (host, port) = ResolveEndpoint(rule, boundPort, advertisedHost);
        return BuildPySerialCore(host, port);
    }

    private static string BuildSocatCore(string host, int port)
    {
        // socat requires brackets around IPv6 literals and resolves "tcp:" as IPv4 in common builds.
        var endpoint = IsIPv6Literal(host) ? $"tcp6:[{host}]:{port}" : $"tcp:{host}:{port}";
        return $"{SocatPrefix}{endpoint}";
    }

    private static string BuildSshReverseCore(string host, int port, string target) =>
        $"{SshReversePrefix}{port}:{FormatHostPort(host, port)} {target}";

    private static string BuildPySerialCore(string host, int port)
    {
        var url = $"socket://{FormatHostPort(host, port)}";
        return $"python3 -c \"import serial; s = serial.serial_for_url('{url}'); print(s.read(64))\"";
    }

    private static (string Host, int Port) ResolveEndpoint(
        ForwardRule rule,
        int boundPort,
        string? advertisedHost)
    {
        var host = ResolveHost(rule, advertisedHost);
        var port = ResolvePort(rule, boundPort);
        return (host, port);
    }

    private static string ResolveHost(ForwardRule rule, string? advertisedHost)
    {
        if (rule.Mode == ForwardMode.TcpClient)
        {
            var remoteHost = rule.RemoteHost?.Trim() ?? string.Empty;
            if (!IsSafeHostToken(remoteHost))
            {
                throw new ArgumentException(
                    $"Remote host '{rule.RemoteHost}' is not a valid host name or IP address.",
                    nameof(rule));
            }

            if (IPAddress.TryParse(remoteHost, out var remoteIp) && !remoteHost.Contains('%'))
            {
                return remoteIp.ToString();
            }

            return remoteHost;
        }

        var bindHost = rule.BindHost?.Trim() ?? string.Empty;
        if (!IPAddress.TryParse(bindHost, out var bindAddress))
        {
            throw new ArgumentException(
                $"Bind host '{rule.BindHost}' must be a valid IP address.",
                nameof(rule));
        }

        if (IsWildcard(bindAddress))
        {
            if (!string.IsNullOrWhiteSpace(advertisedHost))
            {
                var trimmed = advertisedHost.Trim();
                if (IPAddress.TryParse(trimmed, out var advertisedIp) && !trimmed.Contains('%'))
                {
                    return advertisedIp.ToString();
                }

                return trimmed;
            }

            return bindAddress.AddressFamily == AddressFamily.InterNetworkV6 ? "::1" : "127.0.0.1";
        }

        if (IPAddress.IsLoopback(bindAddress))
        {
            return bindAddress.AddressFamily == AddressFamily.InterNetworkV6 ? "::1" : "127.0.0.1";
        }

        return bindAddress.ToString();
    }

    private static int ResolvePort(ForwardRule rule, int boundPort)
    {
        if (boundPort is >= ForwardingLimits.MinPort and <= ForwardingLimits.MaxPort)
        {
            return boundPort;
        }

        if (rule.Mode == ForwardMode.TcpClient
            && rule.RemotePort is int remotePort
            && remotePort is >= ForwardingLimits.MinPort and <= ForwardingLimits.MaxPort)
        {
            return remotePort;
        }

        if (rule.ListenPort is >= ForwardingLimits.MinPort and <= ForwardingLimits.MaxPort)
        {
            return rule.ListenPort;
        }

        throw new ArgumentOutOfRangeException(
            nameof(boundPort),
            boundPort,
            "A concrete bound port is required to build Linux interop commands. " +
            "Start the rule and retry once the actual port is known.");
    }

    private static string NormalizeSshTarget(string? sshTarget)
    {
        if (string.IsNullOrWhiteSpace(sshTarget))
        {
            return DefaultSshTarget;
        }

        var value = sshTarget.Trim();
        if (!IsSafeSshTarget(value))
        {
            throw new ArgumentException(
                $"SSH target '{sshTarget}' contains unsupported characters.",
                nameof(sshTarget));
        }

        return value;
    }

    private static void ValidateAdvertisedHost(string? advertisedHost)
    {
        if (string.IsNullOrWhiteSpace(advertisedHost))
        {
            return;
        }

        if (!IsSafeHostToken(advertisedHost.Trim()))
        {
            throw new ArgumentException(
                $"Advertised host '{advertisedHost}' contains unsupported characters.",
                nameof(advertisedHost));
        }
    }

    private static bool IsSafeSshTarget(string value)
    {
        var atIndex = value.IndexOf('@');
        if (atIndex < 0)
        {
            return IsSafeHostToken(value);
        }

        if (atIndex == 0 || atIndex != value.LastIndexOf('@'))
        {
            return false;
        }

        var user = value[..atIndex];
        var host = value[(atIndex + 1)..];
        return IsSafeHostToken(user) && IsSafeHostToken(host);
    }

    internal static bool IsSafeHostToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();

        // Reject bracketed literals and check for safe IP addresses; IPAddress.TryParse accepts
        // arbitrary non-numeric "%scope" suffixes (e.g. fe80::1%$(id)), so validate zone IDs strictly.
        if (trimmed.Contains('[') || trimmed.Contains(']'))
        {
            return false;
        }

        if (IPAddress.TryParse(trimmed, out var parsedIp))
        {
            return HasSafeScopeSuffix(trimmed, parsedIp);
        }

        if (trimmed.Length > 253 || trimmed[0] == '-')
        {
            return false;
        }

        foreach (var character in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasSafeScopeSuffix(string value, IPAddress parsedIp)
    {
        var percentIndex = value.IndexOf('%');
        if (percentIndex < 0)
        {
            return true;
        }

        if (parsedIp.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        var scope = value[(percentIndex + 1)..];
        if (scope.Length == 0 || scope.Contains('%'))
        {
            return false;
        }

        foreach (var ch in scope)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIPv6Literal(string host) =>
        IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    private static string FormatHostPort(string host, int port) =>
        IsIPv6Literal(host) ? $"[{host}]:{port}" : $"{host}:{port}";

    private static void EnsureTcpSupported(ForwardRule rule)
    {
        if (rule.Mode == ForwardMode.Udp)
        {
            throw new NotSupportedException(
                "Linux interop commands (socat, ssh -R, pyserial) support TCP forwarding rules only.");
        }
    }

    private static void EnsureTcpServerForSsh(ForwardRule rule)
    {
        EnsureTcpSupported(rule);
        if (rule.Mode != ForwardMode.TcpServer)
        {
            throw new NotSupportedException(
                "Reverse SSH forwarding commands (ssh -R) apply only to TCP server rules.");
        }
    }

    private static bool IsWildcard(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
}
