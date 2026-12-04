using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

/// <summary>
/// Zero-hardware <see cref="IPortSession"/> double shared by the forwarding tests. It records raw
/// sends, allows exception/delay injection, and fans emitted frames into attached taps directly.
/// </summary>
internal sealed class ForwardingFakeSession : IPortSession
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ISessionTap> _taps = new(StringComparer.Ordinal);
    private readonly List<SendRawCall> _rawSends = [];
    private readonly List<SessionStateChangedEventArgs> _stateChanges = [];

    private SessionState _state = SessionState.Connected;

    public Func<ReadOnlyMemory<byte>, CancellationToken, Task>? SendRawHandler { get; set; }

    public Exception? SendRawException { get; set; }

    public TimeSpan SendRawDelay { get; set; }

    public TimeProvider SessionTimeProvider { get; set; } = TimeProvider.System;

    public int DisposeCount => _disposeCount;

    public bool IsDisposed => _disposeCount > 0;

    public SessionState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public PortDescriptor? CurrentPort => null;

    public SerialConfig CurrentConfig { get; set; } = new();

    public FramingOptions FramingOptions { get; set; } = new();

    public PinSignals CurrentPins => default;

    public IRawFrameStore Frames => throw new NotSupportedException();

    public TrafficSnapshot Traffic => default;

    public bool AutoReconnectEnabled { get; set; }

    public Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public event EventHandler<PinSignals>? PinChanged;

    public IReadOnlyList<SendRawCall> RawSends
    {
        get
        {
            lock (_gate)
            {
                return [.. _rawSends];
            }
        }
    }

    public IReadOnlyList<SessionStateChangedEventArgs> StateChanges
    {
        get
        {
            lock (_gate)
            {
                return [.. _stateChanges];
            }
        }
    }

    public IReadOnlyList<string> AttachedTapIds
    {
        get
        {
            lock (_gate)
            {
                return [.. _taps.Keys];
            }
        }
    }

    public void RaiseStateChanged(SessionState newState, int reconnectAttempt = 0)
    {
        SessionStateChangedEventArgs args;
        lock (_gate)
        {
            var previous = _state;
            _state = newState;
            args = new SessionStateChangedEventArgs(previous, newState, port: null, reconnectAttempt);
            _stateChanges.Add(args);
        }

        StateChanged?.Invoke(this, args);
    }

    public void RaiseError(SerialErrorKind kind, string? detail = null) =>
        ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(kind, detail));

    public void RaisePinChanged(PinSignals pins) => PinChanged?.Invoke(this, pins);

    /// <summary>Fans a frame into every currently attached tap, exactly like the real session.</summary>
    public void EmitFrame(DataFrame frame)
    {
        ISessionTap[] taps;
        lock (_gate)
        {
            taps = [.. _taps.Values];
        }

        foreach (var tap in taps)
        {
            tap.OnFrame(in frame);
        }
    }

    public Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default)
    {
        CurrentConfig = config;
        RaiseStateChanged(SessionState.Connected);
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        RaiseStateChanged(SessionState.Disconnected);
        return Task.CompletedTask;
    }

    public Task SendAsync(SendRequest request, CancellationToken ct = default) => Task.CompletedTask;

    public Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default) =>
        Task.FromResult(new SendOutcome(0, request.RawInput?.Length ?? 0));

    public async Task<SendOutcome> SendRawWithResultAsync(
        ReadOnlyMemory<byte> payload,
        FrameOrigin origin = FrameOrigin.User,
        CancellationToken ct = default)
    {
        await SendRawAsync(payload, ct).ConfigureAwait(false);
        return new SendOutcome(0, payload.Length);
    }

    public void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown)
    {
    }

    public async Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _rawSends.Add(new SendRawCall(payload.ToArray(), ct));
        }

        if (SendRawDelay > TimeSpan.Zero)
        {
            await Task.Delay(SendRawDelay, SessionTimeProvider, ct).ConfigureAwait(false);
        }

        if (SendRawHandler is not null)
        {
            await SendRawHandler(payload, ct).ConfigureAwait(false);
        }

        if (SendRawException is not null)
        {
            throw SendRawException;
        }
    }

    public void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode) => FramingOptions = options;

    public void SetDtr(bool enabled)
    {
    }

    public void SetRts(bool enabled)
    {
    }

    public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) => Task.CompletedTask;

    public void ClearFrames()
    {
    }

    public void ResetCounters()
    {
    }

    public void AttachTap(ISessionTap tap)
    {
        ArgumentNullException.ThrowIfNull(tap);
        lock (_gate)
        {
            _taps[tap.Id] = tap;
        }
    }

    public void DetachTap(string tapId)
    {
        lock (_gate)
        {
            _taps.Remove(tapId);
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        return ValueTask.CompletedTask;
    }

    private int _disposeCount;
}

