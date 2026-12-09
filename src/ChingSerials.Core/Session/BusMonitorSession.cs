using System.Text;
using System.Threading.Channels;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Session;

/// <summary>
/// Coordinates two strictly read-only <see cref="PortSession"/> instances (Channel A and Channel B)
/// and merges their RX and Marker frames in host arrival order into a single authoritative frame
/// store with monotonic sequence ids and untouched read-completion timestamps.
/// </summary>
public sealed partial class BusMonitorSession : IBusMonitorSession
{
    private const string DefaultAliasA = "CH-A";
    private const string DefaultAliasB = "CH-B";

    /// <summary>Bounded backoff between re-open attempts of a returning slot whose open failed.</summary>
    internal static readonly TimeSpan[] DefaultReconnectRetryDelays =
    [
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(600),
        TimeSpan.FromMilliseconds(1200),
        TimeSpan.FromMilliseconds(2000),
    ];

    private readonly IPortDiscoveryService _discovery;
    private readonly PortSession _sessionA;
    private readonly PortSession _sessionB;
    private readonly RawFrameStore _frames = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly Lock _mergeLock = new();
    private readonly Queue<DataFrame> _tapDeliveryQueue = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private ISessionTap[] _taps = [];
    private ISessionByteTap[] _byteTaps = [];
    private bool _isDeliveringTapFrames;
    private long _mergedSequenceId;

    private BusMonitorState _state = BusMonitorState.Disconnected;
    private SessionState _stateA = SessionState.Disconnected;
    private SessionState _stateB = SessionState.Disconnected;
    private bool _pendingA;
    private bool _pendingB;
    private bool _monitoring;
    private bool _isStarting;
    private bool _reconnectAborted;
    private bool _disposed;
    private bool _autoReconnectEnabled = true;
    private bool _reconnectErrorReportedA;
    private bool _reconnectErrorReportedB;
    private readonly Queue<BusMonitorStateChangedEventArgs> _stateEventQueue = new();
    private bool _isDrainingStateEvents;

    private PortDescriptor? _currentPortA;
    private PortDescriptor? _currentPortB;
    private PortDescriptor? _targetPortA;
    private PortDescriptor? _targetPortB;
    private SerialConfig _configA = new();
    private SerialConfig _configB = new();
    private string _aliasA = DefaultAliasA;
    private string _aliasB = DefaultAliasB;
    private FramingOptions _framingOptions = new();
    private ReceiveViewMode _activeViewMode = ReceiveViewMode.Text;
    private Func<byte, PortDescriptor, bool>? _reconnectPortClaimer;
    private Action<byte, string>? _reconnectPortReleaser;
    private CancellationTokenSource? _monitoringCts;
    private Channel<IReadOnlyList<PortDescriptor>?>? _reconnectChannel;
    private Task? _reconnectTask;
    private Task? _deviceRemovalTeardownTask;

    public BusMonitorSession(
        ISerialTransportFactory transportFactory,
        IPortDiscoveryService discovery,
        IChecksumRegistry checksumRegistry)
    {
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(checksumRegistry);

        _discovery = discovery;

        var readOnlyFactory = new ReadOnlySerialTransportFactory(transportFactory);
        _sessionA = new PortSession(readOnlyFactory, discovery, checksumRegistry, NullFrameStore.Instance);
        _sessionB = new PortSession(readOnlyFactory, discovery, checksumRegistry, NullFrameStore.Instance);

        // Only BusMonitorSession performs slot-aware reconnects; inner sessions must never open
        // a returning port on their own (that would bypass ReconnectPortClaimer and slot identity).
        _sessionA.AutoReconnectEnabled = false;
        _sessionB.AutoReconnectEnabled = false;

        _sessionA.StateChanged += OnSessionAStateChanged;
        _sessionB.StateChanged += OnSessionBStateChanged;
        _sessionA.ErrorOccurred += OnSessionAErrorOccurred;
        _sessionB.ErrorOccurred += OnSessionBErrorOccurred;
        _sessionA.PinChanged += OnSessionAPinChanged;
        _sessionB.PinChanged += OnSessionBPinChanged;

        _sessionA.AttachTap(new ChannelForwarderTap(this, BusChannelIds.ChannelA));
        _sessionB.AttachTap(new ChannelForwarderTap(this, BusChannelIds.ChannelB));
        _sessionA.AttachByteTap(new ChannelByteForwarderTap(this, BusChannelIds.ChannelA));
        _sessionB.AttachByteTap(new ChannelByteForwarderTap(this, BusChannelIds.ChannelB));

        _discovery.PortsChanged += OnPortsChanged;
    }

