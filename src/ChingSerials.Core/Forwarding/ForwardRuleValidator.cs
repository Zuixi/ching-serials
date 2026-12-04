using System.Net;
using System.Net.Sockets;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Pure, side-effect-free validation of <see cref="ForwardRule"/> configuration. Error keys are
/// stable, position-free localization placeholders understood by the UI.
/// </summary>
public static class ForwardRuleValidator
{
    internal const string ErrorRuleLimit = "Forward_Error_RuleLimit";
    internal const string ErrorInvalidId = "Forward_Error_InvalidId";
    internal const string ErrorInvalidName = "Forward_Error_InvalidName";
    internal const string ErrorMirrorTxBidirectional = "Forward_Error_MirrorTxBidirectional";
    internal const string ErrorInvalidHost = "Forward_Error_InvalidHost";
    internal const string ErrorInvalidPort = "Forward_Error_InvalidPort";
    internal const string ErrorInvalidMaxClients = "Forward_Error_InvalidMaxClients";
    internal const string ErrorInvalidTtl = "Forward_Error_InvalidTtl";
    internal const string ErrorUdpTargetRequired = "Forward_Error_UdpTargetRequired";
    internal const string ErrorBindFailed = "Forward_Error_BindFailed";
    internal const string ErrorEndpointConflict = "Forward_Error_EndpointConflict";
    internal const string ErrorConnectFailed = "Forward_Error_ConnectFailed";

    /// <summary>
    /// Validates a rule. <paramref name="activeRuleCount"/> is the number of rules already running
    /// in the same engine, used to enforce <see cref="ForwardingLimits.MaxRulesPerSession"/>.
    /// </summary>
    public static ForwardValidationResult Validate(ForwardRule rule, int activeRuleCount = 0)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (activeRuleCount >= ForwardingLimits.MaxRulesPerSession)
        {
            return ForwardValidationResult.Fail(
                ErrorRuleLimit,
                $"A session may run at most {ForwardingLimits.MaxRulesPerSession} forwarding rules.");
        }

        if (string.IsNullOrWhiteSpace(rule.Id))
        {
            return ForwardValidationResult.Fail(ErrorInvalidId, "Rule id must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            return ForwardValidationResult.Fail(ErrorInvalidName, "Rule name must not be empty.");
        }

        if (rule.MirrorLocalTx && rule.Direction == ForwardDirection.Bidirectional)
        {
            return ForwardValidationResult.Fail(
                ErrorMirrorTxBidirectional,
                "Mirroring local TX is rejected for bidirectional rules to prevent echo loops.");
        }

        return rule.Mode switch
        {
            ForwardMode.TcpServer => ValidateTcpServer(rule),
            ForwardMode.TcpClient => ValidateTcpClient(rule),
            ForwardMode.Udp => ValidateUdp(rule),
            _ => ForwardValidationResult.Fail(ErrorInvalidHost, $"Unknown forwarding mode '{rule.Mode}'."),
        };
    }

    /// <summary>
    /// True when the rule binds a non-loopback address, so the panel must warn that the plaintext,
    /// unauthenticated listener is reachable from the LAN.
    /// </summary>
    public static bool IsLanExposed(ForwardRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        return rule.Mode is ForwardMode.TcpServer or ForwardMode.Udp
            && (!IPAddress.TryParse(rule.BindHost?.Trim(), out var address) || !IPAddress.IsLoopback(address));
    }

