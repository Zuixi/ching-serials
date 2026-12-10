using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ChingSerials.Core.Discovery.Native;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;

namespace ChingSerials.Core.Discovery;

public sealed class Win32PortDiscoveryService : IPortDiscoveryService
{
    public const int DefaultDebounceMs = 150;

    private readonly Lock _syncLock = new();
    private readonly Func<IReadOnlyList<PortDescriptor>> _enumerator;
    private readonly int _debounceMs;

    private CM_Unregister_NotificationSafeHandle? _notificationHandle;
    private PCM_NOTIFY_CALLBACK? _callbackDelegate;
    private Timer? _debounceTimer;
    private IReadOnlyList<PortDescriptor> _lastSnapshot = [];
    private bool _hasSnapshot;
    private bool _isWatching;
    private volatile bool _disposed;

    public Win32PortDiscoveryService()
        : this(CfgMgr32PortEnumerator.EnumeratePorts, DefaultDebounceMs)
    {
    }

    internal Win32PortDiscoveryService(
        Func<IReadOnlyList<PortDescriptor>> enumerator,
        int debounceMs = DefaultDebounceMs)
    {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _debounceMs = Math.Max(0, debounceMs);
    }

    public event EventHandler<PortsChangedEventArgs>? PortsChanged;

    public IReadOnlyList<PortDescriptor> GetPorts()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var current = _enumerator();
        lock (_syncLock)
        {
            _lastSnapshot = current;
            _hasSnapshot = true;
        }

        return current;
    }

    public unsafe void StartWatching()
    {
        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isWatching)
            {
                return;
            }

            // Reuse the most recent snapshot if GetPorts() already enumerated on startup,
            // avoiding a redundant synchronous CfgMgr32 pass.
            if (!_hasSnapshot)
            {
                _lastSnapshot = _enumerator();
                _hasSnapshot = true;
            }
            _debounceTimer = new Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _callbackDelegate = OnDeviceNotification;

            var filter = new CM_NOTIFY_FILTER
            {
                cbSize = (uint)sizeof(CM_NOTIFY_FILTER),
                FilterType = CM_NOTIFY_FILTER_TYPE.CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
            };
            filter.u.DeviceInterface.ClassGuid = PInvoke.GUID_DEVINTERFACE_COMPORT;

            var cr = PInvoke.CM_Register_Notification(
                in filter,
                null,
                _callbackDelegate,
                out var safeHandle);

            if (cr != CONFIGRET.CR_SUCCESS)
            {
                safeHandle?.Dispose();
                _debounceTimer.Dispose();
                _debounceTimer = null;
                _callbackDelegate = null;
                throw new InvalidOperationException($"CM_Register_Notification failed with CONFIGRET {cr}.");
            }

            _notificationHandle = safeHandle;
            _isWatching = true;
        }
    }

    public void StopWatching()
    {
        CM_Unregister_NotificationSafeHandle? handleToDispose;
        PCM_NOTIFY_CALLBACK? callbackToKeepAlive;
        Timer? timerToDispose;

        lock (_syncLock)
        {
            if (!_isWatching)
            {
                return;
            }

            _isWatching = false;
            handleToDispose = _notificationHandle;
            _notificationHandle = null;
            callbackToKeepAlive = _callbackDelegate;
            timerToDispose = _debounceTimer;
            _debounceTimer = null;
        }

        // Unregister notification handle before releasing delegate/timer to avoid in-flight callback races.
        // Keep the old delegate rooted even if a concurrent StartWatching() overwrites _callbackDelegate.
        handleToDispose?.Dispose();
        GC.KeepAlive(callbackToKeepAlive);
        timerToDispose?.Dispose();

        lock (_syncLock)
        {
            if (!_isWatching && ReferenceEquals(_callbackDelegate, callbackToKeepAlive))
            {
                _callbackDelegate = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        StopWatching();
    }

    internal static PortsChangedEventArgs? ComputeDiff(
        IReadOnlyList<PortDescriptor> previous,
        IReadOnlyList<PortDescriptor> current)
    {
        static string KeyOf(PortDescriptor port) => $"{port.PortName}|{port.Identity.Fingerprint}";

        var prevByKey = new Dictionary<string, PortDescriptor>(previous.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var port in previous)
        {
            prevByKey[KeyOf(port)] = port;
        }

        var currByKey = new Dictionary<string, PortDescriptor>(current.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var port in current)
        {
            currByKey[KeyOf(port)] = port;
        }

        var added = new List<PortDescriptor>();
        foreach (var port in current)
        {
            if (!prevByKey.ContainsKey(KeyOf(port)))
            {
                added.Add(port);
            }
        }

        var removed = new List<PortDescriptor>();
        foreach (var port in previous)
        {
            if (!currByKey.ContainsKey(KeyOf(port)))
            {
                removed.Add(port);
            }
        }

        if (added.Count == 0 && removed.Count == 0)
        {
            return null;
        }

        return new PortsChangedEventArgs
        {
            CurrentPorts = current,
            Added = added,
            Removed = removed,
        };
    }

    private unsafe uint OnDeviceNotification(
        HCMNOTIFICATION hNotify,
        void* context,
        CM_NOTIFY_ACTION action,
        CM_NOTIFY_EVENT_DATA* eventData,
        uint eventDataSize)
    {
        if (action is CM_NOTIFY_ACTION.CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL
            or CM_NOTIFY_ACTION.CM_NOTIFY_ACTION_DEVICEREMOVECOMPLETE)
        {
            ScheduleDebouncedRefresh();
        }

        return 0;
    }

    internal void ScheduleDebouncedRefresh()
    {
        lock (_syncLock)
        {
            if (!_isWatching || _disposed || _debounceTimer is null)
            {
                return;
            }

            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceTimerElapsed(object? state)
    {
        if (_disposed)
        {
            return;
        }

        IReadOnlyList<PortDescriptor> current;
        try
        {
            current = _enumerator();
        }
        catch (Exception ex) when (ex is COMException or SEHException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[ChingSerials.Core] Port enumeration failed during hot-plug refresh: {ex.Message}");
            return;
        }

        PortsChangedEventArgs? diff;
        lock (_syncLock)
        {
            if (!_isWatching || _disposed)
            {
                return;
            }

            diff = ComputeDiff(_lastSnapshot, current);
            _lastSnapshot = current;
        }

        if (diff is not null)
        {
            PortsChanged?.Invoke(this, diff);
        }
    }
}