    /// <summary>Test seam: shortens the retry backoff schedule (empty disables retries).</summary>
    internal TimeSpan[] ReconnectRetryDelays { get; set; } = DefaultReconnectRetryDelays;

    internal IPortSession InternalSessionA => _sessionA;

    internal IPortSession InternalSessionB => _sessionB;

    public BusMonitorState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public SessionState StateA
    {
        get
        {
            lock (_stateLock)
            {
                return _stateA;
            }
        }
    }

    public SessionState StateB
    {
        get
        {
            lock (_stateLock)
            {
                return _stateB;
            }
        }
    }

    public PortDescriptor? CurrentPortA
    {
        get
        {
            lock (_stateLock)
            {
                return _currentPortA;
            }
        }
    }

    public PortDescriptor? CurrentPortB
    {
        get
        {
            lock (_stateLock)
            {
                return _currentPortB;
            }
        }
    }

    public PinSignals CurrentPinsA => _sessionA.CurrentPins;

    public PinSignals CurrentPinsB => _sessionB.CurrentPins;

    public string AliasA
    {
        get
        {
            lock (_stateLock)
            {
                return _aliasA;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _aliasA = NormalizeAlias(value, DefaultAliasA);
            }
        }
    }

    public string AliasB
    {
        get
        {
            lock (_stateLock)
            {
                return _aliasB;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _aliasB = NormalizeAlias(value, DefaultAliasB);
            }
        }
    }

    public FramingOptions FramingOptions
    {
        get
        {
            lock (_stateLock)
            {
                return _framingOptions;
            }
        }
    }

    public IRawFrameStore Frames => _frames;

    public BusTrafficSnapshot Traffic
    {
        get
        {
            var channelA = _sessionA.Traffic;
            var channelB = _sessionB.Traffic;
            return new BusTrafficSnapshot(
                channelA,
                channelB,
                channelA.RxBytes + channelB.RxBytes,
                channelA.RxFrames + channelB.RxFrames,
                channelA.RxBytesPerSecond + channelB.RxBytesPerSecond);
        }
    }

    public bool AutoReconnectEnabled
    {
        get
        {
            lock (_stateLock)
            {
                return _autoReconnectEnabled;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _autoReconnectEnabled = value;
            }
        }
    }

    public Func<byte, PortDescriptor, bool>? ReconnectPortClaimer
    {
        get
        {
            lock (_stateLock)
            {
                return _reconnectPortClaimer;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _reconnectPortClaimer = value;
            }
        }
    }

    public Action<byte, string>? ReconnectPortReleaser
    {
        get
        {
            lock (_stateLock)
            {
                return _reconnectPortReleaser;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _reconnectPortReleaser = value;
            }
        }
    }

    public event EventHandler<BusMonitorStateChangedEventArgs>? StateChanged;

    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public event EventHandler? PinsChanged;

