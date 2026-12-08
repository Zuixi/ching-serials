using System.Diagnostics;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Storage;

namespace ChingSerials.App.Shell;

public sealed partial class SessionWorkspace
{
    private const int LineEndingPersistDebounceMs = 300;

    private LineEndingKind _sendLineEnding;
    private bool _isSendLineEndingPinned;
    private bool _pendingDefaultLineEndingSync;
    private CancellationTokenSource? _profilePersistCts;

    public LineEndingKind SendLineEnding
    {
        get
        {
            lock (_stateLock)
            {
                return _sendLineEnding;
            }
        }
    }

    public event EventHandler<LineEndingKind>? SendLineEndingChanged;

    public void SetUserSendLineEnding(LineEndingKind lineEnding, bool persistImmediately = false)
    {
        var changed = false;
        var becamePinned = false;
        PortDescriptor? targetPort;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            becamePinned = !_isSendLineEndingPinned;
            _isSendLineEndingPinned = true;
            _pendingDefaultLineEndingSync = false;
            if (_sendLineEnding != lineEnding)
            {
                _sendLineEnding = lineEnding;
                changed = true;
            }

            targetPort = Session.State == SessionState.Disconnected
                ? _selectedPort ?? Session.CurrentPort
                : Session.CurrentPort ?? _selectedPort;
        }

        if (changed)
        {
            SendLineEndingChanged?.Invoke(this, lineEnding);
        }

        if ((changed || becamePinned) && targetPort is not null)
        {
            ScheduleSendLineEndingPersist(targetPort, lineEnding, persistImmediately ? 0 : LineEndingPersistDebounceMs);
        }
    }

    public void ApplyProfileSendLineEnding(LineEndingKind? profileLineEnding)
    {
        LineEndingKind effective;
        var changed = false;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _isSendLineEndingPinned = profileLineEnding.HasValue;
            _pendingDefaultLineEndingSync = false;
            effective = profileLineEnding ?? _settingsStore.Current.DefaultSendLineEnding;
            if (_sendLineEnding != effective)
            {
                _sendLineEnding = effective;
                changed = true;
            }
        }

        if (changed)
        {
            SendLineEndingChanged?.Invoke(this, effective);
        }
    }

    private LineEndingKind? GetPersistedSendLineEndingSnapshot()
    {
        lock (_stateLock)
        {
            return _isSendLineEndingPinned ? _sendLineEnding : null;
        }
    }

    private LineEndingKind? HandleDefaultSendLineEndingChangedLocked(AppSettings previous, AppSettings current)
    {
        if (current.DefaultSendLineEnding == previous.DefaultSendLineEnding || _isSendLineEndingPinned)
        {
            return null;
        }

        if (Session.State == SessionState.Disconnected)
        {
            _pendingDefaultLineEndingSync = false;
            if (_sendLineEnding != current.DefaultSendLineEnding)
            {
                _sendLineEnding = current.DefaultSendLineEnding;
                return current.DefaultSendLineEnding;
            }

            return null;
        }

        // Apply the new global default cleanly as soon as this unpinned session disconnects.
        _pendingDefaultLineEndingSync = true;
        return null;
    }

    private void ApplyPendingDefaultSendLineEndingOnDisconnect()
    {
        LineEndingKind? updated = null;
        lock (_stateLock)
        {
            if (_disposed || !_pendingDefaultLineEndingSync || _isSendLineEndingPinned)
            {
                _pendingDefaultLineEndingSync = false;
                return;
            }

            _pendingDefaultLineEndingSync = false;
            var target = _settingsStore.Current.DefaultSendLineEnding;
            if (_sendLineEnding != target)
            {
                _sendLineEnding = target;
                updated = target;
            }
        }

        if (updated is { } lineEnding)
        {
            SendLineEndingChanged?.Invoke(this, lineEnding);
        }
    }

    private void ScheduleSendLineEndingPersist(PortDescriptor targetPort, LineEndingKind lineEnding, int debounceMs)
    {
        if (string.IsNullOrWhiteSpace(targetPort.Identity.Fingerprint)
            || targetPort.Identity.Fingerprint.Equals(SwitchableSerialTransportFactory.DemoFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CancellationTokenSource next;
        CancellationTokenSource? previous;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            previous = _profilePersistCts;
            next = new CancellationTokenSource();
            _profilePersistCts = next;
        }

        CancelProfilePersistSafely(previous);
        PersistSendLineEndingSnapshotAsync(next, targetPort, lineEnding, debounceMs).Forget();
    }

    private void CancelPendingProfilePersist()
    {
        CancellationTokenSource? previous;
        lock (_stateLock)
        {
            previous = _profilePersistCts;
            _profilePersistCts = null;
        }

        CancelProfilePersistSafely(previous);
    }

    private async Task PersistSendLineEndingSnapshotAsync(
        CancellationTokenSource cts,
        PortDescriptor targetPort,
        LineEndingKind lineEnding,
        int debounceMs)
    {
        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, cts.Token);
            }
            else
            {
                // Yield off the UI thread before hitting DeviceProfileStore file I/O.
                await Task.Yield();
            }

            if (cts.IsCancellationRequested)
            {
                return;
            }

            // Merge only SendLineEnding into an existing profile for the captured port so a rapid
            // port-picker switch within the debounce window never cross-contaminates another device.
            var existing = _profileStore.FindByFingerprint(targetPort.Identity.Fingerprint);
            DeviceProfile updated;
            if (existing is not null)
            {
                updated = existing with
                {
                    LastPortName = targetPort.PortName,
                    LastFriendlyName = targetPort.FriendlyName,
                    SendLineEnding = lineEnding,
                    LastUsedUtc = DateTimeOffset.UtcNow,
                };
            }
            else
            {
                var display = DisplayOptions;
                updated = new DeviceProfile(
                    DeviceFingerprint: targetPort.Identity.Fingerprint,
                    LastPortName: targetPort.PortName,
                    LastFriendlyName: targetPort.FriendlyName,
                    SerialConfig: Session.State == SessionState.Connected ? Session.CurrentConfig : PendingConfig,
                    ViewMode: display.ViewMode,
                    Encoding: display.Encoding,
                    Framing: Session.FramingOptions,
                    LastUsedUtc: DateTimeOffset.UtcNow,
                    SendLineEnding: lineEnding);
            }

            await _profileStore.SaveProfileAsync(updated, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer change or disposal.
        }
        catch (ObjectDisposedException)
        {
            // Concurrent disposal.
        }
        catch (StorageException ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed persisting device send line ending: {ex.Message}");
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_profilePersistCts, cts))
                {
                    _profilePersistCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private static void CancelProfilePersistSafely(CancellationTokenSource? cts)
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
            // Already disposed by the task's finally block.
        }
    }
}
