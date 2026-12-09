using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

public sealed partial class BusMonitorSession
{
    private BusMonitorState ComputeMonitorStateLocked()
    {
        if (_pendingA || _pendingB)
        {
            return BusMonitorState.DegradedReconnecting;
        }

        if (_stateA == SessionState.Connected && _stateB == SessionState.Connected)
        {
            return BusMonitorState.Monitoring;
        }

        if (_isStarting
            && (_stateA is SessionState.Connecting or SessionState.Connected
                || _stateB is SessionState.Connecting or SessionState.Connected))
        {
            return BusMonitorState.Connecting;
        }

        return BusMonitorState.Disconnected;
    }

    private BusMonitorStateChangedEventArgs? UpdateMonitorStateLocked(
        BusMonitorState oldState,
        SessionState oldA,
        SessionState oldB)
    {
        _state = ComputeMonitorStateLocked();
        if (oldState == _state && oldA == _stateA && oldB == _stateB)
        {
            return null;
        }

        // Enqueued while still holding _stateLock so queue order always equals transition order.
        var args = new BusMonitorStateChangedEventArgs(oldState, _state, _stateA, _stateB);
        _stateEventQueue.Enqueue(args);
        return args;
    }

    /// <summary>
    /// Delivers queued state transitions strictly in order. Exactly one thread drains at a time
    /// (re-entrant and concurrent callers return immediately; the active drainer picks their
    /// events up), so subscribers can never observe A→B after B→C.
    /// </summary>
    private void DrainStateEvents()
    {
        lock (_stateLock)
        {
            if (_isDrainingStateEvents)
            {
                return;
            }

            _isDrainingStateEvents = true;
        }

        try
        {
            while (true)
            {
                BusMonitorStateChangedEventArgs next;
                lock (_stateLock)
                {
                    if (!_stateEventQueue.TryDequeue(out next!))
                    {
                        _isDrainingStateEvents = false;
                        return;
                    }
                }

                try
                {
                    StateChanged?.Invoke(this, next);
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"[ChingSerials.Core] Bus monitor StateChanged subscriber failed: {ex}");
                }
            }
        }
        catch
        {
            lock (_stateLock)
            {
                _isDrainingStateEvents = false;
            }

            throw;
        }
    }

    private void OnSessionAStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        OnInnerStateChanged(BusChannelIds.ChannelA, e);

    private void OnSessionBStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        OnInnerStateChanged(BusChannelIds.ChannelB, e);

    private void OnInnerStateChanged(byte channelId, SessionStateChangedEventArgs e)
    {
        BusMonitorStateChangedEventArgs? args;
        lock (_stateLock)
        {
            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            if (channelId == BusChannelIds.ChannelA)
            {
                _currentPortA = e.Port ?? _currentPortA;
                if (!_pendingA && !_reconnectAborted)
                {
                    _stateA = e.NewState;
                }
            }
            else
            {
                _currentPortB = e.Port ?? _currentPortB;
                if (!_pendingB && !_reconnectAborted)
                {
                    _stateB = e.NewState;
                }
            }

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (args is not null)
        {
            DrainStateEvents();
        }
    }

    private void OnSessionAErrorOccurred(object? sender, SessionErrorEventArgs e) =>
        OnInnerErrorOccurred(BusChannelIds.ChannelA, e);

    private void OnSessionBErrorOccurred(object? sender, SessionErrorEventArgs e) =>
        OnInnerErrorOccurred(BusChannelIds.ChannelB, e);

    private void OnInnerErrorOccurred(byte channelId, SessionErrorEventArgs e)
    {
        if (e.Kind == SerialErrorKind.DeviceRemoved)
        {
            HandleChannelDeviceRemoved(channelId, e);
            return;
        }

        // A slot that is retrying its re-open would otherwise raise one banner per attempt.
        // Forward only the first error of each reconnect episode; log the rest.
        lock (_stateLock)
        {
            var isPending = channelId == BusChannelIds.ChannelA ? _pendingA : _pendingB;
            if (isPending)
            {
                var alreadyReported = channelId == BusChannelIds.ChannelA
                    ? _reconnectErrorReportedA
                    : _reconnectErrorReportedB;
                if (alreadyReported)
                {
                    Trace.TraceWarning($"[ChingSerials.Core] Suppressed repeated reconnect error on channel {channelId}: {e.Kind} {e.Detail}");
                    return;
                }

                if (channelId == BusChannelIds.ChannelA)
                {
                    _reconnectErrorReportedA = true;
                }
                else
                {
                    _reconnectErrorReportedB = true;
                }
            }
        }

        ErrorOccurred?.Invoke(this, e);
    }

    private void HandleChannelDeviceRemoved(byte channelId, SessionErrorEventArgs error)
    {
        PortDescriptor? removedPort = null;
        CancellationTokenSource? abortCts = null;
        Channel<IReadOnlyList<PortDescriptor>?>? abortChannel = null;
        bool autoReconnect;
        var ambiguousAbort = false;

        lock (_stateLock)
        {
            if (!_monitoring || _reconnectAborted)
            {
                return;
            }

            autoReconnect = _autoReconnectEnabled;

            if (channelId == BusChannelIds.ChannelA)
            {
                if (_pendingA)
                {
                    return;
                }

                if (autoReconnect)
                {
                    _pendingA = true;
                    _reconnectErrorReportedA = false;
                }
                else
                {
                    _monitoring = false;
                }

                removedPort = _sessionA.CurrentPort ?? _currentPortA;
            }
            else
            {
                if (_pendingB)
                {
                    return;
                }

                if (autoReconnect)
                {
                    _pendingB = true;
                    _reconnectErrorReportedB = false;
                }
                else
                {
                    _monitoring = false;
                }

                removedPort = _sessionB.CurrentPort ?? _currentPortB;
            }

            if (autoReconnect && IsAmbiguousDualUnplugLocked())
            {
                // Claim the abort atomically before emitting errors, while deferring the
                // _state -> Disconnected transition until after ErrorOccurred has fired so
                // observers waiting on State == Disconnected always see the abort error first.
                ambiguousAbort = true;
                _reconnectAborted = true;
                _monitoring = false;
                abortCts = _monitoringCts;
                abortChannel = _reconnectChannel;
            }
        }

        if (removedPort is not null)
        {
            EmitMarker(channelId, $"marker:device_removed:{removedPort.PortName}");
        }

        ErrorOccurred?.Invoke(this, error);

        if (ambiguousAbort)
        {
            // Signal the reconnect consumer to exit without disposing abortCts here;
            // StopCoreLockedAsync / DisposeAsync awaits _reconnectTask before disposing it.
            abortChannel?.Writer.TryComplete();
            CancelQuietly(abortCts);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(SerialErrorKind.Unknown, AmbiguousReconnectErrorKey));
        }

        BusMonitorStateChangedEventArgs? args;
        lock (_stateLock)
        {
            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            if (ambiguousAbort)
            {
                if (_reconnectAborted)
                {
                    _pendingA = false;
                    _pendingB = false;
                    _stateA = SessionState.Disconnected;
                    _stateB = SessionState.Disconnected;
                }
            }
            else if (autoReconnect)
            {
                if (channelId == BusChannelIds.ChannelA && _pendingA)
                {
                    _stateA = SessionState.Reconnecting;
                }
                else if (channelId == BusChannelIds.ChannelB && _pendingB)
                {
                    _stateB = SessionState.Reconnecting;
                }
            }
            else if (!_disposed && !_monitoring)
            {
                if (channelId == BusChannelIds.ChannelA)
                {
                    _stateA = SessionState.Disconnected;
                }
                else
                {
                    _stateB = SessionState.Disconnected;
                }

                // Tracked so StopCoreLockedAsync can await it before any restart reopens a slot.
                _deviceRemovalTeardownTask = Task.Run(
                    () => DisconnectSurvivingSlotAsync(channelId),
                    CancellationToken.None);
            }

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (args is not null)
        {
            DrainStateEvents();
        }

        if (autoReconnect && !ambiguousAbort)
        {
            _discovery.StartWatching();

            // The device may already have re-enumerated before this slot was marked pending.
            Channel<IReadOnlyList<PortDescriptor>?>? reconcileChannel;
            lock (_stateLock)
            {
                reconcileChannel = _monitoring && !_reconnectAborted ? _reconnectChannel : null;
            }

            RequestReconcile(reconcileChannel);
        }
    }

    private void OnSessionAPinChanged(object? sender, PinSignals pins) => RaisePinsChanged();

    private void OnSessionBPinChanged(object? sender, PinSignals pins) => RaisePinsChanged();

    private void RaisePinsChanged() => PinsChanged?.Invoke(this, EventArgs.Empty);

    private void EmitMarker(byte channelId, string markerText)
    {
        var payload = Encoding.UTF8.GetBytes(markerText);
        var marker = new DataFrame(0, DateTimeOffset.Now, FrameDirection.Marker, payload, channelId);
        EmitMergedFrame(channelId, in marker);
    }

    private void EmitMergedFrame(byte channelId, in DataFrame source)
    {
        if (source.Direction == FrameDirection.Tx)
        {
            return;
        }

        bool shouldDrain;
        lock (_mergeLock)
        {
            var sequenceId = ++_mergedSequenceId;

            // Timestamp is preserved verbatim: OS scheduling jitter must never be rewritten.
            // Origin is copied so an MCP agent note keeps its provenance through the merge.
            var merged = new DataFrame(
                sequenceId,
                source.Timestamp,
                source.Direction,
                source.Payload,
                channelId,
                source.Origin);

            _frames.Append(in merged);

            if (!_isDeliveringTapFrames && Volatile.Read(ref _taps).Length == 0)
            {
                return;
            }

            _tapDeliveryQueue.Enqueue(merged);
            if (_isDeliveringTapFrames)
            {
                shouldDrain = false;
            }
            else
            {
                _isDeliveringTapFrames = true;
                shouldDrain = true;
            }
        }

        if (!shouldDrain)
        {
            return;
        }

        var drainedToEmpty = false;
        try
        {
            while (true)
            {
                DataFrame next;
                ISessionTap[] taps;
                lock (_mergeLock)
                {
                    if (!_tapDeliveryQueue.TryDequeue(out next))
                    {
                        _isDeliveringTapFrames = false;
                        drainedToEmpty = true;
                        break;
                    }

                    taps = Volatile.Read(ref _taps);
                }

                for (var i = 0; i < taps.Length; i++)
                {
                    var tap = taps[i];
                    try
                    {
                        if (!tap.IsEnabled)
                        {
                            continue;
                        }

                        tap.OnFrame(in next);
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            ErrorOccurred?.Invoke(
                                this,
                                new SessionErrorEventArgs(
                                    SerialErrorKind.Unknown,
                                    $"Tap '{tap.Id}' failed: {ex.Message}"));
                        }
                        catch (Exception handlerEx)
                        {
                            System.Diagnostics.Trace.TraceError(
                                $"[ChingSerials.Core.Session] ErrorOccurred handler threw for tap '{tap.Id}': {handlerEx.Message}");
                        }
                    }
                }
            }
        }
        finally
        {
            if (!drainedToEmpty)
            {
                lock (_mergeLock)
                {
                    _isDeliveringTapFrames = false;
                }
            }
        }
    }

    private sealed class ChannelForwarderTap(BusMonitorSession owner, byte channelId) : ISessionTap
    {
        public string Id => $"bus-channel-forwarder-{channelId}";

        public bool IsEnabled { get; set; } = true;

        public void OnFrame(in DataFrame frame) => owner.EmitMergedFrame(channelId, in frame);
    }

    private sealed class ChannelByteForwarderTap(BusMonitorSession owner, byte channelId) : ISessionByteTap
    {
        public string Id => $"bus-channel-byte-forwarder-{channelId}";

        public bool IsEnabled => Volatile.Read(ref owner._byteTaps).Length > 0;

        public void OnBytes(in RawByteChunk chunk) => owner.DeliverByteTaps(channelId, in chunk);
    }

    private void DeliverByteTaps(byte channelId, in RawByteChunk rawChunk)
    {
        var taps = Volatile.Read(ref _byteTaps);
        if (taps.Length == 0)
        {
            return;
        }

        var tagged = rawChunk with { ChannelId = channelId };
        foreach (var tap in taps)
        {
            if (!tap.IsEnabled)
            {
                continue;
            }

            try
            {
                tap.OnBytes(in tagged);
            }
            catch (Exception ex)
            {
                try
                {
                    ErrorOccurred?.Invoke(
                        this,
                        new SessionErrorEventArgs(
                            SerialErrorKind.Unknown,
                            $"Byte tap '{tap.Id}' failed: {ex.Message}"));
                }
                catch (Exception handlerEx)
                {
                    Trace.TraceError(
                        $"[ChingSerials.Core.Session] ErrorOccurred handler threw for byte tap '{tap.Id}': {handlerEx.Message}");
                }
            }
        }
    }

    private async Task DisconnectSurvivingSlotAsync(byte removedChannelId)
    {
        // Auto-reconnect is disabled, so a single unplug ends the whole monitoring session:
        // release the surviving channel instead of leaving a half-open listener behind.
        var survivor = removedChannelId == BusChannelIds.ChannelA ? _sessionB : _sessionA;
        await DisconnectQuietlyAsync(survivor);
    }

    private static async Task DisconnectQuietlyAsync(PortSession session)
    {
        try
        {
            await session.DisconnectAsync(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // Expected during concurrent teardown.
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.Core] Bus monitor channel disconnect failed: {ex}");
        }
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed by a completed teardown.
        }
    }
}
