using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Targets;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli.Cli.Host;

/// <summary>
/// Single-flight CLI reconnect controller (Spec 13 §4, F5/F7/H4/R3-1/R3-2/R3-3). One
/// <see cref="SemaphoreSlim"/> serializes <c>PortsChanged</c> events, the 1 s discovery poll, and the
/// manual <c>c</c> chord; the 300 ms settle delay and a re-check inside the gate eliminate
/// double-open and slow-open races by construction.
/// </summary>
internal sealed class ReconnectController : IDisposable
{
    private static readonly TimeSpan _stillWaitingThrottle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _reconnectingThrottle = TimeSpan.FromSeconds(1);

    private readonly IPortSession _session;
    private readonly IPortDiscoveryService _discovery;
    private readonly TargetSpec _target;
    private readonly PortDescriptor _initialResolved;
    private readonly ConnectOptions _options;
    private readonly MergedConfig _merged;
    private readonly ExplicitPinState _pinState;
    private readonly NoticeWriter _notices;
    private readonly TimeProvider _timeProvider;
    private readonly int _reconnectTimeoutMs;
    private readonly Func<ExitCode, Task> _requestShutdown;
    private readonly Action _onConnected;
    private readonly TimeSpan _settleDelay;
    private readonly CancellationToken _shutdownToken;
    private readonly SemaphoreSlim _reconnectGate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly string _targetDisplay;

    private ITimer? _pollTimer;
    private string? _previousPortName;
    private DateTimeOffset? _disconnectAtUtc;
    private DateTimeOffset? _lastStillWaitingAtUtc;
    private int _attempt;
    private bool _awaitingReconnect;
    private bool _manualReconnectInFlight;
    private bool _lastDisconnectWasPortNotFound;
    private bool _shutdownRequested;
    private int _manualQueued;
    private int _deviceRemovedMarkerEmitted;
    private int _removalNoticeEmitted;
    private bool _started;
    private int _disposed;

    public ReconnectController(
        IPortSession session,
        IPortDiscoveryService discovery,
        TargetSpec target,
        PortDescriptor initialResolved,
        ConnectOptions options,
        MergedConfig merged,
        ExplicitPinState pinState,
        NoticeWriter notices,
        TimeProvider timeProvider,
        int reconnectTimeoutMs,
        Func<ExitCode, Task> requestShutdown,
        Action onConnected,
        CancellationToken shutdownToken,
        TimeSpan? settleDelay = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(initialResolved);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(merged);
        ArgumentNullException.ThrowIfNull(pinState);
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(requestShutdown);
        ArgumentNullException.ThrowIfNull(onConnected);

        _session = session;
        _discovery = discovery;
        _target = target;
        _initialResolved = initialResolved;
        _options = options;
        _merged = merged;
        _pinState = pinState;
        _notices = notices;
        _timeProvider = timeProvider;
        _reconnectTimeoutMs = Math.Max(0, reconnectTimeoutMs);
        _requestShutdown = requestShutdown;
        _onConnected = onConnected;
        _shutdownToken = shutdownToken;
        _settleDelay = settleDelay ?? TimeSpan.FromMilliseconds(300);
        _targetDisplay = string.IsNullOrWhiteSpace(options.Target)
            ? initialResolved.PortName
            : options.Target;
    }

    public bool IsAwaitingReconnect
    {
        get
        {
            lock (_stateLock)
            {
                return _awaitingReconnect;
            }
        }
    }

    public bool IsManualReconnectInFlight
    {
        get
        {
            lock (_stateLock)
            {
                return _manualReconnectInFlight;
            }
        }
    }

    /// <summary>True while transient failures must not map to a process exit code.</summary>
    public bool IsExempt
    {
        get
        {
            lock (_stateLock)
            {
                return _awaitingReconnect || _manualReconnectInFlight || _shutdownRequested;
            }
        }
    }

