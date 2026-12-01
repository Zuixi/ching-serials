using System.Text;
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

        if (_stateA is SessionState.Connecting or SessionState.Connected
            || _stateB is SessionState.Connecting or SessionState.Connected)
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
        return oldState == _state && oldA == _stateA && oldB == _stateB
            ? null
            : new BusMonitorStateChangedEventArgs(oldState, _state, _stateA, _stateB);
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
                if (!_pendingA)
                {
                    _stateA = e.NewState;
                }
            }
            else
            {
                _currentPortB = e.Port ?? _currentPortB;
                if (!_pendingB)
                {
                    _stateB = e.NewState;
                }
            }

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (args is not null)
        {
            StateChanged?.Invoke(this, args);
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
            HandleChannelDeviceRemoved(channelId);
            return;
        }

        ErrorOccurred?.Invoke(this, e);
    }

    private void HandleChannelDeviceRemoved(byte channelId)
    {
        PortDescriptor? removedPort = null;
        BusMonitorStateChangedEventArgs? args = null;

        lock (_stateLock)
        {
            if (!_monitoring || _reconnectAborted)
            {
                return;
            }

            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            if (channelId == BusChannelIds.ChannelA)
            {
                if (_pendingA)
                {
                    return;
                }

                _pendingA = true;
                _stateA = SessionState.Reconnecting;
                removedPort = _sessionA.CurrentPort ?? _currentPortA;
            }
            else
            {
                if (_pendingB)
                {
                    return;
                }

                _pendingB = true;
                _stateB = SessionState.Reconnecting;
                removedPort = _sessionB.CurrentPort ?? _currentPortB;
            }

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (removedPort is not null)
        {
            EmitMarker(channelId, $"marker:device_removed:{removedPort.PortName}");
        }

        if (args is not null)
        {
            StateChanged?.Invoke(this, args);
        }

        CheckAmbiguousDualUnplug();
        EnsureReconnectWatcher();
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
            var merged = new DataFrame(
                sequenceId,
                source.Timestamp,
                source.Direction,
                source.Payload,
                channelId);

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
                    if (!tap.IsEnabled)
                    {
                        continue;
                    }

                    try
                    {
                        tap.OnFrame(in next);
                    }
                    catch (Exception ex)
                    {
                        ErrorOccurred?.Invoke(
                            this,
                            new SessionErrorEventArgs(
                                SerialErrorKind.Unknown,
                                $"Tap '{tap.Id}' failed: {ex.Message}"));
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
}
