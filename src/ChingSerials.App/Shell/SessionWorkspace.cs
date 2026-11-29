using System.Text;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;

namespace ChingSerials.App.Shell;

public sealed class SessionWorkspace : ISessionWorkspace
{
    private const int FloodChunkBytes = 920; // ~92 KB/s at 10 ms tick (921600 baud @ 8N1)
    private const int FloodTickMs = 10;

    private readonly SwitchableSerialTransportFactory _transportFactory;
    private readonly IDeviceProfileStore _profileStore;
    private readonly Lock _stateLock = new();

    private DisplayOptions _displayOptions = new();
    private SerialConfig _pendingConfig = new();
    private PortDescriptor? _selectedPort;
    private bool _enterSends = true;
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
        SwitchableSerialTransportFactory transportFactory,
        IDeviceProfileStore profileStore)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(periodicSender);
        ArgumentNullException.ThrowIfNull(sequenceRunner);
        ArgumentNullException.ThrowIfNull(autoReply);
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(profileStore);

        Session = session;
        Recorder = recorder;
        PeriodicSender = periodicSender;
        SequenceRunner = sequenceRunner;
        AutoReply = autoReply;
        _transportFactory = transportFactory;
        _profileStore = profileStore;

        Session.AttachTap(Recorder);
        Session.AttachTap(AutoReply);
        AutoReply.Attach(session);
    }

    public IPortSession Session { get; }

    public IFileRecorder Recorder { get; }

    public IPeriodicSender PeriodicSender { get; }

    public IQuickCommandSequenceRunner SequenceRunner { get; }

    public IAutoReplyEngine AutoReply { get; }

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
            lock (_stateLock)
            {
                _selectedPort = value;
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
            updated = updated with { FontSize = Math.Clamp(updated.FontSize, 10.0, 24.0) };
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
        var isDemoPort = port.PortName.Equals(SwitchableSerialTransportFactory.DemoPortName, StringComparison.OrdinalIgnoreCase);
        _transportFactory.SetNextTransportLoopback(isDemoPort);

        Session.UpdateFraming(Session.FramingOptions, DisplayOptions.ViewMode);
        await Session.ConnectAsync(port, config, ct);
        await PersistActiveProfileAsync(ct);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        AutoReply.IsEnabled = false;
        await StopLoopbackFloodAsync();
        await PeriodicSender.StopAsync();
        await SequenceRunner.StopAsync();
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

        var loopback = _transportFactory.ActiveLoopback;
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
        var port = Session.CurrentPort ?? SelectedPort;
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
            LastUsedUtc: DateTimeOffset.UtcNow);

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
        }

        await StopLoopbackFloodAsync();
        await PeriodicSender.DisposeAsync();
        await SequenceRunner.DisposeAsync();
        Session.DetachTap(AutoReply.Id);
        AutoReply.Detach();
        await AutoReply.DisposeAsync();
        Session.DetachTap(Recorder.Id);
        await Recorder.DisposeAsync();
        await Session.DisposeAsync();
    }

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
