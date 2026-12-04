using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Forwarding;

public sealed partial class PortForwarderEngine
{
    private async ValueTask<InboundWriteOutcome> WriteInboundAsync(
        ForwardRule rule,
        ReadOnlyMemory<byte> chunk,
        CancellationToken ct)
    {
        var session = Volatile.Read(ref _session);
        if (!CanWriteInbound(session, rule))
        {
            return InboundWriteOutcome.Suppressed;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _engineCts.Token);
            await _inboundGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                session = Volatile.Read(ref _session);
                if (!CanWriteInbound(session, rule))
                {
                    return InboundWriteOutcome.Suppressed;
                }

                await session!.SendRawAsync(chunk, linked.Token).ConfigureAwait(false);
                return InboundWriteOutcome.Written;
            }
            finally
            {
                _inboundGate.Release();
            }
        }
        catch (Exception ex) when (ex is SerialTransportException
            or OperationCanceledException
            or ObjectDisposedException)
        {
            return InboundWriteOutcome.Failed;
        }
    }

    private bool CanWriteInbound(IPortSession? session, ForwardRule rule)
    {
        if (session is null)
        {
            return false;
        }

        if (_isReadOnly || _isInboundWriteBlocked)
        {
            return false;
        }

        if (rule.Direction != ForwardDirection.Bidirectional)
        {
            return false;
        }

        return session.State == SessionState.Connected;
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) => RaiseStatusNow();

    private void OnEndpointSnapshotChanged(ForwardRuleSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var raiseImmediately = false;
        lock (_stateLock)
        {
            if (!_endpoints.ContainsKey(snapshot.RuleId))
            {
                return;
            }

            if (!_lastStates.TryGetValue(snapshot.RuleId, out var previousState)
                || previousState != snapshot.State)
            {
                raiseImmediately = true;
                _lastStates[snapshot.RuleId] = snapshot.State;
            }

            var isRunning = IsRunningState(snapshot.State);
            var wasRunning = _runningIds.Contains(snapshot.RuleId);
            if (isRunning != wasRunning)
            {
                if (isRunning)
                {
                    _runningIds.Add(snapshot.RuleId);
                }
                else
                {
                    _runningIds.Remove(snapshot.RuleId);
                }

                RebuildActiveLocked();
            }
        }

        if (raiseImmediately)
        {
            RaiseStatusNow();
        }
        else
        {
            ScheduleStatus();
        }
    }

    private void ScheduleStatus()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _statusPending, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _statusTimer.Change(
                TimeSpan.FromMilliseconds(ForwardingLimits.StatusThrottleMs),
                Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            Interlocked.Exchange(ref _statusPending, 0);
        }
    }

    private void OnStatusTimerTick(object? state)
    {
        Interlocked.Exchange(ref _statusPending, 0);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        RaiseStatusNow();
    }

    private void RaiseStatusNow()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ForwardEngineStatus status;
        try
        {
            status = BuildStatus();
        }
        catch (Exception)
        {
            return;
        }

        try
        {
            StatusChanged?.Invoke(this, status);
        }
        catch (Exception)
        {
            // A subscriber exception must never perturb a socket loop or the fan-out pump.
        }
    }

    private ForwardEngineStatus BuildStatus()
    {
        var snapshots = CollectSnapshots();
        long serialToNetwork = 0;
        long networkToSerial = 0;
        long droppedOutbound = 0;
        long suppressedInbound = 0;
        foreach (var snapshot in snapshots)
        {
            serialToNetwork += snapshot.BytesSerialToNetwork;
            networkToSerial += snapshot.BytesNetworkToSerial;
            droppedOutbound += snapshot.DroppedOutbound;
            suppressedInbound += snapshot.SuppressedInbound;
        }

        return new ForwardEngineStatus(
            IsRunning,
            snapshots,
            serialToNetwork,
            networkToSerial,
            droppedOutbound,
            Interlocked.Read(ref _ingressDropped),
            suppressedInbound);
    }

    private List<ForwardRuleSnapshot> CollectSnapshots()
    {
        IForwardEndpoint[] tracked;
        ForwardRuleSnapshot[] faulted;
        lock (_stateLock)
        {
            tracked = _trackedEndpoints;
            faulted = _faultedRules.Count == 0 ? [] : [.. _faultedRules.Values];
        }

        var snapshots = new List<ForwardRuleSnapshot>(tracked.Length + faulted.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in tracked)
        {
            if (seen.Add(endpoint.RuleId))
            {
                snapshots.Add(endpoint.Snapshot);
            }
        }

        foreach (var snapshot in faulted)
        {
            if (seen.Add(snapshot.RuleId))
            {
                snapshots.Add(snapshot);
            }
        }

        return snapshots;
    }
}
