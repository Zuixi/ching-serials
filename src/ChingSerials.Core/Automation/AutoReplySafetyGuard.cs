namespace ChingSerials.Core.Automation;

/// <summary>
/// Thread-confined (caller-locked) loop-protection state machine for <see cref="AutoReplyTap"/>:
/// recent-TX echo suppression, per-rule cooldown, <see cref="AutoReplyRule.MaxFires"/> quota
/// reservation/refund with counter-generation safety, and global sliding-window rate limiting.
/// </summary>
internal sealed class AutoReplySafetyGuard(TimeProvider timeProvider)
{
    private static readonly TimeSpan _echoSuppressWindow = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _rateWindow = TimeSpan.FromSeconds(1);
    private const int MaxRecentSent = 32;
    private const int MaxRepliesPerWindow = 50;

    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly Dictionary<string, long> _lastFireTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _fireCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<long> _enqueueTicks = new();
    private readonly Queue<RecentSend> _recentSent = new();
    private long _counterGeneration;

    public void Reset()
    {
        _counterGeneration++;
        _lastFireTicks.Clear();
        _fireCounts.Clear();
        _enqueueTicks.Clear();
        _recentSent.Clear();
    }

    public void ClearRecentSent() => _recentSent.Clear();

    public void RecordSent(ReadOnlyMemory<byte> payload, long nowTicks)
    {
        if (!payload.IsEmpty)
        {
            _recentSent.Enqueue(new RecentSend(payload, nowTicks));
            while (_recentSent.Count > MaxRecentSent)
            {
                _recentSent.Dequeue();
            }
        }

        PruneRecentSent(nowTicks);
    }

    public bool IsRecentEcho(ReadOnlySpan<byte> payload, long nowTicks)
    {
        if (_recentSent.Count == 0 || payload.IsEmpty)
        {
            return false;
        }

        PruneRecentSent(nowTicks);
        foreach (var sent in _recentSent)
        {
            if (payload.SequenceEqual(sent.Payload.Span))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryReserve(AutoReplyRule rule, long nowTicks, out long counterGeneration)
    {
        if (rule.MaxFires is int max && GetFireCount(rule.Id) >= max)
        {
            counterGeneration = 0;
            return false;
        }

        if (rule.CooldownMs > 0
            && _lastFireTicks.TryGetValue(rule.Id, out var lastTicks)
            && _timeProvider.GetElapsedTime(lastTicks, nowTicks) < TimeSpan.FromMilliseconds(rule.CooldownMs))
        {
            counterGeneration = 0;
            return false;
        }

        PruneRateWindow(nowTicks);
        if (_enqueueTicks.Count >= MaxRepliesPerWindow)
        {
            counterGeneration = 0;
            return false;
        }

        _lastFireTicks[rule.Id] = nowTicks;
        _fireCounts[rule.Id] = GetFireCount(rule.Id) + 1;
        _enqueueTicks.Enqueue(nowTicks);
        counterGeneration = _counterGeneration;
        return true;
    }

    public void RefundReservation(string ruleId, long counterGeneration)
    {
        if (_counterGeneration != counterGeneration)
        {
            return;
        }

        if (_fireCounts.TryGetValue(ruleId, out var count) && count > 0)
        {
            _fireCounts[ruleId] = count - 1;
        }
    }

    public void PruneRemovedRules(CompiledAutoReplyRule[] rules)
    {
        if (_lastFireTicks.Count == 0 && _fireCounts.Count == 0)
        {
            return;
        }

        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rules.Length; i++)
        {
            active.Add(rules[i].Rule.Id);
        }

        PruneMap(_lastFireTicks, active);
        PruneMap(_fireCounts, active);
    }

    private int GetFireCount(string ruleId) =>
        _fireCounts.TryGetValue(ruleId, out var count) ? count : 0;

    private void PruneRateWindow(long nowTicks)
    {
        while (_enqueueTicks.Count > 0 && _timeProvider.GetElapsedTime(_enqueueTicks.Peek(), nowTicks) > _rateWindow)
        {
            _enqueueTicks.Dequeue();
        }
    }

    private void PruneRecentSent(long nowTicks)
    {
        while (_recentSent.Count > 0 && _timeProvider.GetElapsedTime(_recentSent.Peek().AtTicks, nowTicks) > _echoSuppressWindow)
        {
            _recentSent.Dequeue();
        }
    }

    private static void PruneMap<TValue>(Dictionary<string, TValue> map, HashSet<string> active)
    {
        List<string>? stale = null;
        foreach (var key in map.Keys)
        {
            if (!active.Contains(key))
            {
                (stale ??= []).Add(key);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var key in stale)
        {
            map.Remove(key);
        }
    }

    private readonly record struct RecentSend(ReadOnlyMemory<byte> Payload, long AtTicks);
}