    private static ForwardValidationResult ValidateTcpServer(ForwardRule rule)
    {
        var bindHost = rule.BindHost?.Trim();
        if (string.IsNullOrWhiteSpace(bindHost) || !IPAddress.TryParse(bindHost, out _))
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidHost,
                $"Bind host '{rule.BindHost}' must be a valid IP address.");
        }

        if (!IsValidEphemeralOrPort(rule.ListenPort))
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidPort,
                $"Listen port must be between 0 and {ForwardingLimits.MaxPort}.");
        }

        if (rule.MaxClients is < 1 or > ForwardingLimits.HardMaxClients)
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidMaxClients,
                $"Max clients must be between 1 and {ForwardingLimits.HardMaxClients}.");
        }

        return ForwardValidationResult.Ok;
    }

    private static ForwardValidationResult ValidateTcpClient(ForwardRule rule)
    {
        if (!IsValidRemoteHost(rule.RemoteHost))
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidHost,
                "A valid remote host is required for a TCP client rule.");
        }

        if (rule.RemotePort is not int remotePort || !IsValidPort(remotePort))
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidPort,
                $"Remote port must be between {ForwardingLimits.MinPort} and {ForwardingLimits.MaxPort}.");
        }

        return ForwardValidationResult.Ok;
    }

    private static ForwardValidationResult ValidateUdp(ForwardRule rule)
    {
        var bindHost = rule.BindHost?.Trim();
        if (string.IsNullOrWhiteSpace(bindHost) || !IPAddress.TryParse(bindHost, out _))
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidHost,
                $"Bind host '{rule.BindHost}' must be a valid IP address.");
        }

        if (rule.UdpPeerIdleTtlSeconds is < ForwardingLimits.MinUdpPeerIdleTtlSeconds
            or > ForwardingLimits.MaxUdpPeerIdleTtlSeconds)
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidTtl,
                $"UDP peer idle TTL must be between {ForwardingLimits.MinUdpPeerIdleTtlSeconds} " +
                $"and {ForwardingLimits.MaxUdpPeerIdleTtlSeconds} seconds.");
        }

        // A UDP socket always has a passive bind (ListenPort >= 0, 0 = ephemeral), so the only
        // way to have neither a passive port nor a unicast target is a negative listen port with
        // no remote host. That case is reported as UdpTargetRequired, mirroring Spec 12 3.4.3.
        var hasRemoteHost = !string.IsNullOrWhiteSpace(rule.RemoteHost);
        var hasRemotePort = rule.RemotePort.HasValue;

        if (hasRemoteHost && !hasRemotePort)
        {
            return ForwardValidationResult.Fail(
                ErrorUdpTargetRequired,
                "A remote host requires a remote port (host without port is an incomplete UDP target).");
        }

        if (!hasRemoteHost && hasRemotePort)
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidHost,
                "A remote port requires a remote host.");
        }

        if (hasRemoteHost)
        {
            if (!IsValidRemoteHost(rule.RemoteHost))
            {
                return ForwardValidationResult.Fail(
                    ErrorInvalidHost,
                    $"Remote host '{rule.RemoteHost}' is not a valid host name or IP address.");
            }

            if (!IsValidPort(rule.RemotePort.GetValueOrDefault()))
            {
                return ForwardValidationResult.Fail(
                    ErrorInvalidPort,
                    $"Remote port must be between {ForwardingLimits.MinPort} and {ForwardingLimits.MaxPort}.");
            }
        }

        if (rule.ListenPort < 0)
        {
            if (!hasRemoteHost && !hasRemotePort)
            {
                return ForwardValidationResult.Fail(
                    ErrorUdpTargetRequired,
                    "A UDP rule needs either a passive listen port or a unicast remote target.");
            }

            return ForwardValidationResult.Fail(
                ErrorInvalidPort,
                $"Listen port must be between 0 and {ForwardingLimits.MaxPort}.");
        }

        if (rule.ListenPort > ForwardingLimits.MaxPort)
        {
            return ForwardValidationResult.Fail(
                ErrorInvalidPort,
                $"Listen port must be between 0 and {ForwardingLimits.MaxPort}.");
        }

        return ForwardValidationResult.Ok;
    }

    private static bool IsValidPort(int port) => port is >= ForwardingLimits.MinPort and <= ForwardingLimits.MaxPort;

    private static bool IsValidEphemeralOrPort(int port) => port is >= 0 and <= ForwardingLimits.MaxPort;

    private static bool IsValidRemoteHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim();
        if (trimmed.Contains('[') || trimmed.Contains(']'))
        {
            return false;
        }

        if (IPAddress.TryParse(trimmed, out var parsedIp))
        {
            var percentIndex = trimmed.IndexOf('%');
            if (percentIndex < 0)
            {
                return true;
            }

            if (parsedIp.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            var scope = trimmed[(percentIndex + 1)..];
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
}
