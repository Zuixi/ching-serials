using ChingSerials.Core.Forwarding;

namespace ChingSerials.App.Shell;

/// <summary>
/// M12.2 forwarding lifecycle: the tab owns exactly one <see cref="IPortForwarderEngine"/> and
/// binds its inbound write gate to the workspace's manual-TX lockout. Start/stop is explicit so
/// nothing ever starts on tab creation or after loading persisted rule configuration.
/// </summary>
public sealed partial class SessionWorkspace
{
    public Task StartForwardingAsync(ForwardRule rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return Forwarder.StartRuleAsync(rule, ct);
    }

    public Task StartAllForwardingAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return Forwarder.StartAllAsync(rules, ct);
    }

    public Task StopForwardingAsync(string? ruleId = null, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(ruleId)
            ? Forwarder.StopAllAsync(ct)
            : Forwarder.StopRuleAsync(ruleId, ct);

    private void InitializeForwardingArbitration()
    {
        UpdateForwarderInboundBlock();
        ManualTxBlockedChanged += OnManualTxBlockedChangedForForwarding;
    }

    private void DisposeForwardingArbitration()
    {
        ManualTxBlockedChanged -= OnManualTxBlockedChangedForForwarding;
    }

    private void OnManualTxBlockedChangedForForwarding(object? sender, bool blocked) =>
        UpdateForwarderInboundBlock();

    private void UpdateForwarderInboundBlock() =>
        Forwarder.IsInboundWriteBlocked = IsManualTxBlocked || IsModbusActive;
}
