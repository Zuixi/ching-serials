using System.Net;

namespace ChingSerials.Core.Forwarding;

public sealed partial class PortForwarderEngine
{
    private async Task StartAllCoreAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct)
    {
        foreach (var rule in rules)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await StartRuleCoreAsync(rule, ct).ConfigureAwait(false);
            }
            catch (ForwardRuleValidationException ex)
            {
                SetFaultedRule(rule, ex.ErrorKey);
            }
            catch (ArgumentException)
            {
                SetFaultedRule(rule, ForwardRuleValidator.ErrorInvalidHost);
            }
        }
    }

    private async Task StartRuleCoreAsync(ForwardRule rule, CancellationToken ct)
    {
        // Replacing a rule with the same id must release the prior endpoint before validation or
        // conflict detection runs on the updated configuration.
        if (HasRule(rule.Id))
        {
            await StopRuleCoreAsync(rule.Id!).ConfigureAwait(false);
        }

        var validation = ForwardRuleValidator.Validate(rule, CountActiveRulesFor(rule.Id));
        if (!validation.IsValid)
        {
            var errorKey = validation.ErrorKey ?? ForwardRuleValidator.ErrorInvalidHost;
            throw new ForwardRuleValidationException(
                errorKey,
                validation.ErrorDetail ?? errorKey);
        }

        if (HasEndpointConflict(rule))
        {
            SetFaultedRule(rule, ForwardRuleValidator.ErrorEndpointConflict);
            throw new ForwardRuleValidationException(
                ForwardRuleValidator.ErrorEndpointConflict,
                "Another running rule already targets the same endpoint.");
        }

        IForwardEndpoint endpoint;
        try
        {
            endpoint = _endpointFactory.Create(rule, WriteInboundAsync, OnEndpointSnapshotChanged, _timeProvider);
        }
        catch (Exception)
        {
            SetFaultedRule(rule, ForwardRuleValidator.ErrorConnectFailed);
            return;
        }

        lock (_stateLock)
        {
            _endpoints.Add(rule.Id, endpoint);
            _rules[rule.Id] = rule;
            _faultedRules.Remove(rule.Id);
            _runningIds.Remove(rule.Id);
            _lastStates.Remove(rule.Id);
            RebuildTrackedLocked();
        }

        try
        {
            await endpoint.StartAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RemoveAndDisposeEndpointAsync(rule.Id, endpoint).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await RemoveAndDisposeEndpointAsync(rule.Id, endpoint).ConfigureAwait(false);
            SetFaultedRule(rule, ForwardRuleValidator.ErrorConnectFailed);
        }
    }

    private async Task StopRuleCoreAsync(string ruleId)
    {
        IForwardEndpoint? endpoint;
        lock (_stateLock)
        {
            _faultedRules.Remove(ruleId);
            // Ownership of the removed endpoint transfers to StopAndDisposeEndpointAsync.
#pragma warning disable CA2000
            _endpoints.Remove(ruleId, out endpoint);
#pragma warning restore CA2000
            _rules.Remove(ruleId);
            _runningIds.Remove(ruleId);
            _lastStates.Remove(ruleId);
            RebuildTrackedLocked();
        }

        if (endpoint is not null)
        {
            await StopAndDisposeEndpointAsync(endpoint).ConfigureAwait(false);
        }

        RaiseStatusNow();
    }

    private async Task StopAllCoreAsync()
    {
        IForwardEndpoint[] endpoints;
        lock (_stateLock)
        {
            endpoints = [.. _endpoints.Values];
            _endpoints.Clear();
            _rules.Clear();
            _faultedRules.Clear();
            _runningIds.Clear();
            _lastStates.Clear();
            RebuildTrackedLocked();
        }

        var stops = new List<Task>(endpoints.Length);
        foreach (var endpoint in endpoints)
        {
            stops.Add(StopAndDisposeEndpointAsync(endpoint));
        }

        if (stops.Count > 0)
        {
            await Task.WhenAll(stops).ConfigureAwait(false);
        }

        RaiseStatusNow();
    }

    private async Task RemoveAndDisposeEndpointAsync(string ruleId, IForwardEndpoint endpoint)
    {
        lock (_stateLock)
        {
            if (_endpoints.TryGetValue(ruleId, out var current) && ReferenceEquals(current, endpoint))
            {
                _endpoints.Remove(ruleId);
                _rules.Remove(ruleId);
                _runningIds.Remove(ruleId);
                _lastStates.Remove(ruleId);
                RebuildTrackedLocked();
            }
        }

        await StopAndDisposeEndpointAsync(endpoint).ConfigureAwait(false);
    }

    private static async Task StopAndDisposeEndpointAsync(IForwardEndpoint endpoint)
    {
        try
        {
            await endpoint.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await endpoint.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void SetFaultedRule(ForwardRule rule, string errorKey)
    {
        var faultId = rule.Id ?? string.Empty;
        lock (_stateLock)
        {
            _endpoints.Remove(faultId);
            _rules.Remove(faultId);
            _runningIds.Remove(faultId);
            _lastStates.Remove(faultId);
            _faultedRules[faultId] = new ForwardRuleSnapshot(
                RuleId: faultId,
                Mode: rule.Mode,
                State: ForwardRuleState.Faulted,
                BoundPort: null,
                ActiveClients: 0,
                UdpPeerCount: 0,
                BytesSerialToNetwork: 0,
                BytesNetworkToSerial: 0,
                DroppedOutbound: 0,
                SuppressedInbound: 0,
                InboundWriteFailures: 0,
                ClientsAccepted: 0,
                ClientsRejected: 0,
                LastErrorKey: errorKey,
                LastStateChangeUtc: _timeProvider.GetUtcNow());
            RebuildTrackedLocked();
        }

        RaiseStatusNow();
    }

    private bool HasRule(string? ruleId)
    {
        if (string.IsNullOrEmpty(ruleId))
        {
            return false;
        }

        lock (_stateLock)
        {
            return _endpoints.ContainsKey(ruleId) || _faultedRules.ContainsKey(ruleId);
        }
    }

    private int CountActiveRulesFor(string? ruleId)
    {
        lock (_stateLock)
        {
            if (string.IsNullOrEmpty(ruleId))
            {
                return _runningIds.Count;
            }

            return _runningIds.Contains(ruleId) ? _runningIds.Count - 1 : _runningIds.Count;
        }
    }

    private bool HasEndpointConflict(ForwardRule candidate)
    {
        lock (_stateLock)
        {
            foreach (var activeId in _runningIds)
            {
                if (string.Equals(activeId, candidate.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                if (_rules.TryGetValue(activeId, out var activeRule)
                    && ConflictsWith(candidate, activeRule))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ConflictsWith(ForwardRule candidate, ForwardRule active) =>
        LocalBindConflicts(candidate, active) || RemoteTargetConflicts(candidate, active);

    private static bool LocalBindConflicts(ForwardRule candidate, ForwardRule active)
    {
        if (candidate.Mode is not (ForwardMode.TcpServer or ForwardMode.Udp)
            || active.Mode != candidate.Mode
            || candidate.ListenPort <= 0
            || candidate.ListenPort != active.ListenPort)
        {
            return false;
        }

        if (TryParseCanonicalIp(candidate.BindHost, out var ipA, out var scopeA)
            && TryParseCanonicalIp(active.BindHost, out var ipB, out var scopeB))
        {
            if (ipA.AddressFamily != ipB.AddressFamily)
            {
                return false;
            }

            if (IsWildcardIp(ipA) || IsWildcardIp(ipB))
            {
                return true;
            }

            return ipA.Equals(ipB) && string.Equals(scopeA, scopeB, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(
            candidate.BindHost?.Trim(),
            active.BindHost?.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool RemoteTargetConflicts(ForwardRule candidate, ForwardRule active)
    {
        if (!HasRemoteTarget(candidate)
            || !HasRemoteTarget(active)
            || active.Mode != candidate.Mode
            || candidate.RemotePort != active.RemotePort)
        {
            return false;
        }

        if (TryParseCanonicalIp(candidate.RemoteHost, out var ipA, out var scopeA)
            && TryParseCanonicalIp(active.RemoteHost, out var ipB, out var scopeB))
        {
            return ipA.AddressFamily == ipB.AddressFamily
                && ipA.Equals(ipB)
                && string.Equals(scopeA, scopeB, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(
            candidate.RemoteHost?.Trim(),
            active.RemoteHost?.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasRemoteTarget(ForwardRule rule) =>
        rule.Mode == ForwardMode.TcpClient
        || (rule.Mode == ForwardMode.Udp && !string.IsNullOrWhiteSpace(rule.RemoteHost));

    private static bool TryParseCanonicalIp(string? host, out IPAddress address, out string scope)
    {
        scope = string.Empty;
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim();
        var percentIndex = trimmed.IndexOf('%');
        if (percentIndex >= 0)
        {
            scope = trimmed[(percentIndex + 1)..];
        }

        if (!IPAddress.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    private static bool IsWildcardIp(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private void RebuildTrackedLocked()
    {
        var tracked = new List<IForwardEndpoint>(_endpoints.Count);
        foreach (var endpoint in _endpoints.Values)
        {
            tracked.Add(endpoint);
        }

        Volatile.Write(ref _trackedEndpoints, [.. tracked]);
        RebuildActiveLocked();
    }

    private void RebuildActiveLocked()
    {
        var active = new List<IForwardEndpoint>(_runningIds.Count);
        foreach (var endpoint in _endpoints.Values)
        {
            if (_runningIds.Contains(endpoint.RuleId))
            {
                active.Add(endpoint);
            }
        }

        var mirrorCount = 0;
        foreach (var endpoint in active)
        {
            if (endpoint.MirrorLocalTx)
            {
                mirrorCount++;
            }
        }

        Volatile.Write(ref _activeEndpoints, [.. active]);
        Volatile.Write(ref _mirrorTxRuleCount, mirrorCount);
    }

    private static bool IsRunningState(ForwardRuleState state) =>
        state is ForwardRuleState.Listening or ForwardRuleState.Connecting or ForwardRuleState.Connected;
}
