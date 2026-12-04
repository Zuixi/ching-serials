namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Default internal factory producing TCP server, TCP client, and UDP endpoint actors.
/// </summary>
internal sealed class ForwardEndpointFactory : IForwardEndpointFactory
{
    public IForwardEndpoint Create(
        ForwardRule rule,
        ForwardInboundAsync onInbound,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(rule);

        return rule.Mode switch
        {
            ForwardMode.TcpServer => new TcpServerForwardEndpoint(rule, onInbound, onSnapshotChanged, timeProvider),
            ForwardMode.TcpClient => new TcpClientForwardEndpoint(rule, onInbound, onSnapshotChanged, timeProvider),
            ForwardMode.Udp => new UdpForwardEndpoint(rule, onInbound, onSnapshotChanged, timeProvider),
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule.Mode, $"Unsupported forwarding mode '{rule.Mode}'."),
        };
    }
}
