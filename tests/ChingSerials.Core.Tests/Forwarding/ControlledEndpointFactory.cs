using ChingSerials.Core.Forwarding;

namespace ChingSerials.Core.Tests.Forwarding;

/// <summary>Test factory creating deterministic endpoints; records every creation.</summary>
internal sealed class ControlledEndpointFactory : IForwardEndpointFactory
{
    private readonly Lock _gate = new();
    private readonly List<ControlledForwardEndpoint> _created = [];

    public Exception? StartException { get; set; }

    public IReadOnlyList<ControlledForwardEndpoint> Created
    {
        get
        {
            lock (_gate)
            {
                return [.. _created];
            }
        }
    }

    public IForwardEndpoint Create(
        ForwardRule rule,
        ForwardInboundAsync onInbound,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider timeProvider)
    {
        var endpoint = new ControlledForwardEndpoint(rule, onInbound, onSnapshotChanged, timeProvider)
        {
            StartException = StartException,
        };
        lock (_gate)
        {
            _created.Add(endpoint);
        }

        return endpoint;
    }

    public ControlledForwardEndpoint Find(string ruleId)
    {
        lock (_gate)
        {
            return _created.Single(endpoint => endpoint.RuleId == ruleId);
        }
    }
}

/// <summary>Deterministic endpoint double with observable outbound frames and inbound injection.</summary>
internal sealed class ControlledForwardEndpoint : IForwardEndpoint
{
    private readonly ForwardRule _rule;
    private readonly ForwardInboundAsync _onInbound;
    private readonly Action<ForwardRuleSnapshot> _onSnapshotChanged;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<byte[]> _outbound = [];

    private ForwardRuleState _state = ForwardRuleState.Stopped;
    private int? _boundPort;
    private long _bytesSerialToNetwork;
    private long _bytesNetworkToSerial;
    private long _suppressedInbound;
    private long _inboundWriteFailures;
    private int _disposeCount;
    private string? _lastErrorKey;
    private DateTimeOffset? _lastStateChangeUtc;

    public ControlledForwardEndpoint(
        ForwardRule rule,
        ForwardInboundAsync onInbound,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider timeProvider)
    {
        _rule = rule;
        _onInbound = onInbound;
        _onSnapshotChanged = onSnapshotChanged;
        _timeProvider = timeProvider;
    }

    public string RuleId => _rule.Id;

    public bool MirrorLocalTx => _rule.MirrorLocalTx;

    public Exception? StartException { get; init; }

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public ManualResetEventSlim EnqueueGate { get; } = new(initialState: true);

    public ForwardRuleState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public IReadOnlyList<byte[]> Outbound
    {
        get
        {
            lock (_gate)
            {
                return [.. _outbound];
            }
        }
    }

    public ForwardRuleSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return BuildSnapshotLocked();
            }
        }
    }

    public Task StartAsync(CancellationToken ct)
    {
        if (StartException is not null)
        {
            return Task.FromException(StartException);
        }

        lock (_gate)
        {
            _state = ForwardRuleState.Listening;
            _boundPort = 7000;
            _lastStateChangeUtc = _timeProvider.GetUtcNow();
        }

        Raise();
        return Task.CompletedTask;
    }

    public void EnqueueOutbound(ReadOnlyMemory<byte> payload)
    {
        EnqueueGate.Wait();
        lock (_gate)
        {
            _outbound.Add(payload.ToArray());
            _bytesSerialToNetwork += payload.Length;
        }
    }

    public Task StopAsync(CancellationToken ct)
    {
        EnqueueGate.Set();
        lock (_gate)
        {
            _state = ForwardRuleState.Stopped;
            _boundPort = null;
            _lastStateChangeUtc = _timeProvider.GetUtcNow();
        }

        Raise();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        return ValueTask.CompletedTask;
    }

    public async ValueTask SimulateInboundAsync(byte[] payload, CancellationToken ct = default)
    {
        InboundWriteOutcome outcome;
        try
        {
            outcome = await _onInbound(_rule, payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            outcome = InboundWriteOutcome.Failed;
        }

        lock (_gate)
        {
            switch (outcome)
            {
                case InboundWriteOutcome.Written:
                    _bytesNetworkToSerial += payload.Length;
                    break;
                case InboundWriteOutcome.Suppressed:
                    _suppressedInbound += payload.Length;
                    break;
                default:
                    _inboundWriteFailures++;
                    break;
            }
        }

        Raise();
    }

    public void RaiseCounter(int bytes)
    {
        lock (_gate)
        {
            _bytesSerialToNetwork += bytes;
        }

        Raise();
    }

    public void SetState(ForwardRuleState state, string? errorKey = null)
    {
        lock (_gate)
        {
            _state = state;
            _lastErrorKey = errorKey;
            _lastStateChangeUtc = _timeProvider.GetUtcNow();
        }

        Raise();
    }

    private void Raise() => _onSnapshotChanged(Snapshot);

    private ForwardRuleSnapshot BuildSnapshotLocked() =>
        new(
            RuleId: _rule.Id,
            Mode: _rule.Mode,
            State: _state,
            BoundPort: _boundPort,
            ActiveClients: 0,
            UdpPeerCount: 0,
            BytesSerialToNetwork: _bytesSerialToNetwork,
            BytesNetworkToSerial: _bytesNetworkToSerial,
            DroppedOutbound: 0,
            SuppressedInbound: _suppressedInbound,
            InboundWriteFailures: _inboundWriteFailures,
            ClientsAccepted: 0,
            ClientsRejected: 0,
            LastErrorKey: _lastErrorKey,
            LastStateChangeUtc: _lastStateChangeUtc);
}
