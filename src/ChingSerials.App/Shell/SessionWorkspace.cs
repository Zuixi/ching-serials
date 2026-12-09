using System.Text;
using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Waveform;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Shell;

public sealed partial class SessionWorkspace : ISessionWorkspace
{
    private const int FloodChunkBytes = 920; // ~92 KB/s at 10 ms tick (921600 baud @ 8N1)
    private const int FloodTickMs = 10;

    private readonly SwitchableSerialTransportFactory _transportFactory;
    private readonly IPortLeaseRegistry _leaseRegistry;
    private readonly IDeviceProfileStore _profileStore;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ILocalizationService _localization;
    private readonly IMessenger _messenger;
    private readonly Lock _stateLock = new();

    private AppSettings _lastAppliedSettings;
    private DisplayOptions _displayOptions;
    private SerialConfig _pendingConfig = new();
    private PortDescriptor? _selectedPort;
    private string? _leasedPort;
    private string? _pendingReconnectLeasePort;
    private bool _enterSends;
    private bool _isDemoMode;
    private CancellationTokenSource? _floodCts;
    private Task? _floodTask;
    private bool _disposed;

    public SessionWorkspace(
        IPortSession session,
        IFileRecorder recorder,
        IPeriodicSender periodicSender,
        IQuickCommandSequenceRunner sequenceRunner,
        IAutoReplyEngine autoReply,
        IInteractiveSequenceRunner interactiveSequenceRunner,
        IPortForwarderEngine forwarder,
        IWaveformEngine waveform,
        SwitchableSerialTransportFactory transportFactory,
        IPortLeaseRegistry leaseRegistry,
        IDeviceProfileStore profileStore,
        IAppSettingsStore settingsStore,
        ILocalizationService localization,
        IMessenger messenger,
        McpOperationCoordinator mcpOperationCoordinator,
        IPortDiscoveryService portDiscovery,
        IMcpSettingsStore mcpSettingsStore,
        IModbusMasterEngine? modbus = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(periodicSender);
        ArgumentNullException.ThrowIfNull(sequenceRunner);
        ArgumentNullException.ThrowIfNull(autoReply);
        ArgumentNullException.ThrowIfNull(interactiveSequenceRunner);
        ArgumentNullException.ThrowIfNull(forwarder);
        ArgumentNullException.ThrowIfNull(waveform);
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(leaseRegistry);
        ArgumentNullException.ThrowIfNull(profileStore);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(messenger);
        ArgumentNullException.ThrowIfNull(mcpOperationCoordinator);
        ArgumentNullException.ThrowIfNull(portDiscovery);
        ArgumentNullException.ThrowIfNull(mcpSettingsStore);

        Session = session;
        Recorder = recorder;
        PeriodicSender = periodicSender;
        SequenceRunner = sequenceRunner;
        AutoReply = autoReply;
        InteractiveSequenceRunner = interactiveSequenceRunner;
        Forwarder = forwarder;
        Waveform = waveform;
        Modbus = modbus ?? new ModbusMasterEngine();
        _transportFactory = transportFactory;
        _leaseRegistry = leaseRegistry;
        _profileStore = profileStore;
        _settingsStore = settingsStore;
        _localization = localization;
        _messenger = messenger;
        _mcpOperationCoordinator = mcpOperationCoordinator;
        _portDiscovery = portDiscovery;
        _mcpSettingsStore = mcpSettingsStore;

        var initialSettings = _settingsStore.Current;
        _lastAppliedSettings = initialSettings;
        _enterSends = initialSettings.EnterSends;
        _sendLineEnding = initialSettings.DefaultSendLineEnding;
        _displayOptions = new DisplayOptions(
            ShowTimestamps: initialSettings.ShowTimestamps,
            ParseAnsiColors: initialSettings.ParseAnsiColors,
            ShowTxFrames: initialSettings.ShowTxFrames,
            FontSize: Math.Clamp(initialSettings.ViewportFontSize, 10.0, 24.0),
            FontFamily: initialSettings.ViewportFontFamily);
        SeedWaveformLayout(initialSettings);

        Session.Frames.SetCapacity(Math.Max(500, initialSettings.MaxBufferedFrames));
        Session.AutoReconnectEnabled = initialSettings.AutoReconnect;
        Session.ReconnectPortClaimer = TryClaimReconnectPort;

        Session.AttachTap(Recorder);
        Session.AttachTap(AutoReply);
        Session.AttachTap(InteractiveSequenceRunner);
        Session.AttachTap(Waveform);
        Session.AttachTap(Forwarder);
        Session.AttachByteTap(Modbus);
        AutoReply.Attach(session);
        Forwarder.Attach(Session);

        Session.StateChanged += OnSessionStateChanged;
        Recorder.StateChanged += OnRecorderStateChanged;
        _settingsStore.Changed += OnAppSettingsChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        InitializeSequenceArbitration();
        InitializeForwardingArbitration();
        InitializeMcpIntegration();
    }