    public async Task StartAsync(BusMonitorConnectOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var portA = NormalizePort(options.PortA);
        var portB = NormalizePort(options.PortB);
        if (string.Equals(portA.PortName, portB.PortName, StringComparison.OrdinalIgnoreCase))
        {
            throw new SerialTransportException(
                SerialErrorKind.InvalidConfig,
                "Channel A and Channel B must use different ports.");
        }

        var configA = SanitizeConfig(options.ConfigA);
        var configB = SanitizeConfig(options.IndependentConfigB ?? options.ConfigA);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _lifecycleLock.WaitAsync(linkedCts.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await StopCoreLockedAsync();

            FramingOptions framing;
            ReceiveViewMode viewMode;
            BusMonitorStateChangedEventArgs? connectingArgs;
            lock (_stateLock)
            {
                var oldState = _state;
                var oldA = _stateA;
                var oldB = _stateB;

                _targetPortA = portA;
                _targetPortB = portB;
                _currentPortA = portA;
                _currentPortB = portB;
                _configA = configA;
                _configB = configB;
                _aliasA = NormalizeAlias(options.AliasA, DefaultAliasA);
                _aliasB = NormalizeAlias(options.AliasB, DefaultAliasB);
                if (options.Framing is not null)
                {
                    _framingOptions = options.Framing;
                }

                _pendingA = false;
                _pendingB = false;
                _reconnectAborted = false;
                _monitoring = false;
                _isStarting = true;
                _stateA = SessionState.Connecting;
                _stateB = SessionState.Disconnected;

                framing = _framingOptions;
                viewMode = _activeViewMode;
                connectingArgs = UpdateMonitorStateLocked(oldState, oldA, oldB);
            }

            if (connectingArgs is not null)
            {
                DrainStateEvents();
            }

            _sessionA.UpdateFraming(framing, viewMode);
            _sessionB.UpdateFraming(framing, viewMode);

            try
            {
                await _sessionA.ConnectAsync(portA, configA, linkedCts.Token);
                SetSlotConnecting(BusChannelIds.ChannelB);
                await _sessionB.ConnectAsync(portB, configB, linkedCts.Token);

                // A slot may have been unplugged while the other slot was still opening. Never
                // report Monitoring unless both inner pipelines truly reached Connected.
                if (_sessionA.State != SessionState.Connected || _sessionB.State != SessionState.Connected)
                {
                    throw new SerialTransportException(
                        SerialErrorKind.DeviceRemoved,
                        "A bus monitor channel disconnected while the session was starting.");
                }

                MarkMonitoringStarted();
            }
            catch
            {
                await RollBackFailedStartAsync();
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_disposed)
            {
                return;
            }

            await StopCoreLockedAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode)
    {
        ArgumentNullException.ThrowIfNull(options);

        lock (_stateLock)
        {
            _framingOptions = options;
            _activeViewMode = activeViewMode;
        }

        // Frames are cut inside the inner sessions, so both must adopt the new framing immediately.
        _sessionA.UpdateFraming(options, activeViewMode);
        _sessionB.UpdateFraming(options, activeViewMode);
    }

    public void ClearFrames() => _frames.Clear();

    public void ResetCounters()
    {
        _sessionA.ResetCounters();
        _sessionB.ResetCounters();
    }

    public void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown)
    {
        var payload = Encoding.UTF8.GetBytes(markerText ?? string.Empty);
        var marker = new DataFrame(
            0,
            DateTimeOffset.Now,
            FrameDirection.Marker,
            payload,
            BusChannelIds.Default,
            origin);
        EmitMergedFrame(BusChannelIds.Default, in marker);
    }

    public void AttachTap(ISessionTap tap)
    {
        ArgumentNullException.ThrowIfNull(tap);

        lock (_mergeLock)
        {
            var current = _taps;
            var updated = new List<ISessionTap>(current.Length + 1);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tap.Id, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            updated.Add(tap);
            Volatile.Write(ref _taps, [.. updated]);
        }
    }

    public void DetachTap(string tapId)
    {
        if (string.IsNullOrWhiteSpace(tapId))
        {
            return;
        }

        lock (_mergeLock)
        {
            var current = _taps;
            if (current.Length == 0)
            {
                return;
            }

            var updated = new List<ISessionTap>(current.Length);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tapId, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            Volatile.Write(ref _taps, [.. updated]);
        }
    }

    public void AttachByteTap(ISessionByteTap tap)
    {
        ArgumentNullException.ThrowIfNull(tap);

        lock (_stateLock)
        {
            var current = _byteTaps;
            var updated = new List<ISessionByteTap>(current.Length + 1);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tap.Id, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            updated.Add(tap);
            Volatile.Write(ref _byteTaps, [.. updated]);
        }
    }

