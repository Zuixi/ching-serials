using System.Diagnostics;
using System.Threading.Channels;
using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

public sealed partial class BusMonitorSession
{
    private const string AmbiguousReconnectErrorKey = "Error_BusMonitorAmbiguousReconnect";

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e)
    {
        Channel<IReadOnlyList<PortDescriptor>?>? channel;
        lock (_stateLock)
        {
            if (_disposed || _reconnectAborted || !_autoReconnectEnabled || !(_pendingA || _pendingB))
            {
                return;
            }

            channel = _reconnectChannel;
        }

        // Capacity-1 DropOldest channel retains only the newest port snapshot if a reconnect
        // attempt is currently in flight, waking the single consumer without drops or lock contention.
        channel?.Writer.TryWrite(e.CurrentPorts);
    }

    private async Task RunReconnectConsumerAsync(
        ChannelReader<IReadOnlyList<PortDescriptor>?> reader,
        CancellationToken token)
    {
        try
        {
            while (await reader.WaitToReadAsync(token))
            {
                while (reader.TryRead(out var snapshot))
                {
                    await ReconcileWithRetryAsync(reader, snapshot, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the monitor stops, aborts on ambiguous dual unplug, or disposes.
        }
    }

    /// <summary>
    /// Reconciles pending slots against a port snapshot (a null snapshot means "read the current
    /// ports"). When a returning device is present but opening it fails (typically a transient
    /// access-denied while the USB-serial driver settles), retries with bounded backoff using a
    /// fresh port list. A newer PortsChanged snapshot supersedes and restarts the budget; once the
    /// budget is exhausted the slot stays degraded until the next PortsChanged event.
    /// </summary>
    private async Task ReconcileWithRetryAsync(
        ChannelReader<IReadOnlyList<PortDescriptor>?> reader,
        IReadOnlyList<PortDescriptor>? snapshot,
        CancellationToken token)
    {
        var ports = snapshot ?? ReadCurrentPortsSafely();
        var delays = ReconnectRetryDelays;
        var attempt = 0;

        while (true)
        {
            var failedA = await ReconnectSlotIfPendingAsync(BusChannelIds.ChannelA, ports, token);
            var failedB = await ReconnectSlotIfPendingAsync(BusChannelIds.ChannelB, ports, token);
            if (!(failedA || failedB) || attempt >= delays.Length)
            {
                return;
            }

            await Task.Delay(delays[attempt], token);
            attempt++;

            if (reader.TryRead(out var newer))
            {
                ports = newer ?? ReadCurrentPortsSafely();
                attempt = 0;
            }
            else
            {
                ports = ReadCurrentPortsSafely();
            }
        }
    }

    private IReadOnlyList<PortDescriptor> ReadCurrentPortsSafely()
    {
        try
        {
            return _discovery.GetPorts();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"[ChingSerials.Core] Bus monitor port reconcile failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Asks the consumer to reconcile against the current ports. Covers a device that re-enumerated
    /// before the slot was marked pending, for which no further PortsChanged would ever arrive.
    /// </summary>
    private static void RequestReconcile(Channel<IReadOnlyList<PortDescriptor>?>? channel) =>
        channel?.Writer.TryWrite(null);

    /// <summary>
    /// Returns true when a returning device was found but opening it failed, i.e. a retry with a
    /// fresh port list is worthwhile.
    /// </summary>
    private async Task<bool> ReconnectSlotIfPendingAsync(
        byte channelId,
        IReadOnlyList<PortDescriptor> ports,
        CancellationToken ct)
    {
        PortDescriptor? target;
        SerialConfig config;
        string? survivingPortName;
        PortSession session;
        FramingOptions framing;
        ReceiveViewMode viewMode;

        lock (_stateLock)
        {
            if (_disposed || _reconnectAborted || !_monitoring || !_autoReconnectEnabled)
            {
                return false;
            }

            var pending = channelId == BusChannelIds.ChannelA ? _pendingA : _pendingB;
            if (!pending)
            {
                return false;
            }

            target = channelId == BusChannelIds.ChannelA ? _targetPortA : _targetPortB;
            config = channelId == BusChannelIds.ChannelA ? _configA : _configB;
            session = channelId == BusChannelIds.ChannelA ? _sessionA : _sessionB;
            framing = _framingOptions;
            viewMode = _activeViewMode;
            survivingPortName = channelId == BusChannelIds.ChannelA
                ? GetConnectedPortNameLocked(_stateB, _sessionB)
                : GetConnectedPortNameLocked(_stateA, _sessionA);
        }

        if (target is null)
        {
            return false;
        }

        // Retain the latest framing across reconnects: frames are cut inside the inner sessions.
        session.UpdateFraming(framing, viewMode);

        var candidate = FindReconnectCandidate(ports, target, survivingPortName);
        if (candidate is null)
        {
            return false;
        }

        var claimer = ReconnectPortClaimer;
        var claimed = false;
        if (claimer is not null)
        {
            try
            {
                claimed = claimer(channelId, candidate);
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(
                    this,
                    new SessionErrorEventArgs(
                        SerialErrorKind.Unknown,
                        $"Reconnect port claimer failed for '{candidate.PortName}': {ex.Message}"));
                return false;
            }

            if (!claimed)
            {
                // The slot stays degraded; the surviving slot keeps its lease and OS handle.
                return false;
            }
        }

        try
        {
            await session.ConnectAsync(candidate, config, ct);
        }
        catch (OperationCanceledException)
        {
            ReleasePendingClaim(channelId, candidate, claimed);
            throw;
        }
        catch (Exception)
        {
            // Inner PortSession already surfaced the classified error. Release only this slot's
            // pending name and remain degraded without touching the surviving slot.
            ReleasePendingClaim(channelId, candidate, claimed);
            MarkSlotStillReconnecting(channelId);
            return true;
        }

        BusMonitorStateChangedEventArgs? args;
        var stale = false;
        lock (_stateLock)
        {
            if (_disposed || _reconnectAborted || !_monitoring)
            {
                stale = true;
                args = null;
            }
            else
            {
                var oldState = _state;
                var oldA = _stateA;
                var oldB = _stateB;

                if (channelId == BusChannelIds.ChannelA)
                {
                    _pendingA = false;
                    _stateA = SessionState.Connected;
                    _currentPortA = candidate;
                }
                else
                {
                    _pendingB = false;
                    _stateB = SessionState.Connected;
                    _currentPortB = candidate;
                }

                args = UpdateMonitorStateLocked(oldState, oldA, oldB);
            }
        }

        if (stale)
        {
            // The monitor stopped while the open was completing: the claim must not leak.
            ReleasePendingClaim(channelId, candidate, claimed);
            await DisconnectQuietlyAsync(session);
            return false;
        }

        EmitMarker(channelId, $"marker:reconnected:{candidate.PortName}");

        if (args is not null)
        {
            DrainStateEvents();
        }

        return false;
    }

    private static string? GetConnectedPortNameLocked(SessionState state, PortSession session) =>
        state == SessionState.Connected ? session.CurrentPort?.PortName : null;

    private static PortDescriptor? FindReconnectCandidate(
        IReadOnlyList<PortDescriptor> ports,
        PortDescriptor target,
        string? survivingPortName)
    {
        var targetFingerprint = target.Identity.Fingerprint;
        var normalizedSurviving = string.IsNullOrWhiteSpace(survivingPortName)
            ? null
            : DeviceIdentityParser.NormalizePortName(survivingPortName);

        foreach (var port in ports)
        {
            var normalized = DeviceIdentityParser.NormalizePortName(port.PortName);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                continue;
            }

            // Never steal the port currently open in the surviving slot.
            if (normalizedSurviving is not null
                && normalized.Equals(normalizedSurviving, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(port.Identity.Fingerprint, targetFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return port;
            }
        }

        return null;
    }

    private void ReleasePendingClaim(byte channelId, PortDescriptor candidate, bool claimed)
    {
        if (!claimed)
        {
            return;
        }

        try
        {
            ReconnectPortReleaser?.Invoke(channelId, candidate.PortName);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(
                this,
                new SessionErrorEventArgs(
                    SerialErrorKind.Unknown,
                    $"Reconnect port releaser failed for '{candidate.PortName}': {ex.Message}"));
        }
    }

    private void MarkSlotStillReconnecting(byte channelId)
    {
        BusMonitorStateChangedEventArgs? args;
        lock (_stateLock)
        {
            // A failed open that unwinds after Stop/Dispose must never resurrect a pending slot.
            if (_reconnectAborted || _disposed || !_monitoring)
            {
                return;
            }

            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            if (channelId == BusChannelIds.ChannelA)
            {
                _pendingA = true;
                _stateA = SessionState.Reconnecting;
            }
            else
            {
                _pendingB = true;
                _stateB = SessionState.Reconnecting;
            }

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (args is not null)
        {
            DrainStateEvents();
        }
    }

    private bool IsAmbiguousDualUnplugLocked()
    {
        if (!(_pendingA && _pendingB))
        {
            return false;
        }

        var identityA = _targetPortA?.Identity;
        var identityB = _targetPortB?.Identity;
        if (identityA is null || identityB is null)
        {
            return false;
        }

        // Two dongles unplugging together can only be told apart when their identity is
        // stable across COM-number changes (USB serial number or physical topology path).
        return (identityA.Confidence < DeviceIdentityConfidence.TopologyPath
                && identityB.Confidence < DeviceIdentityConfidence.TopologyPath)
            || string.Equals(identityA.Fingerprint, identityB.Fingerprint, StringComparison.OrdinalIgnoreCase);
    }
}