    public Guid TabId { get; } = Guid.NewGuid();

    public TabKind Kind => TabKind.SerialSession;

    public string TabTitle
    {
        get
        {
            if (Session.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting
                && Session.CurrentPort is { } activePort)
            {
                return FormatLeaseTitle(activePort, Session.CurrentConfig);
            }

            var selected = SelectedPort;
            return selected is not null && !string.IsNullOrWhiteSpace(selected.PortName)
                ? selected.PortName
                : _localization.GetString("Tab_NewSessionTitle");
        }
    }

    public IRawFrameStore Frames => Session.Frames;

    public IPortSession Session { get; }

    public IFileRecorder Recorder { get; }

    public IPeriodicSender PeriodicSender { get; }

    public IQuickCommandSequenceRunner SequenceRunner { get; }

    public IAutoReplyEngine AutoReply { get; }

    public IInteractiveSequenceRunner InteractiveSequenceRunner { get; }

    public IPortForwarderEngine Forwarder { get; }

    public IModbusMasterEngine Modbus { get; }

    public IModbusDecoderTap ModbusDecoder => Modbus;

    public bool HasActiveWorkForCloseConfirmation =>
        Recorder.IsRecording
        || PeriodicSender.Status.IsRunning
        || SequenceRunner.Status.IsRunning
        || AutoReply.Status.IsEnabled
        || InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle
        || Forwarder.IsRunning
        || IsModbusActive
        || IsMcpOperationActive
        || IsReleasedForFlash;

    public DisplayOptions DisplayOptions
    {
        get
        {
            lock (_stateLock)
            {
                return _displayOptions;
            }
        }
    }

    public bool EnterSends
    {
        get
        {
            lock (_stateLock)
            {
                return _enterSends;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _enterSends = value;
            }
        }
    }

    public bool IsDemoMode
    {
        get
        {
            lock (_stateLock)
            {
                return _isDemoMode;
            }
        }

        set
        {
            var changed = false;
            lock (_stateLock)
            {
                if (_isDemoMode != value)
                {
                    _isDemoMode = value;
                    changed = true;
                }
            }

            if (changed)
            {
                DemoModeChanged?.Invoke(this, value);
            }
        }
    }