    public void Start()
    {
        if (_started || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _started = true;
        if (!_options.ReconnectEnabled)
        {
            return;
        }

        _discovery.PortsChanged += OnPortsChanged;
        _pollTimer = _timeProvider.CreateTimer(
            OnPollTimer,
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));
    }

    public void MarkShutdown()
    {
        lock (_stateLock)
        {
            _shutdownRequested = true;
        }
    }

    /// <summary>Arms reconnect for a read-loop <c>DeviceRemoved</c> (or a write-path equivalent).</summary>
    public Task NotifyDeviceRemovedAsync(string? portName)
    {
        var name = string.IsNullOrWhiteSpace(portName)
            ? _initialResolved.PortName
            : portName;

        if (IsShutdownRequested())
        {
            return Task.CompletedTask;
        }

        if (!_options.ReconnectEnabled)
        {
            _notices.WriteError(CliMessages.DeviceRemoved(name));
            return ShutdownAsync(ExitCode.Disconnected);
        }

        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            _previousPortName ??= name;
            _disconnectAtUtc ??= now;
            _lastStillWaitingAtUtc ??= now;
            _lastDisconnectWasPortNotFound = false;
            _awaitingReconnect = true;
        }

        if (Interlocked.Exchange(ref _deviceRemovedMarkerEmitted, 1) == 0)
        {
            TryAppendMarker($"marker:device_removed:{name}");
        }

        if (Interlocked.Exchange(ref _removalNoticeEmitted, 1) == 0)
        {
            _notices.WriteNotice(CliMessages.RemovedWaiting(name));
        }

