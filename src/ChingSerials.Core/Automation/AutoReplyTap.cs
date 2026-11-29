using System.Threading.Channels;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Automation;

/// <summary>
/// An <see cref="ISessionTap"/> and <see cref="IAutoReplyEngine"/> that turns inbound RX frames into
/// outbound replies without ever blocking the session RX pipeline.
/// </summary>
public sealed class AutoReplyTap : IAutoReplyEngine
{
    public const string TapId = "auto-reply";

    private const int MaxQueuedRxFrames = 512;
    private const int MaxQueuedReplies = 256;
    private const int MaxPendingDelayed = 256;

    private readonly TimeProvider _timeProvider;
    private readonly IAutoReplyRuleStore? _ruleStore;
    private readonly Lock _stateLock = new();
    private readonly AutoReplySafetyGuard _guard;
    private readonly Channel<DataFrame> _rxQueue;
    private readonly Channel<ScheduledReply> _sendQueue;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _matcherTask;
    private readonly Task _senderTask;

    private CompiledAutoReplyRule[] _compiledRules = [];
    private IPortSession? _session;
    private CancellationTokenSource _armCts = new();
    private volatile bool _isEnabledFast;
    private bool _isEnabled;
    private long _repliesSent;
    private long _suppressedReplies;
    private string? _lastRuleName;
    private DateTimeOffset? _lastReplyUtc;
    private int _pendingDelayedCount;
    private bool _disposed;

    public AutoReplyTap()
        : this(ruleStore: null, timeProvider: null)
    {
    }

    public AutoReplyTap(IAutoReplyRuleStore ruleStore)
        : this(ruleStore ?? throw new ArgumentNullException(nameof(ruleStore)), timeProvider: null)
    {
    }

    internal AutoReplyTap(IAutoReplyRuleStore? ruleStore, TimeProvider? timeProvider)
    {
        _ruleStore = ruleStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _guard = new AutoReplySafetyGuard(_timeProvider);

        _rxQueue = Channel.CreateBounded<DataFrame>(new BoundedChannelOptions(MaxQueuedRxFrames)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });

