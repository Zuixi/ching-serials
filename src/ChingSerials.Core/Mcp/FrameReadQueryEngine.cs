using System.Globalization;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Mcp;

/// <summary>Deterministic bounds for <see cref="FrameReadQueryEngine"/> (Spec 12 §5.1/§5.3).</summary>
public sealed record FrameReadQueryLimits
{
    /// <summary>Maximum number of frames a single history scan examines.</summary>
    public int MaxScannedFrames { get; init; } = 2_500;

    /// <summary>Maximum regex CPU milliseconds a single request may consume.</summary>
    public long MaxRegexCpuMilliseconds { get; init; } = 2_000;

    /// <summary>Page size used for <see cref="IRawFrameStore.CopySince"/>.</summary>
    public int PageSize { get; init; } = 2_000;

    /// <summary>Bounded single-reader wait channel capacity.</summary>
    public int WaitChannelCapacity { get; init; } = 4_096;

    /// <summary>Raw RX byte window used for wait-pattern matching.</summary>
    public int WaitWindowBytes { get; init; } = 8_192;
}

/// <summary>
/// Per-request regex CPU accounting. A fresh instance is created for every
/// <see cref="FrameReadQueryEngine.ReadAsync"/> call so the budget is per request.
/// </summary>
public interface IRegexCpuMeter
{
    long ElapsedMilliseconds { get; }

    IDisposable Measure();
}

/// <summary>Default <see cref="IRegexCpuMeter"/> backed by <see cref="System.Diagnostics.Stopwatch"/>.</summary>
public sealed class StopwatchRegexCpuMeter : IRegexCpuMeter
{
    private long _elapsedTicks;

    public long ElapsedMilliseconds =>
        (long)System.Diagnostics.Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _elapsedTicks)).TotalMilliseconds;

    public IDisposable Measure() => new Measurement(this);

    private sealed class Measurement(StopwatchRegexCpuMeter owner) : IDisposable
    {
        private readonly long _startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

        public void Dispose() =>
            Interlocked.Add(
                ref owner._elapsedTicks,
                Math.Max(0, System.Diagnostics.Stopwatch.GetTimestamp() - _startTimestamp));
    }
}

/// <summary>
/// Normative implementation of the <c>serial_read</c> scan semantics (Spec 12 §6.4): forward scans,
/// tail high-water snapshots, wait taps with settle detection, scan budgets, and bounded output.
/// </summary>
public sealed partial class FrameReadQueryEngine
{
    private readonly FrameReadQueryLimits _limits;
    private readonly Func<IRegexCpuMeter> _meterFactory;