        return AttemptAsync(isManual: false, wasConnectedAtRequest: false);
    }

    /// <summary>
    /// Arms reconnect for a session-time <c>PortNotFound</c> write/disconnect race. Never maps to
    /// exit code <c>3</c>; under <c>--no-reconnect</c> it exits <c>5</c> (F2/R3-5).
    /// </summary>
    public Task NotifyPortNotFoundAsync(string? portName)
    {
        var name = string.IsNullOrWhiteSpace(portName)
            ? _initialResolved.PortName
            : portName;

        if (IsShutdownRequested())
        {
            return Task.CompletedTask;
        }

        if (!_options.ReconnectEnabled)
        {
            _notices.WriteNotice(CliMessages.Disconnected(name));
            return ShutdownAsync(ExitCode.Disconnected);
        }

        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            _previousPortName ??= name;
            if (_disconnectAtUtc is null)
            {
                _disconnectAtUtc = now;
                _lastDisconnectWasPortNotFound = true;
            }

            _lastStillWaitingAtUtc ??= now;
            _awaitingReconnect = true;
        }

        _notices.WriteThrottled(
            "port-disconnected",
            CliMessages.Disconnected(name),
            TimeSpan.FromSeconds(1));

        return AttemptAsync(isManual: false, wasConnectedAtRequest: false);
    }

    /// <summary>Manual <c>c</c> chord: close and re-open the current port with tracked pins.</summary>
    public Task TriggerManualReconnectAsync(CancellationToken ct = default)
    {
        if (IsShutdownRequested() || Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _manualQueued, 1, 0) != 0)
        {
            // A manual reconnect is already queued or running; coalesce redundant chord presses.
            return Task.CompletedTask;
        }

        var wasConnectedAtRequest = _session.State == SessionState.Connected;
        return AttemptAsync(isManual: true, wasConnectedAtRequest, ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        MarkShutdown();
        _pollTimer?.Dispose();
        _pollTimer = null;
        if (_started && _options.ReconnectEnabled)
        {
            _discovery.PortsChanged -= OnPortsChanged;
        }

        _reconnectGate.Dispose();
    }

    private bool IsShutdownRequested()
    {
        lock (_stateLock)
        {
            return _shutdownRequested;
        }
    }

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e) =>
        _ = AttemptAsync(isManual: false, wasConnectedAtRequest: false);

    private void OnPollTimer(object? state) =>
        _ = AttemptAsync(isManual: false, wasConnectedAtRequest: false);

    private async Task AttemptAsync(bool isManual, bool wasConnectedAtRequest, CancellationToken ct = default)
    {
        var acquired = false;
        try
        {
            if (IsShutdownRequested() || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            using var linkedCts = ct.CanBeCanceled && ct != _shutdownToken
                ? CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken, ct)
                : null;
            var effectiveCt = linkedCts?.Token ?? _shutdownToken;

            if (isManual)
            {
                // Manual `c` chords serialize behind an active attempt rather than being dropped
                // by a concurrent 1 s poll tick or finishing background retry.
                await _reconnectGate.WaitAsync(effectiveCt).ConfigureAwait(false);
                acquired = true;
            }
            else
            {
                acquired = _reconnectGate.Wait(0, effectiveCt);
                if (!acquired)
                {
                    // Non-manual poll/event bursts never stack; the active attempt or next 1 s poll covers it.
                    return;
                }
            }

            await AttemptCoreAsync(isManual, wasConnectedAtRequest, effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Disposed while waiting or winding down.
        }
        catch (Exception ex)
        {
            if (isManual)
            {
                _notices.WriteNotice(CliMessages.Notice($"reconnect failed: {ex.Message}"));
            }

            // A timer/event trigger must never tear down the process; the 1 s poll retries.
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _reconnectGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed while this attempt was winding down.
                }
            }

            if (isManual)
            {
                Volatile.Write(ref _manualQueued, 0);
            }
        }
    }

    private async Task AttemptCoreAsync(bool isManual, bool wasConnectedAtRequest, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        try
        {
            lock (_stateLock)
            {
                if (_shutdownRequested)
                {
                    return;
                }

                if (isManual)
                {
                    if (!wasConnectedAtRequest && _session.State == SessionState.Connected)
                    {
                        // An in-flight background reconnect already restored Connected while we waited on the gate.
                        return;
                    }

                    _manualReconnectInFlight = true;
                    _previousPortName ??= _session.CurrentPort?.PortName;
                    if (_session.State != SessionState.Connected && _options.ReconnectEnabled)
                    {
                        _awaitingReconnect = true;
                        _disconnectAtUtc ??= now;
                        _lastStillWaitingAtUtc ??= now;
                    }
                }
                else if (!_awaitingReconnect)
                {
                    return;
                }
            }

            if (!isManual && TimeoutExceeded())
            {
                bool wasPortNotFound;
                lock (_stateLock)
                {
                    wasPortNotFound = _lastDisconnectWasPortNotFound;
                }

                var portName = GetActivePortName();
                _notices.WriteError(wasPortNotFound
                    ? CliMessages.Error($"{portName} disconnected.")
                    : CliMessages.DeviceRemoved(portName));
                await ShutdownAsync(ExitCode.Disconnected).ConfigureAwait(false);
                return;
            }

            IReadOnlyList<PortDescriptor> ports;
            try
            {
                ports = _discovery.GetPorts();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var match = PortTargetResolver.FindReconnectMatch(_target, _initialResolved, ports);
            if (match is null)
            {
                if (isManual)
                {
                    if (_options.ReconnectEnabled && _session.State != SessionState.Connected)
                    {
                        WriteStillWaiting();
                    }
                    else if (_session.State != SessionState.Connected)
                    {
                        _notices.WriteNotice(CliMessages.NotConnected());
                    }
                    else
                    {
                        _notices.WriteNotice(CliMessages.Notice(
                            $"{GetActivePortName()} is not in the port list; reconnect skipped"));
                    }
                }
                else
                {
                    WriteStillWaiting();
                }

                return;
            }

            if (isManual && _session.State == SessionState.Connected)
            {
                try
                {
                    await _session.DisconnectAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // The manual reconnect still probes; a failed graceful close is retried by ConnectAsync.
                }
            }

            if (_settleDelay > TimeSpan.Zero)
            {
                await Task.Delay(_settleDelay, _timeProvider, ct).ConfigureAwait(false);
            }

            bool stillWanted;
            lock (_stateLock)
            {
                stillWanted = !_shutdownRequested && (_awaitingReconnect || _manualReconnectInFlight);
            }

            if (!stillWanted || _session.State == SessionState.Connected)
            {
                if (stillWanted)
                {
                    lock (_stateLock)
                    {
                        _awaitingReconnect = false;
                    }
                }

                return;
            }

            var config = _merged.SerialConfig with
            {
                InitialDtr = _pinState.ActiveDtr,
                InitialRts = _pinState.ActiveRts,
            };

            _notices.WriteThrottled(
                "reconnecting",
                CliMessages.Reconnecting(Interlocked.Increment(ref _attempt)),
                _reconnectingThrottle);

            try
            {
                await _session.ConnectAsync(match, config, ct).ConfigureAwait(false);
            }
            catch (SerialTransportException ex) when (ex.Kind == SerialErrorKind.InvalidConfig)
            {
                _notices.WriteError(CliMessages.InvalidSerialConfig(ex.Message));
                await ShutdownAsync(ExitCode.InvalidConfig).ConfigureAwait(false);
                return;
            }
            catch (SerialTransportException)
            {
                if (isManual)
                {
                    if (_options.ReconnectEnabled)
                    {
                        var failedAt = _timeProvider.GetUtcNow();
                        lock (_stateLock)
                        {
                            _awaitingReconnect = true;
                            if (_disconnectAtUtc is null)
                            {
                                _disconnectAtUtc = failedAt;
                                _lastDisconnectWasPortNotFound = true;
                            }

                            _lastStillWaitingAtUtc ??= failedAt;
                        }

                        WriteStillWaiting();
                    }
                    else
                    {
                        _notices.WriteNotice(CliMessages.NotConnected());
                    }
                }
                else
                {
                    WriteStillWaiting();
                }

                return;
            }

            string? previous;
            lock (_stateLock)
            {
                previous = _previousPortName;
                _awaitingReconnect = false;
                _disconnectAtUtc = null;
                _lastStillWaitingAtUtc = null;
                _lastDisconnectWasPortNotFound = false;
                _previousPortName = null;
                _attempt = 0;
            }

            Interlocked.Exchange(ref _deviceRemovedMarkerEmitted, 0);
            Interlocked.Exchange(ref _removalNoticeEmitted, 0);
            _notices.WriteNotice(CliMessages.Reconnected(match.PortName, previous));
            _onConnected();
        }
        finally
        {
            if (isManual)
            {
                lock (_stateLock)
                {
                    _manualReconnectInFlight = false;
                }
            }
        }
    }

    private string GetActivePortName()
    {
        lock (_stateLock)
        {
            return _previousPortName ?? _initialResolved.PortName;
        }
    }

    private bool TimeoutExceeded()
    {
        if (_reconnectTimeoutMs <= 0)
        {
            return false;
        }

        DateTimeOffset? since;
        lock (_stateLock)
        {
            since = _disconnectAtUtc;
        }

        return since is { } disconnectedAt
            && _timeProvider.GetUtcNow() - disconnectedAt >= TimeSpan.FromMilliseconds(_reconnectTimeoutMs);
    }

    private void WriteStillWaiting()
    {
        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            if (_lastStillWaitingAtUtc is { } last && now - last < _stillWaitingThrottle)
            {
                return;
            }

            _lastStillWaitingAtUtc = now;
        }

        _notices.WriteNotice(CliMessages.StillWaiting(_targetDisplay, _options.Escape));
    }

    private Task ShutdownAsync(ExitCode code)
    {
        MarkShutdown();
        return _requestShutdown(code);
    }

    private void TryAppendMarker(string marker)
    {
        try
        {
            _session.AppendMarker(marker);
        }
        catch (ObjectDisposedException)
        {
            // Session teardown raced the removal; the marker is best effort.
        }
    }
}