    public bool IsLoopbackFloodRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _floodCts is not null;
            }
        }
    }

    public PortDescriptor? SelectedPort
    {
        get
        {
            lock (_stateLock)
            {
                return _selectedPort;
            }
        }

        set
        {
            var changed = false;
            lock (_stateLock)
            {
                if (!Equals(_selectedPort, value))
                {
                    _selectedPort = value;
                    changed = true;
                }
            }

            if (changed)
            {
                TabMetadataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public SerialConfig PendingConfig
    {
        get
        {
            lock (_stateLock)
            {
                return _pendingConfig;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_stateLock)
            {
                _pendingConfig = value;
            }
        }
    }

    public event EventHandler? TabMetadataChanged;

    public event EventHandler<DisplayOptions>? DisplayOptionsChanged;

    public event EventHandler<bool>? DemoModeChanged;

    public event EventHandler<bool>? LoopbackFloodChanged;

    public void UpdateDisplayOptions(Func<DisplayOptions, DisplayOptions> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);

        DisplayOptions previous;
        DisplayOptions updated;
        lock (_stateLock)
        {
            previous = _displayOptions;
            updated = updater(previous);
            updated = updated with
            {
                FontSize = Math.Clamp(updated.FontSize, 10.0, 24.0),
                FontFamily = updated.FontFamily?.Trim() ?? string.Empty,
            };
            if (updated == previous)
            {
                return;
            }

            _displayOptions = updated;
        }

        if (updated.ViewMode != previous.ViewMode)
        {
            Session.UpdateFraming(Session.FramingOptions, updated.ViewMode);
        }

        DisplayOptionsChanged?.Invoke(this, updated);
    }

    public async Task ConnectSelectedAsync(CancellationToken ct = default)
    {
        var port = SelectedPort;
        if (port is null)
        {
            return;
        }

        var config = PendingConfig;
        BeginManualConnect();
        var leaseTitle = FormatLeaseTitle(port, config);
        if (!_leaseRegistry.TryAcquire(port.PortName, TabId, leaseTitle, SessionState.Connecting, out var existingOwner))
        {
            NotifyPortConflict(port.PortName, existingOwner);
            return;
        }

        lock (_stateLock)
        {
            _leasedPort = port.PortName;
            _pendingReconnectLeasePort = null;
        }

        try
        {
            Session.UpdateFraming(Session.FramingOptions, DisplayOptions.ViewMode);
            await Session.ConnectAsync(port, config, ct);

            // Connection state is already live; bind per-tab MCP authorization before touching the
            // profile store so a persistence failure cannot leave the tab connected but unbound.
            OnManualConnectSucceeded();
            await PersistActiveProfileAsync(ct);
        }
        catch
        {
            if (Session.State == SessionState.Disconnected)
            {
                lock (_stateLock)
                {
                    if (AreSamePort(_leasedPort, port.PortName))
                    {
                        _leasedPort = null;
                    }

                    _pendingReconnectLeasePort = null;
                }

                _leaseRegistry.Release(port.PortName, TabId);
            }

            throw;
        }
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        // User-initiated disconnect always wins over an in-flight agent operation.
        CancelActiveMcpOperationForUser("user_disconnect");
        ClearReleasedForFlashState(releaseLease: true);
        await StopAllUserTxAndDisconnectAsync(ct);
    }

    private async Task StopAllUserTxAndDisconnectAsync(CancellationToken ct)
    {
        AutoReply.IsEnabled = false;
        await InteractiveSequenceRunner.StopAsync();
        await StopLoopbackFloodAsync();
        await PeriodicSender.StopAsync();
        await SequenceRunner.StopAsync();
        await StopModbusAndDrainInFlightAsync();
        await Session.DisconnectAsync(ct);
    }

    public async Task ToggleLoopbackFloodAsync()
    {
        if (IsLoopbackFloodRunning)
        {
            await StopLoopbackFloodAsync();
            return;
        }

        IsDemoMode = true;
        var demoPort = SwitchableSerialTransportFactory.CreateDemoPortDescriptor();
        if (Session.State != SessionState.Connected
            || !string.Equals(Session.CurrentPort?.PortName, SwitchableSerialTransportFactory.DemoPortName, StringComparison.OrdinalIgnoreCase))
        {
            SelectedPort = demoPort;
            PendingConfig = PendingConfig with { BaudRate = 921600 };
            await ConnectSelectedAsync();
        }

        var loopback = _transportFactory.TryGetActiveLoopback(SwitchableSerialTransportFactory.DemoPortName);
        if (loopback is null || !loopback.IsOpen)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _floodCts = cts;
            _floodTask = Task.Run(() => RunLoopbackFloodAsync(loopback, cts.Token), CancellationToken.None);
        }

        LoopbackFloodChanged?.Invoke(this, true);
    }

    public async Task StopLoopbackFloodAsync()
    {
        CancellationTokenSource? cts;
        Task? task;

        lock (_stateLock)
        {
            cts = _floodCts;
            task = _floodTask;
            _floodCts = null;
            _floodTask = null;
        }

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
            // Already disposed.
        }

        if (task is not null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                // Expected on stop.
            }
        }

        cts.Dispose();
        LoopbackFloodChanged?.Invoke(this, false);
    }

    public async Task PersistActiveProfileAsync(CancellationToken ct = default)
    {
        var port = Session.State == SessionState.Disconnected
            ? SelectedPort ?? Session.CurrentPort
            : Session.CurrentPort ?? SelectedPort;
        if (port is null || string.IsNullOrWhiteSpace(port.Identity.Fingerprint))
        {
            return;
        }

        if (port.Identity.Fingerprint.Equals(SwitchableSerialTransportFactory.DemoFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var display = DisplayOptions;
        var profile = new DeviceProfile(
            DeviceFingerprint: port.Identity.Fingerprint,
            LastPortName: port.PortName,
            LastFriendlyName: port.FriendlyName,
            SerialConfig: Session.State == SessionState.Connected ? Session.CurrentConfig : PendingConfig,
            ViewMode: display.ViewMode,
            Encoding: display.Encoding,
            Framing: Session.FramingOptions,
            LastUsedUtc: DateTimeOffset.UtcNow,
            SendLineEnding: GetPersistedSendLineEndingSnapshot());

        await _profileStore.SaveProfileAsync(profile, ct);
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
            _leasedPort = null;
            _pendingReconnectLeasePort = null;
        }

        Session.ReconnectPortClaimer = null;
        CancelPendingProfilePersist();
        _settingsStore.Changed -= OnAppSettingsChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        Session.StateChanged -= OnSessionStateChanged;
        Recorder.StateChanged -= OnRecorderStateChanged;

        try
        {
            Forwarder.IsInboundWriteBlocked = true;
            await StopLoopbackFloodAsync();
            await InteractiveSequenceRunner.StopAsync();
            await DisposeSequenceArbitrationAsync();
            await DisposeMcpIntegrationAsync();
            await PeriodicSender.DisposeAsync();
            await SequenceRunner.DisposeAsync();
            Session.DetachTap(InteractiveSequenceRunner.Id);
            await InteractiveSequenceRunner.DisposeAsync();
            Session.DetachTap(AutoReply.Id);
            AutoReply.Detach();
            await AutoReply.DisposeAsync();
            Session.DetachTap(Recorder.Id);
            await Recorder.DisposeAsync();
            Session.DetachTap(Waveform.Id);
            await Waveform.DisposeAsync();
            DisposeForwardingArbitration();
            Session.DetachTap(Forwarder.Id);
            await Forwarder.DisposeAsync();
            Session.DetachByteTap(Modbus.Id);
            await Modbus.DisposeAsync();
            await Session.DisposeAsync();
        }
        finally
        {
            _leaseRegistry.ReleaseAllForTab(TabId);
        }
    }

    private void OnAppSettingsChanged(object? sender, AppSettings settings)
    {
        var applyAutoReconnect = false;
        var applyFontSize = false;
        var applyFontFamily = false;
        LineEndingKind? updatedDefaultLineEnding = null;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            var previous = _lastAppliedSettings;
            _lastAppliedSettings = settings;

            if (settings.EnterSends != previous.EnterSends)
            {
                _enterSends = settings.EnterSends;
            }

            updatedDefaultLineEnding = HandleDefaultSendLineEndingChangedLocked(previous, settings);

            if (settings.AutoReconnect != previous.AutoReconnect)
            {
                applyAutoReconnect = true;
            }

            if (Math.Abs(settings.ViewportFontSize - previous.ViewportFontSize) >= 0.05)
            {
                applyFontSize = true;
            }

            if (!string.Equals(settings.ViewportFontFamily, previous.ViewportFontFamily, StringComparison.Ordinal))
            {
                applyFontFamily = true;
            }
        }

        Session.Frames.SetCapacity(Math.Max(500, settings.MaxBufferedFrames));

        if (applyAutoReconnect)
        {
            Session.AutoReconnectEnabled = settings.AutoReconnect;
        }

        if (updatedDefaultLineEnding is { } lineEnding)
        {
            SendLineEndingChanged?.Invoke(this, lineEnding);
        }

        if (applyFontSize || applyFontFamily)
        {
            UpdateDisplayOptions(d => d with
            {
                FontSize = applyFontSize ? settings.ViewportFontSize : d.FontSize,
                FontFamily = applyFontFamily ? settings.ViewportFontFamily : d.FontFamily,
            });
        }
    }

    private void OnRecorderStateChanged(object? sender, EventArgs e) =>
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);

    private void OnLanguageChanged(object? sender, string language) =>
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);

    private async Task RunLoopbackFloodAsync(Core.Transport.LoopbackSerialTransport loopback, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(FloodTickMs));
        long frameCounter = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!loopback.IsOpen)
                {
                    break;
                }

                // Emit realistic 920-byte batch (~92 KB/s) made of newline-delimited telemetry lines with occasional ANSI SGR.
                var sb = new StringBuilder(FloodChunkBytes + 64);
                while (sb.Length < FloodChunkBytes)
                {
                    frameCounter++;
                    if ((frameCounter & 7) == 0)
                    {
                        sb.Append("\x1b[32m[OK]\x1b[0m ");
                    }

                    sb.Append("CH");
                    sb.Append(frameCounter % 10);
                    sb.Append(" SEQ=");
                    sb.Append(frameCounter);
                    sb.Append(" V=3.31V T=42.5C PAYLOAD=0123456789ABCDEF\n");
                }

                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                loopback.InjectRx(bytes);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
        catch (InvalidOperationException)
        {
            // Transport closed while flood was active.
        }
        finally
        {
            var wasActive = false;
            lock (_stateLock)
            {
                if (_floodCts is not null && _floodCts.Token == ct)
                {
                    _floodCts.Dispose();
                    _floodCts = null;
                    _floodTask = null;
                    wasActive = true;
                }
            }

            if (wasActive)
            {
                LoopbackFloodChanged?.Invoke(this, false);
            }
        }
    }
}
