using System.Threading.Channels;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// One forwarding engine per tab. Implements <see cref="ISessionTap"/> with a single bounded ingress
/// channel and a single fan-out pump; incoming network bytes funnel through one shared write gate to
/// <see cref="IPortSession.SendRawAsync"/>. Socket teardown and lifecycle mutations are serialized by
/// a single <see cref="SemaphoreSlim"/> so a start can never leak a socket after disposal.
/// </summary>
public sealed partial class PortForwarderEngine : IPortForwarderEngine
{
    /// <summary>Stable tap id used by <c>IPortSession.AttachTap</c>/<c>DetachTap</c>.</summary>
    public const string TapId = "network-forward";

    private readonly IForwardEndpointFactory _endpointFactory;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _inboundGate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly CancellationTokenSource _engineCts = new();
    private readonly Channel<ForwardPacket> _ingress;
    private readonly Task _fanoutPumpTask;
    private readonly ITimer _statusTimer;
    private readonly Dictionary<string, IForwardEndpoint> _endpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ForwardRule> _rules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ForwardRuleSnapshot> _faultedRules = new(StringComparer.Ordinal);
    private readonly HashSet<string> _runningIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ForwardRuleState> _lastStates = new(StringComparer.Ordinal);

    private IForwardEndpoint[] _trackedEndpoints = [];
    private IForwardEndpoint[] _activeEndpoints = [];
    private IPortSession? _session;
    private volatile bool _isReadOnly;
    private volatile bool _isInboundWriteBlocked;
    private int _disposed;
    private int _mirrorTxRuleCount;
    private long _ingressDropped;
    private long _onFrameErrors;
    private int _statusPending;

    internal PortForwarderEngine(IForwardEndpointFactory endpointFactory, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(endpointFactory);

        _endpointFactory = endpointFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;

        _ingress = Channel.CreateBounded<ForwardPacket>(
            new BoundedChannelOptions(ForwardingLimits.IngressChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false,
            },
            itemDropped: _ => Interlocked.Increment(ref _ingressDropped));

        _statusTimer = _timeProvider.CreateTimer(
            OnStatusTimerTick,
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);

        _fanoutPumpTask = RunFanoutPumpAsync(_engineCts.Token);
    }

    public string Id => TapId;

    /// <summary>
    /// Read-only view of <see cref="IsRunning"/>. The setter is deliberately ignored: start/stop is
    /// exclusively through the explicit async methods so socket teardown is never fire-and-forget.
    /// </summary>
    public bool IsEnabled
    {
        get => IsRunning;
        set
        {
            // Ignored by design (Spec 12 section 3.2).
        }
    }

    public bool IsRunning => Volatile.Read(ref _activeEndpoints).Length > 0;

    public bool IsAttached => Volatile.Read(ref _session) is not null;

    public bool IsReadOnly => _isReadOnly;

    public bool IsInboundWriteBlocked
    {
        get => _isInboundWriteBlocked;
        set => _isInboundWriteBlocked = value;
    }

    public IReadOnlyList<ForwardRuleSnapshot> Snapshots => CollectSnapshots();

    public event EventHandler<ForwardEngineStatus>? StatusChanged;

    internal long OnFrameErrorCount => Interlocked.Read(ref _onFrameErrors);

    public ForwardValidationResult Validate(ForwardRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return ForwardRuleValidator.Validate(rule, CountActiveRulesFor(rule.Id));
    }

    public void Attach(IPortSession session) => AttachCore(session, readOnly: false);

    public void AttachReadOnly(IPortSession session) => AttachCore(session, readOnly: true);

    public void Detach()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _lifecycleLock.Wait();
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            DetachCore();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StartRuleAsync(ForwardRule rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            EnsureAttached();
            await StartRuleCoreAsync(rule, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StartAllAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            EnsureAttached();
            await StartAllCoreAsync(rules, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopRuleAsync(string ruleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            await StopRuleCoreAsync(ruleId).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAllAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            await StopAllCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                DetachCore();
                CancelEngineToken();
                await StopAllCoreAsync().ConfigureAwait(false);

                _ingress.Writer.TryComplete();
                try
                {
                    await _fanoutPumpTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown.
                }
                catch (ChannelClosedException)
                {
                    // Normal shutdown.
                }
            }
            finally
            {
                await _statusTimer.DisposeAsync().ConfigureAwait(false);
                _inboundGate.Dispose();
                _engineCts.Dispose();
            }
        }
        finally
        {
            // Deliberately not disposing _lifecycleLock: a late caller may already be queued on it.
            _lifecycleLock.Release();
        }
    }

    public void OnFrame(in DataFrame frame)
    {
        try
        {
            if (Volatile.Read(ref _activeEndpoints).Length == 0)
            {
                return;
            }

            if (frame.Direction == FrameDirection.Marker)
            {
                return;
            }

            if (frame.Direction == FrameDirection.Tx && Volatile.Read(ref _mirrorTxRuleCount) <= 0)
            {
                return;
            }

            _ingress.Writer.TryWrite(new ForwardPacket(frame.Payload, frame.Direction));
        }
        catch (Exception)
        {
            // OnFrame must never throw into the session RX pipeline.
            Interlocked.Increment(ref _onFrameErrors);
        }
    }

    private void AttachCore(IPortSession session, bool readOnly)
    {
        ArgumentNullException.ThrowIfNull(session);

        _lifecycleLock.Wait();
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var previous = _session;
            if (ReferenceEquals(previous, session))
            {
                // Never silently downgrade an existing read-only attachment back to writable.
                _isReadOnly = _isReadOnly || readOnly;
                return;
            }

            if (previous is not null)
            {
                previous.StateChanged -= OnSessionStateChanged;
                previous.DetachTap(TapId);
            }

            Volatile.Write(ref _session, session);
            _isReadOnly = readOnly;
            session.StateChanged += OnSessionStateChanged;
            session.AttachTap(this);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void DetachCore()
    {
        var session = Volatile.Read(ref _session);
        Volatile.Write(ref _session, null);
        _isReadOnly = false;

        if (session is null)
        {
            return;
        }

        session.StateChanged -= OnSessionStateChanged;
        session.DetachTap(TapId);
    }

    private void EnsureAttached()
    {
        if (!IsAttached)
        {
            throw new InvalidOperationException(
                "A forwarding rule cannot start before the engine is attached to a session.");
        }
    }

    private async Task RunFanoutPumpAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var packet in _ingress.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var endpoints = Volatile.Read(ref _activeEndpoints);
                foreach (var endpoint in endpoints)
                {
                    if (packet.Direction == FrameDirection.Tx && !endpoint.MirrorLocalTx)
                    {
                        continue;
                    }

                    try
                    {
                        endpoint.EnqueueOutbound(packet.Payload);
                    }
                    catch (Exception)
                    {
                        // One endpoint must never stall the fan-out for the others.
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (ChannelClosedException)
        {
            // Normal shutdown.
        }
    }

    private void CancelEngineToken()
    {
        try
        {
            _engineCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }
}
