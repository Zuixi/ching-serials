using System.Text;

namespace ChingSerials.Core.Waveform;

public sealed partial class WaveformTap
{
    private async Task RunWorkerAsync(CancellationToken ct)
    {
        try
        {
            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out var item))
                {
                    if (item.DrainSignal is not null)
                    {
                        item.DrainSignal.TrySetResult();
                        continue;
                    }

                    ProcessQueuedFrame(in item);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected on DisposeAsync.
        }
    }

    private void ProcessQueuedFrame(in WaveformQueuedFrame item)
    {
        WaveformParserOptions activeOptions;
        int currentConfigEpoch;
        int currentClearEpoch;
        long epochBaseIngressSeq;

        lock (_stateLock)
        {
            activeOptions = _options;
            currentConfigEpoch = _configEpoch;
            currentClearEpoch = _clearEpoch;
            epochBaseIngressSeq = _epochBaseIngressSeq;
        }

        if (item.ConfigEpoch != currentConfigEpoch || item.ClearEpoch != currentClearEpoch)
        {
            // Drop stale frames queued prior to Configure() or Clear().
            return;
        }

        if (_workerConfigEpoch != currentConfigEpoch)
        {
            _workerConfigEpoch = currentConfigEpoch;
            _workerDiscontinuityEpoch = item.DiscontinuityEpoch;
            _activeParser = _parsers[activeOptions.Protocol];
            _activeParser.Reset();
            _lastParserRejectedSnapshot = _activeParser.RejectedNonFiniteCount;
            _lastParserResyncSnapshot = _activeParser.ResyncCount;
            _lastConsumedIngressSeq = epochBaseIngressSeq;
        }

        if (_workerClearEpoch != currentClearEpoch)
        {
            _workerClearEpoch = currentClearEpoch;
            _workerDiscontinuityEpoch = item.DiscontinuityEpoch;
            _activeParser.Reset();
            _lastParserRejectedSnapshot = _activeParser.RejectedNonFiniteCount;
            _lastParserResyncSnapshot = _activeParser.ResyncCount;
            _captureStartTimestamp = null;
            _prevFrameTimestampSeconds = 0.0;
            _lastSampleTimestampSeconds = 0.0;
            _hasPreviousFrameTimestamp = false;
            _lastConsumedIngressSeq = epochBaseIngressSeq;
        }

        var immediateStatusDirty = false;
        var routineStatusDirty = false;
        var discontinuityTriggered = false;

        if (item.DiscontinuityEpoch != _workerDiscontinuityEpoch)
        {
            _workerDiscontinuityEpoch = item.DiscontinuityEpoch;
            _activeParser.OnStreamDiscontinuity();
            discontinuityTriggered = true;
        }

        if (item.TapIngressSeq > _lastConsumedIngressSeq + 1)
        {
            var dropped = item.TapIngressSeq - _lastConsumedIngressSeq - 1;
            lock (_stateLock)
            {
                if (_configEpoch == item.ConfigEpoch && _clearEpoch == item.ClearEpoch)
                {
                    Interlocked.Add(ref _droppedFramesCount, dropped);
                }
            }

            if (!discontinuityTriggered)
            {
                _activeParser.OnStreamDiscontinuity();
            }

            immediateStatusDirty = true;
        }

        _lastConsumedIngressSeq = item.TapIngressSeq;

        if (item.Frame.Direction == FrameDirection.Marker)
        {
            HandleMarkerFrame(item.Frame);
            if (SyncParserCounters(item.ConfigEpoch, item.ClearEpoch))
            {
                immediateStatusDirty = true;
            }

            if (immediateStatusDirty)
            {
                RaiseStatusChanged();
            }

            return;
        }

        var captureStart = _captureStartTimestamp ??= item.Frame.Timestamp;
        var rawElapsed = (item.Frame.Timestamp - captureStart).TotalSeconds;
        var frameSeconds = rawElapsed >= _lastSampleTimestampSeconds ? rawElapsed : _lastSampleTimestampSeconds;

        _pendingValuesScratch.Clear();
        _pendingRowRangesScratch.Clear();
        _activeParser.Feed(
            item.Frame.Payload.Span,
            frameSeconds,
            activeOptions,
            (values, _) =>
            {
                if (values.IsEmpty)
                {
                    return;
                }

                var offset = _pendingValuesScratch.Count;
                for (var i = 0; i < values.Length; i++)
                {
                    _pendingValuesScratch.Add(values[i]);
                }

                _pendingRowRangesScratch.Add(new PendingRowRange(offset, values.Length));
            });

        if (SyncParserCounters(item.ConfigEpoch, item.ClearEpoch))
        {
            immediateStatusDirty = true;
        }

        if (_pendingRowRangesScratch.Count > 0)
        {
            var committed = CommitParsedRows(
                item.ConfigEpoch,
                item.ClearEpoch,
                frameSeconds,
                out var channelsAdded);

            if (committed)
            {
                routineStatusDirty = true;
                if (channelsAdded)
                {
                    immediateStatusDirty = true;
                    ChannelsChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        if (immediateStatusDirty)
        {
            RaiseStatusChanged();
        }
        else if (routineStatusDirty)
        {
            RaiseRoutineStatusChangedThrottled();
        }
    }

    private void HandleMarkerFrame(DataFrame frame)
    {
        if (frame.Payload.IsEmpty)
        {
            return;
        }

        var markerText = Encoding.UTF8.GetString(frame.Payload.Span);
        if (markerText.StartsWith("marker:data_loss", StringComparison.OrdinalIgnoreCase))
        {
            _activeParser.OnStreamDiscontinuity();
        }
        else if (markerText.StartsWith("marker:device_removed", StringComparison.OrdinalIgnoreCase)
            || markerText.Equals("marker:disconnected", StringComparison.OrdinalIgnoreCase))
        {
            _activeParser.Reset();
        }

        // marker:connected:* and marker:reconnected:* intentionally do NOT reset or discard bytes
        // so the first valid frame after a clean open/reconnect is never swallowed.
    }

    private bool SyncParserCounters(int itemConfigEpoch, int itemClearEpoch)
    {
        var currentRejected = _activeParser.RejectedNonFiniteCount;
        var currentResync = _activeParser.ResyncCount;
        var parserError = _activeParser.LastError;

        var rejectedDelta = currentRejected > _lastParserRejectedSnapshot
            ? currentRejected - _lastParserRejectedSnapshot
            : 0;
        var resyncDelta = currentResync > _lastParserResyncSnapshot
            ? currentResync - _lastParserResyncSnapshot
            : 0;

        lock (_stateLock)
        {
            if (_configEpoch != itemConfigEpoch || _clearEpoch != itemClearEpoch)
            {
                // Stale epoch after concurrent Configure() or Clear(): do not clobber new error or zeroed counters.
                return false;
            }

            var changed = false;
            if (rejectedDelta > 0)
            {
                Interlocked.Add(ref _rejectedNonFiniteCount, rejectedDelta);
                _lastParserRejectedSnapshot = currentRejected;
                changed = true;
            }

            if (resyncDelta > 0)
            {
                Interlocked.Add(ref _resyncCount, resyncDelta);
                _lastParserResyncSnapshot = currentResync;
                changed = true;
            }

            if (!string.Equals(_lastParserError, parserError, StringComparison.Ordinal))
            {
                _lastParserError = parserError;
                changed = true;
            }

            return changed;
        }
    }

    private bool CommitParsedRows(
        int itemConfigEpoch,
        int itemClearEpoch,
        double frameSeconds,
        out bool channelsAdded)
    {
        channelsAdded = false;
        var rowCount = _pendingRowRangesScratch.Count;

        lock (_channelsLock)
        {
            // Clear() increments _clearEpoch while holding _channelsLock; checking here makes
            // row insertion vs Clear() atomic so stale pre-Clear timestamps can never leak after Clear().
            if (Volatile.Read(ref _clearEpoch) != itemClearEpoch
                || Volatile.Read(ref _configEpoch) != itemConfigEpoch)
            {
                return false;
            }

            var baseTs = _hasPreviousFrameTimestamp ? _prevFrameTimestampSeconds : frameSeconds;
            var effectiveBase = Math.Max(baseTs, frameSeconds - MaxInterpolationSpanSeconds);
            var delta = frameSeconds - effectiveBase;
            var useLinearInterp = rowCount > 1 && _hasPreviousFrameTimestamp && delta > 0.0;

            for (var r = 0; r < rowCount; r++)
            {
                double rowTs;
                if (rowCount == 1)
                {
                    rowTs = Math.Max(frameSeconds, _lastSampleTimestampSeconds);
                }
                else if (useLinearInterp)
                {
                    rowTs = effectiveBase + (delta * (r + 1) / rowCount);
                    if (rowTs < _lastSampleTimestampSeconds)
                    {
                        rowTs = _lastSampleTimestampSeconds;
                    }
                }
                else
                {
                    // First burst or same-timestamp batch: apply tiny monotonic micro-step so SignalXY does not stack vertically.
                    rowTs = r == 0 && !_hasPreviousFrameTimestamp
                        ? Math.Max(frameSeconds, _lastSampleTimestampSeconds)
                        : Math.Max(frameSeconds, _lastSampleTimestampSeconds) + SameTimestampMicroStepSeconds;
                }

                _lastSampleTimestampSeconds = rowTs;

                var rowSeq = Interlocked.Increment(ref _sampleRowSeq);
                var range = _pendingRowRangesScratch[r];
                var end = range.Offset + range.Count;

                for (var i = range.Offset; i < end; i++)
                {
                    var entry = _pendingValuesScratch[i];
                    var buffer = GetOrCreateChannelLocked(entry.ChannelKey, out var created);
                    if (created)
                    {
                        channelsAdded = true;
                    }

                    buffer?.Append(rowSeq, rowTs, entry.Value);
                }

                Interlocked.Increment(ref _totalRowsParsed);
            }

            _prevFrameTimestampSeconds = _lastSampleTimestampSeconds;
            _hasPreviousFrameTimestamp = true;
            return true;
        }
    }

    private WaveformChannelBuffer? GetOrCreateChannelLocked(string key, out bool created)
    {
        created = false;
        if (_channelByKey.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (_channels.Count >= IWaveformEngine.MaxChannels)
        {
            return null;
        }

        var buffer = new WaveformChannelBuffer(_channels.Count, key, _capacityPerChannel);
        _channels.Add(buffer);
        _channelByKey[key] = buffer;
        created = true;
        return buffer;
    }
}