    public FrameReadQueryEngine(
        FrameReadQueryLimits? limits = null,
        Func<IRegexCpuMeter>? regexCpuMeterFactory = null)
    {
        _limits = limits ?? new FrameReadQueryLimits();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.MaxScannedFrames, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.MaxRegexCpuMilliseconds, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.PageSize, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.WaitChannelCapacity, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.WaitWindowBytes, nameof(limits));
        _meterFactory = regexCpuMeterFactory ?? (static () => new StopwatchRegexCpuMeter());
    }

    /// <summary>Executes one <c>serial_read</c> request against the supplied session view.</summary>
    public async Task<AgentResult<McpReadResult>> ReadAsync(
        IMcpReadableSession session,
        McpReadRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);

        if (!TryCreatePlan(session, request, out var plan, out var failure))
        {
            return failure;
        }

        if (plan!.WaitTimeoutMs > 0)
        {
            return await ReadWithWaitAsync(session, plan, ct).ConfigureAwait(false);
        }

        return plan.HasSince
            ? ReadForward(session, plan)
            : ReadTail(session, plan);
    }

    private static bool TryCreatePlan(
        IMcpReadableSession session,
        McpReadRequest request,
        out ReadPlan? plan,
        out AgentResult<McpReadResult> failure)
    {
        plan = null;
        failure = default;

        if (!Enum.IsDefined(request.Direction))
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "direction is not a valid value.");
            return false;
        }

        if (!Enum.IsDefined(request.Channel))
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "channel is not a valid value.");
            return false;
        }

        if (session.Kind == McpTabKind.SerialSession && request.Channel != McpReadChannel.Both)
        {
            failure = Fail(
                McpErrorCodes.InvalidArgument,
                "channel a/b is only meaningful on a Bus Monitor tab; use channel=both for a Serial tab.");
            return false;
        }

        if (!Enum.IsDefined(request.Format) || !Enum.IsDefined(request.Encoding))
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "format or encoding is not a valid value.");
            return false;
        }

        if (request.SinceSeq is < 0)
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "since_seq must be zero or positive.");
            return false;
        }

        if (request.MaxFrames is < 1 or > 1_000)
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "max_frames must be between 1 and 1000.");
            return false;
        }

        if (request.MaxBytes is < 256 or > 65_536)
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "max_bytes must be between 256 and 65536.");
            return false;
        }

        if (request.WaitTimeoutMs is < 0 or > 30_000)
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "wait_timeout_ms must be between 0 and 30000.");
            return false;
        }

        if (request.SettleIdleMs is < 0 or > 10_000)
        {
            failure = Fail(McpErrorCodes.InvalidArgument, "settle_idle_ms must be between 0 and 10000.");
            return false;
        }

        if (!McpSafeRegex.TryCreate(request.FilterRegex, out var filter, out var filterError))
        {
            failure = Fail(
                McpErrorCodes.InvalidRegex,
                string.Create(CultureInfo.InvariantCulture, $"filter_regex is invalid: {filterError}"));
            return false;
        }

        if (!McpSafeRegex.TryCreate(request.WaitPattern, out var waitPattern, out var waitError))
        {
            failure = Fail(
                McpErrorCodes.InvalidRegex,
                string.Create(CultureInfo.InvariantCulture, $"wait_pattern is invalid: {waitError}"));
            return false;
        }

        plan = new ReadPlan(
            request.SinceSeq ?? 0,
            request.SinceSeq.HasValue,
            request.Direction,
            request.Channel,
            request.Format,
            request.Encoding,
            request.StripAnsi,
            request.MaxFrames,
            request.MaxBytes,
            request.WaitTimeoutMs,
            request.SettleIdleMs,
            waitPattern,
            filter);
        return true;
    }

    private AgentResult<McpReadResult> ReadForward(IMcpReadableSession session, ReadPlan plan)
    {
        var acc = new ReadAccumulator(_meterFactory);
        var outcome = RunForwardScan(session, plan, acc, waitWindow: null);

        if (acc.ScanBudgetExceeded && acc.Frames.Count == 0)
        {
            return ScanBudgetFailure(outcome.NextSeq);
        }

        return AgentResult<McpReadResult>.Ok(
            BuildResult(session, plan, acc, outcome.NextSeq, outcome.EvictedBefore, outcome.Cleared));
    }

    private AgentResult<McpReadResult> ReadTail(IMcpReadableSession session, ReadPlan plan)
    {
        var acc = new ReadAccumulator(_meterFactory);
        var store = session.Frames;

        // Spec 12 §6.4: snapshot highWater BEFORE CopyLatest so frames appended during the copy
        // are excluded from the tail page and returned by the next since_seq call instead.
        // Request MaxFrames (not the racy Count snapshot) so a concurrent RX burst cannot push
        // retained <= highWater frames out of the copied slice.
        var highWater = store.LatestSequenceId;
        var buffer = new List<DataFrame>();
        if (store.Count > 0)
        {
            store.CopyLatest(buffer, Math.Max(1, store.MaxFrames));
        }

        var stop = false;
        for (var i = buffer.Count - 1; i >= 0 && !stop; i--)
        {
            var frame = buffer[i];
            if (frame.SequenceId > highWater)
            {
                continue;
            }

            if (acc.ScannedFrames >= _limits.MaxScannedFrames)
            {
                acc.ScanBudgetExceeded = true;
                acc.Truncated = true;
                stop = true;
                break;
            }

            acc.ScannedFrames++;
            var formatted = FormatIfSelected(acc, plan, in frame);
            if (formatted is not null)
            {
                switch (TryAppend(acc, plan, formatted.Value))
                {
                    case AppendOutcome.FirstTruncated:
                    case AppendOutcome.CapReached:
                        stop = true;
                        break;
                    case AppendOutcome.Appended:
                    default:
                        break;
                }
            }

            if (!stop
                && acc.Meter.ElapsedMilliseconds > _limits.MaxRegexCpuMilliseconds
                && HasOlderFrame(buffer, i, highWater))
            {
                acc.ScanBudgetExceeded = true;
                acc.Truncated = true;
                stop = true;
            }
        }

        if (acc.ScanBudgetExceeded && acc.Frames.Count == 0)
        {
            return ScanBudgetFailure(highWater);
        }

        acc.Frames.Reverse();
        return AgentResult<McpReadResult>.Ok(
            BuildResult(session, plan, acc, highWater, evictedBefore: false, cleared: false));
    }

    private ForwardScanOutcome RunForwardScan(
        IMcpReadableSession session,
        ReadPlan plan,
        ReadAccumulator acc,
        ByteWindow? waitWindow)
    {
        var store = session.Frames;
        var since = plan.SinceSeq;
        var nextSeq = since;
        var lastIterated = since;
        var lastScannedSeq = since;
        var directedFrames = 0;
        var evictedBefore = since < store.OldestSequenceId - 1 && store.EvictedFrameCount > 0;
        var cleared = since < store.ClearedThroughSequenceId;
        var page = new List<DataFrame>(_limits.PageSize);
        var stop = false;

        while (!stop)
        {
            page.Clear();
            if (store.CopySince(lastIterated, page, _limits.PageSize) == 0)
            {
                break;
            }

            for (var i = 0; i < page.Count; i++)
            {
                var frame = page[i];
                if (acc.ScannedFrames >= _limits.MaxScannedFrames)
                {
                    acc.ScanBudgetExceeded = true;
                    acc.Truncated = true;
                    stop = true;
                    break;
                }

                var previousSeq = lastIterated;
                lastIterated = frame.SequenceId;
                lastScannedSeq = frame.SequenceId;
                acc.ScannedFrames++;

                if (MatchesDirection(frame.Direction, plan.Direction)
                    && MatchesChannel(frame.ChannelId, plan.Channel))
                {
                    directedFrames++;
                    waitWindow?.Append(frame.Payload.Span);
                }

                var formatted = FormatIfSelected(acc, plan, in frame);
                if (formatted is not null)
                {
                    switch (TryAppend(acc, plan, formatted.Value))
                    {
                        case AppendOutcome.Appended:
                            nextSeq = frame.SequenceId;
                            break;
                        case AppendOutcome.FirstTruncated:
                            nextSeq = frame.SequenceId;
                            stop = true;
                            break;
                        case AppendOutcome.CapReached:
                            nextSeq = previousSeq;
                            stop = true;
                            break;
                        default:
                            break;
                    }
                }
                else
                {
                    nextSeq = frame.SequenceId;
                }

                if (stop)
                {
                    break;
                }

                if (acc.Meter.ElapsedMilliseconds > _limits.MaxRegexCpuMilliseconds
                    && HasMoreFrames(store, page, i, frame.SequenceId))
                {
                    acc.ScanBudgetExceeded = true;
                    acc.Truncated = true;
                    stop = true;
                    break;
                }
            }
        }

        return new ForwardScanOutcome(nextSeq, lastScannedSeq, evictedBefore, cleared, directedFrames);
    }

    private static bool HasMoreFrames(IRawFrameStore store, List<DataFrame> page, int index, long sequenceId) =>
        index < page.Count - 1 || store.LatestSequenceId > sequenceId;

    private static bool HasOlderFrame(List<DataFrame> buffer, int index, long highWater)
    {
        for (var j = 0; j < index; j++)
        {
            if (buffer[j].SequenceId <= highWater)
            {
                return true;
            }
        }

        return false;
    }
}
