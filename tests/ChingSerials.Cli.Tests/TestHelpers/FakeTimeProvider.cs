namespace ChingSerials.Cli.Tests.TestHelpers;

internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset? startUtc = null)
    {
        _utcNow = startUtc ?? new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return _utcNow.UtcTicks;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new FakeTimer(this, callback, state);
        lock (_lock)
        {
            _timers.Add(timer);
            timer.UpdateScheduleLocked(_utcNow, dueTime, period);
        }

        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);

        DateTimeOffset target;
        lock (_lock)
        {
            target = _utcNow + delta;
        }

        while (true)
        {
            FakeTimer? nextDue = null;
            DateTimeOffset nextTime = default;

            lock (_lock)
            {
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    var candidate = _timers[i];
                    if (candidate.IsDisposed)
                    {
                        _timers.RemoveAt(i);
                        continue;
                    }

                    if (candidate.NextFireUtc is { } fireAt && fireAt <= target)
                    {
                        if (nextDue is null || fireAt < nextTime)
                        {
                            nextDue = candidate;
                            nextTime = fireAt;
                        }
                    }
                }

                if (nextDue is null)
                {
                    _utcNow = target;
                    return;
                }

                _utcNow = nextTime;
                nextDue.OnFiringLocked(_utcNow);
            }

            nextDue.InvokeCallback();
        }
    }

    private void RemoveTimer(FakeTimer timer)
    {
        lock (_lock)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class FakeTimer : ITimer
    {
        private readonly FakeTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public bool IsDisposed { get; private set; }

        public DateTimeOffset? NextFireUtc { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._lock)
            {
                if (IsDisposed)
                {
                    return false;
                }

                UpdateScheduleLocked(_owner._utcNow, dueTime, period);
                return true;
            }
        }

        public void UpdateScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            NextFireUtc = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
        }

        public void OnFiringLocked(DateTimeOffset now)
        {
            NextFireUtc = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                ? null
                : now + _period;
        }

        public void InvokeCallback() => _callback(_state);

        public void Dispose()
        {
            lock (_owner._lock)
            {
                if (IsDisposed)
                {
                    return;
                }

                IsDisposed = true;
                NextFireUtc = null;
            }

            _owner.RemoveTimer(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
