using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class AutoReplyTapTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static DataFrame Rx(string text, long seq = 1) =>
        new(seq, DateTimeOffset.UtcNow, FrameDirection.Rx, Utf8(text));

    private static DataFrame Tx(string text, long seq = 1) =>
        new(seq, DateTimeOffset.UtcNow, FrameDirection.Tx, Utf8(text));

    private static AutoReplyRule Rule(
        string pattern = "PING",
        string reply = "PONG",
        int delayMs = 0,
        int cooldownMs = 0,
        int? maxFires = null,
        string id = "r-1",
        string name = "Rule") =>
        new(id, name, pattern, ReplyPayload: reply, DelayMs: delayMs, CooldownMs: cooldownMs, MaxFires: maxFires);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("Timed out waiting for condition.");
    }

    [Fact]
    public async Task DisabledByDefault_IgnoresFrames()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule()]);

        Assert.False(tap.IsEnabled);

        tap.OnFrame(Rx("PING"));
        await Task.Delay(50);

        Assert.Empty(session.Sent);
        Assert.Equal(0, tap.Status.RepliesSent);
    }

    [Fact]
    public async Task EnabledMatchingRule_SendsReply()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule()]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("PING"));

        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);
        var request = Assert.Single(session.Sent);
        Assert.Equal("PONG", request.RawInput);
        Assert.Equal("Rule", tap.Status.LastRuleName);
        Assert.Equal(clock.GetUtcNow(), tap.Status.LastReplyUtc);
    }

    [Fact]
    public async Task NonMatchingFrame_DoesNotReply()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule()]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("HELLO"));
        await Task.Delay(50);

        Assert.Empty(session.Sent);
        Assert.Equal(0, tap.Status.SuppressedReplies);
    }

    [Fact]
    public async Task EchoOfSentPayload_IsSuppressedWithinWindow_AndAllowedAfterWindow()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(pattern: "PONG", reply: "PING")]);
        tap.IsEnabled = true;

        // Device echoes outbound bytes back within 500 ms -> suppressed.
        tap.OnFrame(Tx("PONG", 1));
        tap.OnFrame(Rx("PONG", 2));
        await WaitUntilAsync(() => tap.Status.SuppressedReplies == 1);
        Assert.Empty(session.Sent);

        // Advance past the 500 ms echo window -> identical RX is now allowed.
        clock.Advance(TimeSpan.FromMilliseconds(501));
        tap.OnFrame(Rx("PONG", 3));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);
        Assert.Equal("PING", Assert.Single(session.Sent).RawInput);
    }

    [Fact]
    public async Task UnrelatedTxEcho_DoesNotIncrementSuppressedReplies()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(pattern: "TRIGGER", reply: "ACK")]);
        tap.IsEnabled = true;

        // User sends a manual command that does not match any auto-reply rule and the device echoes it.
        tap.OnFrame(Tx("AT+INFO", 1));
        tap.OnFrame(Rx("AT+INFO", 2));
        // Follow with a real matching frame so we know the RX queue has drained past seq 2.
        tap.OnFrame(Rx("TRIGGER", 3));

        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);
        Assert.Equal(0, tap.Status.SuppressedReplies);
    }

    [Fact]
    public async Task PerRuleCooldown_ThrottlesAndRecoversDeterministically()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(cooldownMs: 2000)]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("PING", 1));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);

        clock.Advance(TimeSpan.FromMilliseconds(1500));
        tap.OnFrame(Rx("PING", 2));
        await WaitUntilAsync(() => tap.Status.SuppressedReplies == 1);
        Assert.Single(session.Sent);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        tap.OnFrame(Rx("PING", 3));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 2);
        Assert.Equal(2, session.Sent.Length);
    }

    [Fact]
    public async Task MaxFires_CapsLifetimeReplies_AndRefundsOnSendFailure()
    {
        var failFirst = true;
        var session = new FakeSession
        {
            SendHandler = req =>
            {
                if (failFirst)
                {
                    failFirst = false;
                    throw new SerialTransportException(SerialErrorKind.WriteFailed, "Simulated write failure");
                }

                return Task.CompletedTask;
            },
        };
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(maxFires: 1)]);
        tap.IsEnabled = true;

        // First trigger fails during SendAsync -> quota must be refunded.
        tap.OnFrame(Rx("PING", 1));
        await WaitUntilAsync(() => !failFirst);
        // Yield briefly so ProcessReplyAsync completes refunding.
        await Task.Delay(30);
        Assert.Equal(0, tap.Status.RepliesSent);

        // Second trigger must succeed because quota was refunded.
        tap.OnFrame(Rx("PING", 2));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);

        // Third trigger hits the cap and is suppressed.
        tap.OnFrame(Rx("PING", 3));
        await WaitUntilAsync(() => tap.Status.SuppressedReplies == 1);
        Assert.Single(session.Sent);
    }

    [Fact]
    public async Task DelayMs_SchedulesIndependentlyWithoutHeadOfLineBlocking()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([
            Rule(pattern: "SLOW", reply: "SLOW_ACK", delayMs: 5000, id: "r-slow", name: "Slow"),
            Rule(pattern: "FAST", reply: "FAST_ACK", delayMs: 0, id: "r-fast", name: "Fast"),
        ]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("SLOW", 1));
        await WaitUntilAsync(() => clock.ActiveTimerCount == 1);

        // Immediate rule must fire immediately even while the 5000 ms delayed rule is pending.
        tap.OnFrame(Rx("FAST", 2));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);
        Assert.Equal("FAST_ACK", Assert.Single(session.Sent).RawInput);

        // Advancing 4999 ms must not fire the delayed rule yet.
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        await Task.Delay(30);
        Assert.Equal(1, tap.Status.RepliesSent);

        // Advancing the final 1 ms triggers the delayed rule.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 2);
        Assert.Equal(["FAST_ACK", "SLOW_ACK"], session.Sent.Select(r => r.RawInput).ToArray());
    }

    [Fact]
    public async Task DisarmingMidDelay_CancelsGhostReplyAndRefundsMaxFires()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(pattern: "PING", reply: "PONG", delayMs: 3000, maxFires: 1)]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("PING", 1));
        await WaitUntilAsync(() => clock.ActiveTimerCount == 1);

        // Disarm while delay is in flight.
        tap.IsEnabled = false;
        clock.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(30);
        Assert.Empty(session.Sent);
        Assert.Equal(0, tap.Status.RepliesSent);

        // Re-arm and trigger again: MaxFires (1) was refunded so it must still fire.
        tap.IsEnabled = true;
        tap.OnFrame(Rx("PING", 2));
        await WaitUntilAsync(() => clock.ActiveTimerCount == 1);
        clock.Advance(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);
        Assert.Equal("PONG", Assert.Single(session.Sent).RawInput);
    }

    [Theory]
    [InlineData(SessionState.Disconnected)]
    [InlineData(SessionState.Reconnecting)]
    public async Task LeavingConnectedState_AutoDisarmsAndCancelsPendingDelay(SessionState nextState)
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(pattern: "PING", reply: "PONG", delayMs: 2000)]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("PING", 1));
        await WaitUntilAsync(() => clock.ActiveTimerCount == 1);

        session.SetState(nextState);

        Assert.False(tap.IsEnabled);
        Assert.False(tap.Status.IsEnabled);

        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        Assert.Empty(session.Sent);
    }

    [Fact]
    public async Task GlobalRateLimit_CapsAt50PerSecondAndRecoversNextSecond()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(pattern: "GO", reply: "OK", cooldownMs: 0)]);
        tap.IsEnabled = true;

        for (var i = 1; i <= 60; i++)
        {
            tap.OnFrame(Rx($"GO-{i}", i));
        }

        await WaitUntilAsync(() => tap.Status.RepliesSent == 50 && tap.Status.SuppressedReplies == 10);
        Assert.Equal(50, session.Sent.Length);

        // Advance past the 1-second sliding window -> replies resume.
        clock.Advance(TimeSpan.FromMilliseconds(1001));
        tap.OnFrame(Rx("GO-61", 61));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 51);
        Assert.Equal(51, session.Sent.Length);
    }

    [Fact]
    public async Task Detach_StopsRepliesAndDisarms()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule()]);
        tap.IsEnabled = true;
        tap.Detach();

        Assert.False(tap.IsEnabled);
        tap.OnFrame(Rx("PING"));
        await Task.Delay(50);

        Assert.Empty(session.Sent);
    }

    [Fact]
    public async Task DisabledRule_IsIgnored()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule() with { IsEnabled = false }]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("PING"));
        await Task.Delay(50);

        Assert.Empty(session.Sent);
    }

    [Fact]
    public async Task ResetCounters_ClearsStatusAndFireCaps()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(maxFires: 1)]);
        tap.IsEnabled = true;

        tap.OnFrame(Rx("PING", 1));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);

        tap.ResetCounters();
        Assert.Equal(0, tap.Status.RepliesSent);
        Assert.Equal(0, tap.Status.SuppressedReplies);
        Assert.Null(tap.Status.LastRuleName);
        Assert.Null(tap.Status.LastReplyUtc);

        // Fire cap reset -> rule can fire once more.
        tap.OnFrame(Rx("PING", 2));
        await WaitUntilAsync(() => tap.Status.RepliesSent == 1);
    }

    [Fact]
    public async Task RuleStoreIntegration_ReloadsCompiledRulesOnStoreChanged()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            File.WriteAllText(Path.Combine(tempRoot, "portable.txt"), string.Empty);
            var store = new AutoReplyRuleStore(new StoragePaths(tempRoot, tempRoot), new AtomicJsonStore());
            var session = new FakeSession();
            var clock = new ManualTimeProvider();

            await using var tap = new AutoReplyTap(store, clock);
            tap.Attach(session);
            tap.IsEnabled = true;

            await store.UpsertAsync(Rule(pattern: "HELLO", reply: "WORLD"));

            tap.OnFrame(Rx("HELLO", 1));
            await WaitUntilAsync(() => tap.Status.RepliesSent == 1);
            Assert.Equal("WORLD", Assert.Single(session.Sent).RawInput);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HighThroughputBurst_OnFrameReturnsImmediatelyWithoutBlocking()
    {
        var session = new FakeSession();
        var clock = new ManualTimeProvider();
        await using var tap = new AutoReplyTap(null, clock);
        tap.Attach(session);
        tap.SetRules([Rule(pattern: @"^FRAME-\d+$", reply: "OK") with { MatchMode = AutoReplyMatchMode.Regex }]);
        tap.IsEnabled = true;

        var sw = Stopwatch.StartNew();
        for (var i = 1; i <= 500; i++)
        {
            tap.OnFrame(Rx($"FRAME-{i}", i));
        }

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"OnFrame burst took {sw.ElapsedMilliseconds}ms; expected non-blocking handoff.");
        await WaitUntilAsync(() => tap.Status.RepliesSent == 50);
    }

    private sealed class FakeSession : IPortSession
    {
        public ConcurrentQueue<SendRequest> SentQueue { get; } = new();

        public Func<SendRequest, Task>? SendHandler { get; set; }

        public SendRequest[] Sent => SentQueue.ToArray();

        public SessionState State { get; set; } = SessionState.Connected;

        public PortDescriptor? CurrentPort => null;

        public SerialConfig CurrentConfig => new();

        public FramingOptions FramingOptions => new();

        public PinSignals CurrentPins => new();

        public IRawFrameStore Frames => throw new NotSupportedException();

        public TrafficSnapshot Traffic => throw new NotSupportedException();

        public bool AutoReconnectEnabled { get; set; }

        public Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

        public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

        public event EventHandler<SessionErrorEventArgs>? ErrorOccurred { add { } remove { } }

        public event EventHandler<PinSignals>? PinChanged { add { } remove { } }

        public void SetState(SessionState next)
        {
            var prev = State;
            State = next;
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs(prev, next, null));
        }

        public Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task SendAsync(SendRequest request, CancellationToken ct = default)
        {
            if (SendHandler is not null)
            {
                await SendHandler(request).ConfigureAwait(false);
            }

            SentQueue.Enqueue(request);
        }

        public async Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default)
        {
            await SendAsync(request, ct).ConfigureAwait(false);
            var bytes = request.RawInput.Length;
            return new SendOutcome(SentQueue.Count, bytes);
        }

        public Task<SendOutcome> SendRawWithResultAsync(
            ReadOnlyMemory<byte> payload,
            FrameOrigin origin = FrameOrigin.User,
            CancellationToken ct = default) =>
            Task.FromResult(new SendOutcome(0, payload.Length));

        public void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown)
        {
        }

        public Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default) => Task.CompletedTask;

        public void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode)
        {
        }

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
        }

        public void DetachTap(string tapId)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Minimal deterministic <see cref="TimeProvider"/> for zero-sleep unit testing of monotonic
    /// cooldowns, sliding windows, echo expiration, and <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/>.
    /// </summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int ActiveTimerCount
        {
            get
            {
                lock (_lock)
                {
                    var count = 0;
                    for (var i = 0; i < _timers.Count; i++)
                    {
                        if (_timers[i].IsArmed)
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
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override long GetTimestamp()
        {
            lock (_lock)
            {
                return _utcNow.Ticks;
            }
        }

        public void Advance(TimeSpan delta)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);

            List<(TimerCallback Callback, object? State)>? due = null;
            lock (_lock)
            {
                _utcNow += delta;
                var nowTicks = _utcNow.Ticks;

                for (var i = 0; i < _timers.Count; i++)
                {
                    var timer = _timers[i];
                    if (timer.IsArmed && timer.DueAtTicks <= nowTicks)
                    {
                        due ??= [];
                        due.Add((timer.Callback, timer.State));
                        if (timer.PeriodTicks > 0)
                        {
                            timer.DueAtTicks = nowTicks + timer.PeriodTicks;
                        }
                        else
                        {
                            timer.IsArmed = false;
                        }
                    }
                }
            }

            if (due is not null)
            {
                foreach (var (callback, state) in due)
                {
                    callback(state);
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        private void RemoveTimer(ManualTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public TimerCallback Callback { get; } = callback;

            public object? State { get; } = state;

            public bool IsArmed { get; set; }

            public long DueAtTicks { get; set; }

            public long PeriodTicks { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var fireImmediately = false;
                lock (owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        IsArmed = false;
                        return true;
                    }

                    PeriodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero
                        ? 0
                        : period.Ticks;

                    if (dueTime <= TimeSpan.Zero)
                    {
                        IsArmed = PeriodTicks > 0;
                        DueAtTicks = owner._utcNow.Ticks + PeriodTicks;
                        fireImmediately = true;
                    }
                    else
                    {
                        IsArmed = true;
                        DueAtTicks = owner._utcNow.Ticks + dueTime.Ticks;
                    }
                }

                if (fireImmediately)
                {
                    ThreadPool.QueueUserWorkItem(_ => Callback(State));
                }

                return true;
            }

            public void Dispose()
            {
                lock (owner._lock)
                {
                    _disposed = true;
                    IsArmed = false;
                }

                owner.RemoveTimer(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