/// <summary>A recorded <see cref="IPortSession.SendRawAsync"/> call with an owned payload copy.</summary>
internal readonly record struct SendRawCall(byte[] Payload, CancellationToken CancellationToken);

/// <summary>
/// Deterministic <see cref="TimeProvider"/> that advances only through explicit <see cref="Advance"/>
/// calls. Timer callbacks fire synchronously on the advancing thread, so tests never sleep. Tracks
/// total callback fires so idle behavior can be asserted as exactly zero.
/// </summary>
internal sealed class ForwardingManualTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];

    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long _totalTimerFires;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Total number of timer callbacks fired across all timers.</summary>
    public long TotalTimerFires => Interlocked.Read(ref _totalTimerFires);

    public int ActiveTimerCount
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var timer in _timers)
                {
                    if (timer.IsArmed)
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _now.UtcTicks;
        }
    }

    /// <summary>Advances the clock, firing every timer callback whose due time is reached.</summary>
    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), delta, "Time only moves forward.");
        }

        long targetUtcTicks;
        lock (_gate)
        {
            targetUtcTicks = _now.UtcTicks + delta.Ticks;
        }

        while (true)
        {
            List<(TimerCallback Callback, object? State)>? due = null;

            lock (_gate)
            {
                var nextDueUtcTicks = long.MaxValue;
                foreach (var timer in _timers)
                {
                    if (timer.TryPeekDue(out var dueUtcTicks) && dueUtcTicks < nextDueUtcTicks)
                    {
                        nextDueUtcTicks = dueUtcTicks;
                    }
                }

                if (nextDueUtcTicks == long.MaxValue || nextDueUtcTicks > targetUtcTicks)
                {
                    _now = FromUtcTicks(targetUtcTicks);
                    return;
                }

                if (nextDueUtcTicks > _now.UtcTicks)
                {
                    _now = FromUtcTicks(nextDueUtcTicks);
                }

                foreach (var timer in _timers)
                {
                    if (timer.TryTake(_now.UtcTicks, out var callback, out var state))
                    {
                        (due ??= []).Add((callback, state));
                    }
                }
            }

            if (due is null)
            {
                continue;
            }

            foreach (var (callback, state) in due)
            {
                Interlocked.Increment(ref _totalTimerFires);
                callback(state);
            }
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);

        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    private static DateTimeOffset FromUtcTicks(long utcTicks) =>
        new(new DateTime(utcTicks, DateTimeKind.Utc));

    private sealed class ManualTimer(ForwardingManualTimeProvider owner, TimerCallback onTick, object? tickState)
        : ITimer
    {
        private bool _armed;
        private long _dueAtUtcTicks;
        private long _periodTicks;

        public bool IsArmed
        {
            get
            {
                lock (owner._gate)
                {
                    return _armed;
                }
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _armed = false;
                    return true;
                }

                _periodTicks = period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan
                    ? period.Ticks
                    : 0;
                _dueAtUtcTicks = owner._now.UtcTicks + dueTime.Ticks;
                _armed = true;
                return true;
            }
        }

        public bool TryPeekDue(out long dueUtcTicks)
        {
            lock (owner._gate)
            {
                dueUtcTicks = _dueAtUtcTicks;
                return _armed;
            }
        }

        public bool TryTake(long nowUtcTicks, out TimerCallback callback, out object? state)
        {
            // Called while the owner already holds its gate.
            callback = onTick;
            state = tickState;

            if (!_armed || _dueAtUtcTicks > nowUtcTicks)
            {
                return false;
            }

            if (_periodTicks > 0)
            {
                _dueAtUtcTicks += _periodTicks;
            }
            else
            {
                _armed = false;
            }

            return true;
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                _armed = false;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Self-checks for the shared doubles so Wave 2 does not inherit a broken test seam.</summary>
public sealed class ForwardingTestDoublesTests
{
    [Fact]
    public void FakeSession_RecordsSendsAndRaisesStateChanges()
    {
        var session = new ForwardingFakeSession();

        session.RaiseStateChanged(SessionState.Reconnecting, reconnectAttempt: 2);

        Assert.Equal(SessionState.Reconnecting, session.State);
        var change = Assert.Single(session.StateChanges);
        Assert.Equal(SessionState.Connected, change.OldState);
        Assert.Equal(SessionState.Reconnecting, change.NewState);
        Assert.Equal(2, change.ReconnectAttempt);
    }

    [Fact]
    public void FakeSession_EmitFrame_ReachesAttachedTapsOnly()
    {
        var session = new ForwardingFakeSession();
        var tap = new RecordingTap();
        session.AttachTap(tap);

        var frame = new DataFrame(
            SequenceId: 1,
            Timestamp: DateTimeOffset.UnixEpoch,
            Direction: FrameDirection.Rx,
            Payload: new byte[] { 1, 2, 3 });
        session.EmitFrame(frame);

        Assert.Single(tap.Frames);
        Assert.Equal(["recording"], session.AttachedTapIds);

        session.DetachTap(tap.Id);
        session.EmitFrame(frame);

        Assert.Single(tap.Frames);
        Assert.Empty(session.AttachedTapIds);
    }

    [Fact]
    public async Task FakeSession_InjectsSendExceptionAndTracksDisposal()
    {
        var session = new ForwardingFakeSession
        {
            SendRawException = new InvalidOperationException("boom"),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendRawAsync(new byte[] { 0xAA }, CancellationToken.None));

        Assert.Single(session.RawSends);
        Assert.Equal(new byte[] { 0xAA }, session.RawSends[0].Payload);

        await session.DisposeAsync();
        Assert.True(session.IsDisposed);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public void ManualTimeProvider_FiresOneShotTimerOnceOnAdvance()
    {
        var time = new ForwardingManualTimeProvider();
        var fired = 0;
        using var timer = time.CreateTimer(
            _ => fired++,
            state: null,
            dueTime: TimeSpan.FromMilliseconds(250),
            period: Timeout.InfiniteTimeSpan);

        time.Advance(TimeSpan.FromMilliseconds(249));
        Assert.Equal(0, fired);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, fired);
        Assert.Equal(1, time.TotalTimerFires);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    [Fact]
    public void ManualTimeProvider_FiresPeriodicTimerRepeatedly()
    {
        var time = new ForwardingManualTimeProvider();
        var fired = 0;
        using var timer = time.CreateTimer(
            _ => fired++,
            state: null,
            dueTime: TimeSpan.FromMilliseconds(100),
            period: TimeSpan.FromMilliseconds(100));

        time.Advance(TimeSpan.FromMilliseconds(350));

        Assert.Equal(3, fired);
        Assert.Equal(3, time.TotalTimerFires);
        Assert.Equal(1, time.ActiveTimerCount);
    }

    [Fact]
    public void ManualTimeProvider_NoTimersMeansZeroFires()
    {
        var time = new ForwardingManualTimeProvider();

        time.Advance(TimeSpan.FromHours(1));
        using var timer = time.CreateTimer(
            _ => throw new InvalidOperationException("disarmed timer must not fire"),
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);
        time.Advance(TimeSpan.FromHours(1));

        Assert.Equal(0, time.TotalTimerFires);
        Assert.Equal(0, time.ActiveTimerCount);
    }

    private sealed class RecordingTap : ISessionTap
    {
        public string Id => "recording";

        public bool IsEnabled { get; set; } = true;

        public List<DataFrame> Frames { get; } = [];

        public void OnFrame(in DataFrame frame) => Frames.Add(frame);
    }
}