    public void DetachByteTap(string tapId)
    {
        if (string.IsNullOrWhiteSpace(tapId))
        {
            return;
        }

        lock (_stateLock)
        {
            var current = _byteTaps;
            if (current.Length == 0)
            {
                return;
            }

            var updated = new List<ISessionByteTap>(current.Length);
            foreach (var existing in current)
            {
                if (!existing.Id.Equals(tapId, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(existing);
                }
            }

            Volatile.Write(ref _byteTaps, [.. updated]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _discovery.PortsChanged -= OnPortsChanged;
        CancelQuietly(_disposeCts);

        await _lifecycleLock.WaitAsync();
        try
        {
            await StopCoreLockedAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }

        _sessionA.StateChanged -= OnSessionAStateChanged;
        _sessionB.StateChanged -= OnSessionBStateChanged;
        _sessionA.ErrorOccurred -= OnSessionAErrorOccurred;
        _sessionB.ErrorOccurred -= OnSessionBErrorOccurred;
        _sessionA.PinChanged -= OnSessionAPinChanged;
        _sessionB.PinChanged -= OnSessionBPinChanged;

        await _sessionA.DisposeAsync();
        await _sessionB.DisposeAsync();

        // Dispose only after all background tasks and sessions linked to _disposeCts have exited.
        _disposeCts.Dispose();
    }

    private static PortDescriptor NormalizePort(PortDescriptor port)
    {
        ArgumentNullException.ThrowIfNull(port);

        var normalized = DeviceIdentityParser.NormalizePortName(port.PortName);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("Port name must not be empty.", nameof(port));
        }

        return port.PortName.Equals(normalized, StringComparison.Ordinal)
            ? port
            : port with { PortName = normalized };
    }

    private static SerialConfig SanitizeConfig(SerialConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config with
        {
            InitialDtr = false,
            InitialRts = false,
            FlowControl = SerialFlowControl.None,
        };
    }

    private static string NormalizeAlias(string? alias, string fallback) =>
        string.IsNullOrWhiteSpace(alias) ? fallback : alias.Trim();

    private async Task StopCoreLockedAsync()
    {
        CancellationTokenSource? monitoringCts;
        Channel<IReadOnlyList<PortDescriptor>?>? reconnectChannel;
        Task? reconnectTask;
        Task? deviceRemovalTeardownTask;
        BusMonitorStateChangedEventArgs? args;

        lock (_stateLock)
        {
            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            _monitoring = false;
            _isStarting = false;
            _pendingA = false;
            _pendingB = false;
            _reconnectAborted = false;
            monitoringCts = _monitoringCts;
            _monitoringCts = null;
            reconnectChannel = _reconnectChannel;
            _reconnectChannel = null;
            reconnectTask = _reconnectTask;
            _reconnectTask = null;
            deviceRemovalTeardownTask = _deviceRemovalTeardownTask;
            _deviceRemovalTeardownTask = null;
            _stateA = SessionState.Disconnected;
            _stateB = SessionState.Disconnected;

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        reconnectChannel?.Writer.TryComplete();
        CancelQuietly(monitoringCts);

        // Await the reconnect consumer before disposing monitoringCts or touching either session
        // so no background operation ever observes a disposed CancellationTokenSource or races ConnectAsync.
        if (reconnectTask is not null)
        {
            try
            {
                await reconnectTask;
            }
            catch (OperationCanceledException)
            {
                // Expected when cancellation interrupts a pending reconnect.
            }
        }

        monitoringCts?.Dispose();

        // Likewise, a survivor teardown started by a DeviceRemoved (auto-reconnect disabled)
        // must finish before a restart reopens either channel.
        if (deviceRemovalTeardownTask is not null)
        {
            await deviceRemovalTeardownTask;
        }

        // Disconnect B first: a dual-open rollback must never leave a half-open Channel B behind.
        await DisconnectQuietlyAsync(_sessionB);
        await DisconnectQuietlyAsync(_sessionA);

        if (args is not null)
        {
            DrainStateEvents();
        }
    }

    private async Task RollBackFailedStartAsync()
    {
        lock (_stateLock)
        {
            _monitoring = false;
            _isStarting = false;
            _pendingA = false;
            _pendingB = false;
        }

        await DisconnectQuietlyAsync(_sessionB);
        await DisconnectQuietlyAsync(_sessionA);

        BusMonitorStateChangedEventArgs? args;
        lock (_stateLock)
        {
            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;
            _stateA = SessionState.Disconnected;
            _stateB = SessionState.Disconnected;
            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (args is not null)
        {
            DrainStateEvents();
        }
    }

    private void SetSlotConnecting(byte channelId)
    {
        BusMonitorStateChangedEventArgs? args;
        lock (_stateLock)
        {
            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            if (channelId == BusChannelIds.ChannelA)
            {
                _stateA = SessionState.Connecting;
            }
            else
            {
                _stateB = SessionState.Connecting;
            }

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (args is not null)
        {
            DrainStateEvents();
        }
    }

    private void MarkMonitoringStarted()
    {
        BusMonitorStateChangedEventArgs? args;
        lock (_stateLock)
        {
            var oldState = _state;
            var oldA = _stateA;
            var oldB = _stateB;

            _monitoring = true;
            _isStarting = false;
            _stateA = SessionState.Connected;
            _stateB = SessionState.Connected;

            // Session-scoped CTS + capacity-1 DropOldest channel: any PortsChanged burst while a
            // slot is reconnecting coalesces to the latest snapshot with zero lazy-CTS races.
            var monitoringCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            var channel = Channel.CreateBounded<IReadOnlyList<PortDescriptor>?>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false,
            });
            _monitoringCts = monitoringCts;
            _reconnectChannel = channel;
            _reconnectTask = Task.Run(
                () => RunReconnectConsumerAsync(channel.Reader, monitoringCts.Token),
                CancellationToken.None);

            args = UpdateMonitorStateLocked(oldState, oldA, oldB);
        }

        if (args is not null)
        {
            DrainStateEvents();
        }
    }
}