        _sendQueue = Channel.CreateBounded<ScheduledReply>(new BoundedChannelOptions(MaxQueuedReplies)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });

        if (_ruleStore is not null)
        {
            _ruleStore.Changed += OnRuleStoreChanged;
            SetRules(_ruleStore.GetAll());
        }

        _matcherTask = Task.Run(() => ProcessRxQueueAsync(_disposeCts.Token));
        _senderTask = Task.Run(() => ProcessSendQueueAsync(_disposeCts.Token));
    }

    public string Id => TapId;

    public bool IsEnabled
    {
        get
        {
            lock (_stateLock)
            {
                return _isEnabled;
            }
        }

        set => SetEnabledCore(value);
    }

    public AutoReplyStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return BuildStatusLocked();
            }
        }
    }

    public event EventHandler<AutoReplyStatus>? StatusChanged;

    public void Attach(IPortSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        IPortSession? previous;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            previous = _session;
            _session = session;
        }

        if (previous is not null && !ReferenceEquals(previous, session))
        {
            previous.StateChanged -= OnSessionStateChanged;
        }

        if (!ReferenceEquals(previous, session))
        {
            session.StateChanged += OnSessionStateChanged;
        }
    }

    public void Detach()
    {
        IPortSession? previous;
        CancellationTokenSource? oldArmCts;
        AutoReplyStatus? statusToRaise = null;

        lock (_stateLock)
        {
            previous = _session;
            _session = null;
            _guard.ClearRecentSent();
            oldArmCts = RotateArmCtsLocked();

            if (_isEnabled)
            {
                _isEnabled = false;
                _isEnabledFast = false;
                statusToRaise = BuildStatusLocked();
            }
        }

        if (previous is not null)
        {
            previous.StateChanged -= OnSessionStateChanged;
        }

        CancelAndDisposeSafely(oldArmCts);
        DrainQueues();

        if (statusToRaise is { } status)
        {
            StatusChanged?.Invoke(this, status);
        }
    }

    public void SetRules(IReadOnlyList<AutoReplyRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var compiled = new CompiledAutoReplyRule[rules.Count];
        for (var i = 0; i < rules.Count; i++)
        {
            compiled[i] = CompiledAutoReplyRule.Compile(rules[i]);
        }

        lock (_stateLock)
        {
            _compiledRules = compiled;
            _guard.PruneRemovedRules(compiled);
        }
    }

    public void ResetCounters()
    {
        AutoReplyStatus status;
        lock (_stateLock)
        {
            _guard.Reset();
            _repliesSent = 0;
            _suppressedReplies = 0;
            _lastRuleName = null;
            _lastReplyUtc = null;
            status = BuildStatusLocked();
        }

        StatusChanged?.Invoke(this, status);
    }

    public void OnFrame(in DataFrame frame)
    {
        // Fast-path: zero lock and zero allocation while disarmed.
        if (!_isEnabledFast)
        {
            return;
        }

        if (frame.Direction == FrameDirection.Tx)
        {
            lock (_stateLock)
            {
                if (_isEnabled && !_disposed)
                {
                    _guard.RecordSent(frame.Payload, _timeProvider.GetTimestamp());
                }
            }

            return;
        }

        if (frame.Direction != FrameDirection.Rx)
        {
            return;
        }

        // O(1) non-blocking handoff so matching/regex never stalls PortSession or FileRecorderTap.
        _rxQueue.Writer.TryWrite(frame);
    }

    public async ValueTask DisposeAsync()
    {
        IPortSession? session;
        CancellationTokenSource? armCts;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isEnabled = false;
            _isEnabledFast = false;
            session = _session;
            _session = null;
            armCts = _armCts;
        }

        if (session is not null)
        {
            session.StateChanged -= OnSessionStateChanged;
        }

        if (_ruleStore is not null)
        {
            _ruleStore.Changed -= OnRuleStoreChanged;
        }

        _rxQueue.Writer.TryComplete();
        _sendQueue.Writer.TryComplete();
        CancelSafely(armCts);
        CancelSafely(_disposeCts);

        try
        {
            await Task.WhenAll(_matcherTask, _senderTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose.
        }

        armCts.Dispose();
        _disposeCts.Dispose();
    }

    private void SetEnabledCore(bool value)
    {
        var changed = false;
        CancellationTokenSource? oldArmCts = null;
        AutoReplyStatus status;

        lock (_stateLock)
        {
            if (_disposed && value)
            {
                return;
            }

            if (_isEnabled != value)
            {
                _isEnabled = value;
                _isEnabledFast = value;
                changed = true;

                if (!value)
                {
                    oldArmCts = RotateArmCtsLocked();
                }
            }

            status = BuildStatusLocked();
        }

        if (!changed)
        {
            return;
        }

        if (!value)
        {
            CancelAndDisposeSafely(oldArmCts);
            DrainQueues();
        }

        StatusChanged?.Invoke(this, status);
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        if (e.NewState != SessionState.Connected)
        {
            // Safety contract: never stay armed across disconnects or auto-reconnects.
            SetEnabledCore(false);
        }
    }

    private async Task ProcessRxQueueAsync(CancellationToken ct)
    {
        var matched = new List<AutoReplyRule>(4);
        try
        {
            await foreach (var frame in _rxQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                CompiledAutoReplyRule[] rules;
                CancellationToken armToken;

                lock (_stateLock)
                {
                    if (!_isEnabled || _disposed || _compiledRules.Length == 0)
                    {
                        continue;
                    }

                    rules = _compiledRules;
                    armToken = _armCts.Token;
                }

                matched.Clear();
                var decodeCache = new FrameDecodeCache();
                var payloadSpan = frame.Payload.Span;

                for (var i = 0; i < rules.Length; i++)
                {
                    var compiled = rules[i];
                    if (compiled.Rule.IsEnabled && compiled.Matches(payloadSpan, ref decodeCache))
                    {
                        matched.Add(compiled.Rule);
                    }
                }

                if (matched.Count == 0)
                {
                    continue;
                }

                var nowTicks = _timeProvider.GetTimestamp();
                AutoReplyStatus? echoSuppressedStatus = null;

                lock (_stateLock)
                {
                    if (!_isEnabled || _disposed || armToken.IsCancellationRequested)
                    {
                        continue;
                    }

                    if (_guard.IsRecentEcho(payloadSpan, nowTicks))
                    {
                        _suppressedReplies++;
                        echoSuppressedStatus = BuildStatusLocked();
                    }
                }

                if (echoSuppressedStatus is { } suppressed)
                {
                    StatusChanged?.Invoke(this, suppressed);
                    continue;
                }

                for (var i = 0; i < matched.Count; i++)
                {
                    TryReserveAndSchedule(matched[i], nowTicks, armToken);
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

    private void TryReserveAndSchedule(AutoReplyRule rule, long nowTicks, CancellationToken armToken)
    {
        var reserved = false;
        long counterGeneration = 0;
        AutoReplyStatus? rejectedStatus = null;

        lock (_stateLock)
        {
            if (!_isEnabled || _disposed || armToken.IsCancellationRequested)
            {
                return;
            }

            if (_session is null || _session.State != SessionState.Connected)
            {
                return;
            }

            if (_guard.TryReserve(rule, nowTicks, out counterGeneration))
            {
                reserved = true;
            }
            else
            {
                _suppressedReplies++;
                rejectedStatus = BuildStatusLocked();
            }
        }

        if (!reserved)
        {
            if (rejectedStatus is { } status)
            {
                StatusChanged?.Invoke(this, status);
            }

            return;
        }

        var scheduled = new ScheduledReply(rule, counterGeneration, armToken);
        if (rule.DelayMs <= 0)
        {
            if (!_sendQueue.Writer.TryWrite(scheduled))
            {
                RefundReservationAndSuppress(rule.Id, counterGeneration);
            }

            return;
        }

        if (Interlocked.Increment(ref _pendingDelayedCount) > MaxPendingDelayed)
        {
            Interlocked.Decrement(ref _pendingDelayedCount);
            RefundReservationAndSuppress(rule.Id, counterGeneration);
            return;
        }

        _ = ScheduleDelayedEnqueueAsync(scheduled, rule.DelayMs);
    }

    private async Task ScheduleDelayedEnqueueAsync(ScheduledReply scheduled, int delayMs)
    {
        try
        {
            if (scheduled.ArmToken.IsCancellationRequested || _disposeCts.IsCancellationRequested)
            {
                RefundReservation(scheduled.Rule.Id, scheduled.CounterGeneration);
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                scheduled.ArmToken,
                _disposeCts.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _timeProvider, linkedCts.Token)
                .ConfigureAwait(false);

            if (scheduled.ArmToken.IsCancellationRequested || _disposeCts.IsCancellationRequested)
            {
                RefundReservation(scheduled.Rule.Id, scheduled.CounterGeneration);
                return;
            }

            if (!_sendQueue.Writer.TryWrite(scheduled))
            {
                RefundReservationAndSuppress(scheduled.Rule.Id, scheduled.CounterGeneration);
            }
        }
        catch (OperationCanceledException)
        {
            RefundReservation(scheduled.Rule.Id, scheduled.CounterGeneration);
        }
        catch (ObjectDisposedException)
        {
            RefundReservation(scheduled.Rule.Id, scheduled.CounterGeneration);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingDelayedCount);
        }
    }

    private async Task ProcessSendQueueAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var pending in _sendQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await ProcessReplyAsync(pending, ct).ConfigureAwait(false);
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

    private async Task ProcessReplyAsync(ScheduledReply pending, CancellationToken ct)
    {
        var rule = pending.Rule;
        if (pending.ArmToken.IsCancellationRequested)
        {
            RefundReservation(rule.Id, pending.CounterGeneration);
            return;
        }

        IPortSession? session;
        lock (_stateLock)
        {
            if (!_isEnabled || _disposed || pending.ArmToken.IsCancellationRequested)
            {
                _guard.RefundReservation(rule.Id, pending.CounterGeneration);
                return;
            }

            session = _session;
        }

        if (session is null || session.State != SessionState.Connected)
        {
            RefundReservation(rule.Id, pending.CounterGeneration);
            return;
        }

        try
        {
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(pending.ArmToken, ct);
            await session.SendAsync(rule.ToSendRequest(), sendCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SerialTransportException
            or OperationCanceledException
            or InvalidOperationException
            or ObjectDisposedException
            or ArgumentException)
        {
            RefundReservation(rule.Id, pending.CounterGeneration);
            return;
        }

        AutoReplyStatus status;
        lock (_stateLock)
        {
            _repliesSent++;
            _lastRuleName = string.IsNullOrWhiteSpace(rule.Name) ? rule.MatchPattern : rule.Name;
            _lastReplyUtc = _timeProvider.GetUtcNow();
            status = BuildStatusLocked();
        }

        StatusChanged?.Invoke(this, status);
    }

    private void RefundReservation(string ruleId, long counterGeneration)
    {
        lock (_stateLock)
        {
            _guard.RefundReservation(ruleId, counterGeneration);
        }
    }

    private void RefundReservationAndSuppress(string ruleId, long counterGeneration)
    {
        AutoReplyStatus status;
        lock (_stateLock)
        {
            _guard.RefundReservation(ruleId, counterGeneration);
            _suppressedReplies++;
            status = BuildStatusLocked();
        }

        StatusChanged?.Invoke(this, status);
    }

    private CancellationTokenSource RotateArmCtsLocked()
    {
        var previous = _armCts;
        _armCts = new CancellationTokenSource();
        return previous;
    }

    private void DrainQueues()
    {
        while (_rxQueue.Reader.TryRead(out _))
        {
        }

        while (_sendQueue.Reader.TryRead(out var pending))
        {
            RefundReservation(pending.Rule.Id, pending.CounterGeneration);
        }
    }

    private AutoReplyStatus BuildStatusLocked() =>
        new(_isEnabled, _repliesSent, _suppressedReplies, _lastRuleName, _lastReplyUtc);

    private void OnRuleStoreChanged(object? sender, EventArgs e)
    {
        if (_ruleStore is not null)
        {
            SetRules(_ruleStore.GetAll());
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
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
            // Already disposed concurrently.
        }
    }

    private static void CancelAndDisposeSafely(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        CancelSafely(cts);
        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed concurrently.
        }
    }

    private readonly record struct ScheduledReply(
        AutoReplyRule Rule,
        long CounterGeneration,
        CancellationToken ArmToken);
}
