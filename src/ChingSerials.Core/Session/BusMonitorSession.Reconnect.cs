using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

public sealed partial class BusMonitorSession
{
    private const string AmbiguousReconnectErrorKey = "Error_BusMonitorAmbiguousReconnect";

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e)
    {
        lock (_stateLock)
        {
            if (_disposed || _reconnectAborted || !_autoReconnectEnabled || !(_pendingA || _pendingB))
            {
                return;
            }

            if (_reconnectCts is null || _reconnectCts.IsCancellationRequested)
            {
                return;
            }

            // Retain only the newest snapshot. If a runner is already awaiting a ConnectAsync,
            // it drains this snapshot as soon as the in-flight attempt finishes.
            _latestReconnectPorts = e.CurrentPorts;
            _hasPendingPortsUpdate = true;

            if (_reconnectTask is not null)
            {
                return;
            }

            var runnerId = ++_reconnectRunnerId;
            var token = _reconnectCts.Token;
            _reconnectTask = Task.Run(() => RunReconnectLoopAsync(runnerId, token), CancellationToken.None);
        }
    }

    private async Task RunReconnectLoopAsync(long runnerId, CancellationToken token)
    {
        try
        {
            await _reconnectGate.WaitAsync(token);
            try
            {
                while (true)
                {
                    IReadOnlyList<PortDescriptor> ports;
                    lock (_stateLock)
                    {
                        if (_disposed || _reconnectAborted
                            || !_hasPendingPortsUpdate || _latestReconnectPorts is null)
                        {
                            if (_reconnectRunnerId == runnerId)
                            {
                                _hasPendingPortsUpdate = false;
                                _latestReconnectPorts = null;
                                _reconnectTask = null;
                            }

                            return;
                        }

                        ports = _latestReconnectPorts;
                        _latestReconnectPorts = null;
                        _hasPendingPortsUpdate = false;
                    }

                    await ReconnectSlotIfPendingAsync(BusChannelIds.ChannelA, ports, token);
                    await ReconnectSlotIfPendingAsync(BusChannelIds.ChannelB, ports, token);
                }
            }
            finally
            {
                _reconnectGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the monitor stops or the slot was aborted mid-attempt.
        }
        catch (ObjectDisposedException)
        {
            // Expected during teardown.
        }
        finally
        {
            lock (_stateLock)
            {
                // Never clear the task reference belonging to a newer runner.
                if (_reconnectRunnerId == runnerId)
                {
                    _reconnectTask = null;
                }
            }
        }
    }

    private async Task ReconnectSlotIfPendingAsync(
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
                return;
            }

            var pending = channelId == BusChannelIds.ChannelA ? _pendingA : _pendingB;
            if (!pending)
            {
                return;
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
            return;
        }

        // Retain the latest framing across reconnects: frames are cut inside the inner sessions.
        session.UpdateFraming(framing, viewMode);

        var candidate = FindReconnectCandidate(ports, target, survivingPortName);
        if (candidate is null)
        {
            return;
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
                return;
            }

            if (!claimed)
            {
                // The slot stays degraded; the surviving slot keeps its lease and OS handle.
                return;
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
            return;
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
            return;
        }

        EmitMarker(channelId, $"marker:reconnected:{candidate.PortName}");

        if (args is not null)
        {
            StateChanged?.Invoke(this, args);
        }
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
            if (_reconnectAborted)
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
            StateChanged?.Invoke(this, args);
        }
    }

    private void EnsureReconnectWatcher()
    {
        CancellationTokenSource? previous;
        lock (_stateLock)
        {
            if (!_autoReconnectEnabled || _reconnectAborted || !(_pendingA || _pendingB))
            {
                return;
            }

            if (_reconnectCts is not null && !_reconnectCts.IsCancellationRequested)
            {
                return;
            }

            previous = _reconnectCts;
            _reconnectCts = new CancellationTokenSource();
        }

        previous?.Dispose();
        _discovery.StartWatching();
    }

    private void CheckAmbiguousDualUnplug()
    {
        bool abort;
        lock (_stateLock)
        {
            if (!(_pendingA && _pendingB))
            {
                return;
            }

            var identityA = _targetPortA?.Identity;
            var identityB = _targetPortB?.Identity;
            if (identityA is null || identityB is null)
            {
                return;
            }

            // Two dongles unplugging together can only be told apart when their identity is
            // stable across COM-number changes (USB serial number or physical topology path).
            abort = (identityA.Confidence < DeviceIdentityConfidence.TopologyPath
                    && identityB.Confidence < DeviceIdentityConfidence.TopologyPath)
                || string.Equals(identityA.Fingerprint, identityB.Fingerprint, StringComparison.OrdinalIgnoreCase);
        }

        if (abort)
        {
            AbortAmbiguousReconnect();
        }
    }

    private void AbortAmbiguousReconnect()
    {
        BusMonitorStateChangedEventArgs? args;
        CancellationTokenSource? reconnectCts;

        lock (_stateLock)
        {
            if (_reconnectAborted)
            {
                return;
            }

            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            _reconnectAborted = true;
            _monitoring = false;
            _pendingA = false;
            _pendingB = false;
            _stateA = SessionState.Disconnected;
            _stateB = SessionState.Disconnected;
            reconnectCts = _reconnectCts;
            _reconnectCts = null;

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        CancelAndDisposeCts(reconnectCts);

        ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(SerialErrorKind.Unknown, AmbiguousReconnectErrorKey));

        if (args is not null)
        {
            StateChanged?.Invoke(this, args);
        }
    }
}
