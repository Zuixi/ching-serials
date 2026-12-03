using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Transport;

namespace ChingSerials.App.Shell;

/// <summary>M11.4 connection, line-control, and <c>ReleasedForFlash</c> actions.</summary>
public sealed partial class SessionWorkspace
{
    public async Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionFromMcpAsync(
        McpConnectionRequest request,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TabId is Guid requestedTab && requestedTab != TabId)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The connection request targets a different tab.");
        }

        var kind = request.Action switch
        {
            McpConnectionAction.Open => McpTabOperationKind.ConnectionOpen,
            McpConnectionAction.Close => McpTabOperationKind.ConnectionClose,
            McpConnectionAction.ReleaseForFlash => McpTabOperationKind.ConnectionReleaseForFlash,
            McpConnectionAction.Reconnect => McpTabOperationKind.ConnectionReconnect,
            _ => McpTabOperationKind.ConnectionOpen,
        };

        var options = new McpTabArbitrationOptions(
            ForceStopAutomation: request.ForceStopAutomation,
            CancelActiveMcpOperation: request.CancelActiveMcpOperation);

        var begin = await BeginMcpOperationAsync(kind, options, mcpContext, ct).ConfigureAwait(false);
        if (!begin.Allowed)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                begin.ErrorCode,
                begin.Message ?? begin.ErrorCode,
                begin.ConflictSource);
        }

        await using var op = begin.Entry!;
        try
        {
            return request.Action switch
            {
                McpConnectionAction.Open => await OpenFromMcpAsync(request, op.Token).ConfigureAwait(false),
                McpConnectionAction.Close => await CloseFromMcpAsync(op.Token).ConfigureAwait(false),
                McpConnectionAction.ReleaseForFlash => await ReleaseForFlashAsync(op.Token).ConfigureAwait(false),
                McpConnectionAction.Reconnect => await ReconnectFromMcpAsync(request, op.Token).ConfigureAwait(false),
                _ => AgentResult<ConnectionOperationResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    "Unknown connection action."),
            };
        }
        catch (OperationCanceledException)
        {
            return McpCancelled<ConnectionOperationResult>(
                "The MCP connection operation was cancelled.");
        }
        catch (SerialTransportException ex)
        {
            return AgentResult<ConnectionOperationResult>.Fail(MapTransportError(ex), ex.Message);
        }
    }

    public async Task<AgentResult<PinControlResult>> ControlLineFromMcpAsync(
        McpLineControlRequest request,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TabId != TabId)
        {
            return AgentResult<PinControlResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The line-control request targets a different tab.");
        }

        var options = new McpTabArbitrationOptions(
            CancelActiveMcpOperation: request.CancelActiveMcpOperation);
        var begin = await BeginMcpOperationAsync(McpTabOperationKind.LineControl, options, mcpContext, ct)
            .ConfigureAwait(false);
        if (!begin.Allowed)
        {
            return AgentResult<PinControlResult>.Fail(
                begin.ErrorCode,
                begin.Message ?? begin.ErrorCode,
                begin.ConflictSource);
        }

        await using var op = begin.Entry!;
        try
        {
            switch (request.Action)
            {
                case McpLineAction.Set:
                    if (request.Dtr is bool dtr)
                    {
                        Session.SetDtr(dtr);
                    }

                    if (request.Rts is bool rts)
                    {
                        Session.SetRts(rts);
                    }

                    break;

                case McpLineAction.PulseReset:
                    await PulseResetAsync(request, op.Token).ConfigureAwait(false);
                    break;

                case McpLineAction.SendBreak:
                    await Session
                        .SendBreakAsync(Math.Clamp(request.BreakMs, 10, 2_000), op.Token)
                        .ConfigureAwait(false);
                    break;

                default:
                    return AgentResult<PinControlResult>.Fail(
                        McpErrorCodes.InvalidArgument,
                        "Unknown line-control action.");
            }

            return AgentResult<PinControlResult>.Ok(new PinControlResult(TabId, Session.CurrentPins, true));
        }
        catch (OperationCanceledException)
        {
            return McpCancelled<PinControlResult>(
                "The MCP line-control operation was cancelled.");
        }
        catch (SerialTransportException ex)
        {
            return AgentResult<PinControlResult>.Fail(MapTransportError(ex), ex.Message);
        }
    }

    private async Task PulseResetAsync(McpLineControlRequest request, CancellationToken ct)
    {
        var pulseMs = Math.Clamp(request.PulseMs, 10, 2_000);
        var profile = request.ResetProfile?.Trim().ToLowerInvariant();

        switch (profile)
        {
            case "esp32_reset":
                Session.SetDtr(false);
                Session.SetRts(false);
                try
                {
                    await Task.Delay(pulseMs, ct).ConfigureAwait(false);
                }
                finally
                {
                    TryRestorePinsOnReset(() =>
                    {
                        Session.SetDtr(true);
                        Session.SetRts(true);
                    });
                }

                break;

            case "dtr_low":
                Session.SetDtr(false);
                try
                {
                    await Task.Delay(pulseMs, ct).ConfigureAwait(false);
                }
                finally
                {
                    TryRestorePinsOnReset(() => Session.SetDtr(true));
                }

                break;

            case "rts_low":
            default:
                Session.SetRts(false);
                try
                {
                    await Task.Delay(pulseMs, ct).ConfigureAwait(false);
                }
                finally
                {
                    TryRestorePinsOnReset(() => Session.SetRts(true));
                }

                break;
        }
    }

    private void TryRestorePinsOnReset(Action restore)
    {
        try
        {
            if (Session.State == SessionState.Connected)
            {
                restore();
            }
        }
        catch (Exception ex) when (ex is SerialTransportException or InvalidOperationException or IOException)
        {
            // Best-effort pin restoration on cancellation.
        }
    }

    private async Task<AgentResult<ConnectionOperationResult>> OpenFromMcpAsync(
        McpConnectionRequest request,
        CancellationToken ct)
    {
        if (IsReleasedForFlash)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.ReleasedForFlash,
                "The tab is released for flashing; call reconnect instead.");
        }

        var port = ResolveRequestedPort(request);
        if (port is null)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.PortNotFound,
                "The requested port is not present.");
        }

        // Validate device binding BEFORE the idempotent AlreadyConnected check (Spec 12 §2.2).
        var expected = request.ExpectedDeviceFingerprint;
        if (!string.IsNullOrWhiteSpace(expected)
            && !string.Equals(expected, port.Identity.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabMcpNotAuthorized,
                "The requested device does not match the authorized device for this tab.");
        }

        var config = request.Config ?? PendingConfig;
        if (Session.State == SessionState.Connected)
        {
            var samePort = AreSamePort(Session.CurrentPort?.PortName, port.PortName);
            if (samePort && Session.CurrentConfig == config)
            {
                return AgentResult<ConnectionOperationResult>.Ok(CurrentConnectionResult(portChanged: false));
            }

            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.AlreadyConnected,
                "The tab is already connected with a different port or configuration; call close first.");
        }

        if (Session.State is SessionState.Connecting or SessionState.Reconnecting)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabBusy,
                "The tab is already changing connection state.");
        }

        SelectedPort = port;
        await ConnectFromMcpAsync(
            port,
            config,
            restorePins: false,
            pins: null,
            preserveExistingLeaseOnFailure: false,
            ct).ConfigureAwait(false);
        return AgentResult<ConnectionOperationResult>.Ok(CurrentConnectionResult(portChanged: true));
    }

    private async Task<AgentResult<ConnectionOperationResult>> CloseFromMcpAsync(CancellationToken ct)
    {
        await StopAllUserTxAndDisconnectAsync(ct).ConfigureAwait(false);
        ClearReleasedForFlashState(releaseLease: true);
        return AgentResult<ConnectionOperationResult>.Ok(CurrentConnectionResult(portChanged: false));
    }

    private async Task<AgentResult<ConnectionOperationResult>> ReleaseForFlashAsync(CancellationToken ct)
    {
        if (IsReleasedForFlash)
        {
            return AgentResult<ConnectionOperationResult>.Ok(CurrentConnectionResult(portChanged: false));
        }

        var port = Session.CurrentPort ?? SelectedPort;
        if (Session.State != SessionState.Connected || port is null)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.NotConnected,
                "The tab is not connected.");
        }

        var snapshot = new ReleasedForFlashSnapshot(
            port,
            port.Identity,
            Session.CurrentConfig,
            Session.CurrentPins,
            Session.AutoReconnectEnabled,
            DateTimeOffset.UtcNow);

        Volatile.Write(ref _releasedSnapshot, snapshot);
        Session.AutoReconnectEnabled = false;

        await Session.DisconnectAsync(ct).ConfigureAwait(false);
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);

        return AgentResult<ConnectionOperationResult>.Ok(new ConnectionOperationResult(
            TabId,
            Session.State,
            IsConnected: false,
            IsReleasedForFlash: true,
            snapshot.Port.PortName,
            PortChanged: false));
    }

    private async Task<AgentResult<ConnectionOperationResult>> ReconnectFromMcpAsync(
        McpConnectionRequest request,
        CancellationToken ct)
    {
        var snapshot = Volatile.Read(ref _releasedSnapshot);
        if (snapshot is null)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.PortNotFound,
                "The tab has no released-for-flash snapshot to reconnect.");
        }

        if (!string.IsNullOrWhiteSpace(request.ExpectedDeviceFingerprint)
            && !string.Equals(
                request.ExpectedDeviceFingerprint,
                snapshot.Identity.Fingerprint,
                StringComparison.OrdinalIgnoreCase))
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabMcpNotAuthorized,
                "The requested device does not match the released device.");
        }

        var expectedFingerprint = snapshot.Identity.Fingerprint;
        var waitMs = Math.Clamp(request.WaitForPortMs, 0, 30_000);
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(waitMs);
        var lastErrorCode = McpErrorCodes.PortNotFound;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var candidate = ResolveReconnectCandidate(snapshot, expectedFingerprint);
            if (candidate is not null)
            {
                var samePortAsReleased = AreSamePort(snapshot.Port.PortName, candidate.PortName);
                try
                {
                    await ConnectFromMcpAsync(
                        candidate,
                        snapshot.Config,
                        request.RestorePins,
                        snapshot.Pins,
                        preserveExistingLeaseOnFailure: samePortAsReleased,
                        ct).ConfigureAwait(false);

                    SelectedPort = candidate;
                    Session.AutoReconnectEnabled = snapshot.PreviousAutoReconnect;

                    var changed = !samePortAsReleased;
                    if (changed)
                    {
                        // The device re-enumerated under a new COM number: drop the stale lease so the
                        // previous number does not stay reserved for this tab.
                        _leaseRegistry.Release(snapshot.Port.PortName, TabId);
                    }

                    ClearReleasedForFlashState(releaseLease: false);

                    return AgentResult<ConnectionOperationResult>.Ok(CurrentConnectionResult(changed));
                }
                catch (SerialTransportException ex)
                {
                    lastErrorCode = MapTransportError(ex);
                    if (lastErrorCode != McpErrorCodes.PortBusy)
                    {
                        throw;
                    }
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return AgentResult<ConnectionOperationResult>.Fail(
                    lastErrorCode,
                    lastErrorCode == McpErrorCodes.PortBusy
                        ? "The port is still held by another process."
                        : "The released device has not reappeared.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
    }

    private PortDescriptor? ResolveReconnectCandidate(
        ReleasedForFlashSnapshot snapshot,
        string expectedFingerprint)
    {
        var ports = _portDiscovery.GetPorts();
        if (ports.Count == 0)
        {
            return null;
        }

        // 1. Exact granted-device fingerprint.
        foreach (var port in ports)
        {
            if (string.Equals(port.Identity.Fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return port;
            }
        }

        // 2. Unique VID/PID match of the granted device. USB-serial bridges may re-enumerate under a
        // new fingerprint without a serial number, so accept them unless both sides expose different
        // non-empty serial numbers (which would indicate a distinct physical board).
        var vendorId = snapshot.Identity.VendorId;
        var productId = snapshot.Identity.ProductId;
        if (!string.IsNullOrWhiteSpace(vendorId) && !string.IsNullOrWhiteSpace(productId))
        {
            var byVidPid = ports
                .Where(p => string.Equals(p.Identity.VendorId, vendorId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Identity.ProductId, productId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (byVidPid.Count == 1
                && !SerialNumbersConflict(
                    snapshot.Identity.SerialNumber,
                    byVidPid[0].Identity.SerialNumber))
            {
                return byVidPid[0];
            }
        }

        // 3. The original port name for virtual/legacy ports that carry no VID/PID (e.g. com0com).
        if (string.IsNullOrWhiteSpace(vendorId) || string.IsNullOrWhiteSpace(productId))
        {
            foreach (var port in ports)
            {
                if (AreSamePort(port.PortName, snapshot.Port.PortName))
                {
                    return port;
                }
            }
        }

        return null;
    }

    private static bool SerialNumbersConflict(string? expected, string? candidate) =>
        !string.IsNullOrWhiteSpace(expected)
        && !string.IsNullOrWhiteSpace(candidate)
        && !string.Equals(expected, candidate, StringComparison.OrdinalIgnoreCase);

    private async Task ConnectFromMcpAsync(
        PortDescriptor port,
        SerialConfig config,
        bool restorePins,
        PinSignals? pins,
        bool preserveExistingLeaseOnFailure,
        CancellationToken ct)
    {
        var leaseTitle = FormatLeaseTitle(port, config);
        if (!_leaseRegistry.TryAcquire(
            port.PortName,
            TabId,
            leaseTitle,
            SessionState.Connecting,
            out var existingOwner))
        {
            throw new SerialTransportException(
                SerialErrorKind.PortBusy,
                $"Port {port.PortName} is in use by {existingOwner.OwnerTabTitle}.");
        }

        string? previousLeasedPort;
        lock (_stateLock)
        {
            previousLeasedPort = _leasedPort;
            _leasedPort = port.PortName;
            _pendingReconnectLeasePort = null;
        }

        try
        {
            Session.UpdateFraming(Session.FramingOptions, DisplayOptions.ViewMode);
            await Session.ConnectAsync(port, config, ct).ConfigureAwait(false);

            if (restorePins && pins is PinSignals restored)
            {
                Session.SetDtr(restored.Dtr);
                Session.SetRts(restored.Rts);
            }
        }
        catch
        {
            if (Session.State == SessionState.Disconnected)
            {
                if (preserveExistingLeaseOnFailure)
                {
                    // Preserve the ReleasedForFlash lease so a PORT_BUSY retry never drops ownership.
                    lock (_stateLock)
                    {
                        _leasedPort = previousLeasedPort ?? port.PortName;
                    }
                }
                else
                {
                    lock (_stateLock)
                    {
                        if (AreSamePort(_leasedPort, port.PortName))
                        {
                            _leasedPort = previousLeasedPort is not null
                                && !AreSamePort(previousLeasedPort, port.PortName)
                                ? previousLeasedPort
                                : null;
                        }
                    }

                    _leaseRegistry.Release(port.PortName, TabId);
                }
            }

            throw;
        }
    }

    private PortDescriptor? ResolveRequestedPort(McpConnectionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.PortName))
        {
            var requested = request.PortName.Trim();
            foreach (var port in _portDiscovery.GetPorts())
            {
                if (AreSamePort(port.PortName, requested))
                {
                    return port;
                }
            }

            var selected = SelectedPort;
            if (selected is not null && AreSamePort(selected.PortName, requested))
            {
                return selected;
            }

            var current = Session.CurrentPort;
            if (current is not null && AreSamePort(current.PortName, requested))
            {
                return current;
            }

            return null;
        }

        if (!string.IsNullOrWhiteSpace(request.DeviceFingerprint))
        {
            var requestedFp = request.DeviceFingerprint.Trim();
            foreach (var port in _portDiscovery.GetPorts())
            {
                if (string.Equals(port.Identity.Fingerprint, requestedFp, StringComparison.OrdinalIgnoreCase))
                {
                    return port;
                }
            }

            var selected = SelectedPort;
            if (selected is not null
                && string.Equals(selected.Identity.Fingerprint, requestedFp, StringComparison.OrdinalIgnoreCase))
            {
                return selected;
            }

            var current = Session.CurrentPort;
            if (current is not null
                && string.Equals(current.Identity.Fingerprint, requestedFp, StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }

            return null;
        }

        return SelectedPort ?? Session.CurrentPort;
    }

    private ConnectionOperationResult CurrentConnectionResult(bool portChanged) =>
        new(
            TabId,
            Session.State,
            Session.State == SessionState.Connected,
            IsReleasedForFlash,
            IsReleasedForFlash ? ReleasedForFlashPortName : Session.CurrentPort?.PortName,
            portChanged);
}
