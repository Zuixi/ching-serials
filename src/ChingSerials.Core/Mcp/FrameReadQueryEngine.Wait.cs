using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Mcp;

public sealed partial class FrameReadQueryEngine
{
    private async Task<AgentResult<McpReadResult>> ReadWithWaitAsync(
        IMcpReadableSession session,
        ReadPlan plan,
        CancellationToken ct)
    {
        var acc = new ReadAccumulator(_meterFactory);
        var store = session.Frames;
        var channel = Channel.CreateBounded<DataFrame>(new BoundedChannelOptions(_limits.WaitChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        var tap = new WaitTap($"mcp-wait-{Guid.NewGuid():N}", channel.Writer);
        var window = new ByteWindow(_limits.WaitWindowBytes);

        // Attach before the snapshot so frames that arrive during the scan are never lost (Spec 12 §5.1).
        session.AttachTap(tap);
        try
        {
            long nextSeq;
            long highWater;
            var sawDirected = false;
            var historyTruncated = false;
            var evictedBefore = false;
            var cleared = false;

            if (plan.HasSince)
            {
                var scanOutcome = RunForwardScan(session, plan, acc, window);
                nextSeq = scanOutcome.NextSeq;
                sawDirected = scanOutcome.DirectedFrames > 0;
                historyTruncated = acc.Truncated || acc.ScanBudgetExceeded || acc.CapReached;
                evictedBefore = scanOutcome.EvictedBefore;
                cleared = scanOutcome.Cleared;
                // Use the exact last sequence scanned (not a later store.LatestSequenceId read) so
                // frames committed after CopySince returned 0 are handed over from the wait tap.
                highWater = scanOutcome.LastScannedSeq;

                if (acc.ScanBudgetExceeded && acc.Frames.Count == 0)
                {
                    return ScanBudgetFailure(scanOutcome.NextSeq);
                }
            }
            else
            {
                highWater = store.LatestSequenceId;
                nextSeq = highWater;
            }

            var matched = plan.WaitPattern is not null
                && sawDirected
                && EvaluateWaitPattern(acc, plan, window);
            if (!matched
                && plan.WaitPattern is not null
                && acc.Meter.ElapsedMilliseconds > _limits.MaxRegexCpuMilliseconds)
            {
                acc.ScanBudgetExceeded = true;
                if (acc.Frames.Count == 0)
                {
                    return ScanBudgetFailure(nextSeq);
                }

                acc.Truncated = true;
                acc.DroppedFrames = TotalDroppedFrames(acc, tap);
                acc.Overflowed |= acc.DroppedFrames > 0;
                return AgentResult<McpReadResult>.Ok(
                    BuildResult(session, plan, acc, nextSeq, evictedBefore, cleared));
            }

            // If history was truncated by max_frames/max_bytes before matching wait_pattern, finish
            // scanning remaining stored frames into the wait window (without appending to acc.Frames)
            // so unread history frames are evaluated before entering the live wait loop.
            if (historyTruncated && plan.WaitPattern is not null && !matched && !acc.ScanBudgetExceeded)
            {
                var tailScan = ScanRemainingHistoryForWaitPattern(store, plan, acc, window, ref highWater, ref sawDirected);
                if (tailScan == HistoryWaitScanOutcome.Matched)
                {
                    matched = true;
                }
                else if (tailScan == HistoryWaitScanOutcome.BudgetExceeded)
                {
                    acc.ScanBudgetExceeded = true;
                    acc.Truncated = true;
                    if (acc.Frames.Count == 0)
                    {
                        return ScanBudgetFailure(nextSeq);
                    }

                    acc.DroppedFrames = TotalDroppedFrames(acc, tap);
                    acc.Overflowed |= acc.DroppedFrames > 0;
                    return AgentResult<McpReadResult>.Ok(
                        BuildResult(session, plan, acc, nextSeq, evictedBefore, cleared));
                }
            }

            var settlePhase = matched
                || (plan.WaitPattern is null && plan.SettleIdleMs > 0 && sawDirected);
            var startTs = Stopwatch.GetTimestamp();
            var lastDirectedTs = startTs;
            var waitBudget = TimeSpan.FromMilliseconds(plan.WaitTimeoutMs);
            var settle = TimeSpan.FromMilliseconds(plan.SettleIdleMs);
            var canAdvanceNextSeq = !historyTruncated;

            if ((matched && plan.SettleIdleMs == 0)
                || (plan.WaitPattern is null && plan.SettleIdleMs == 0 && sawDirected))
            {
                acc.Matched = matched;
                acc.DroppedFrames = TotalDroppedFrames(acc, tap);
                acc.Overflowed |= acc.DroppedFrames > 0;
                return AgentResult<McpReadResult>.Ok(
                    BuildResult(session, plan, acc, nextSeq, evictedBefore, cleared));
            }

            var timedOut = false;
            var budgetStopped = false;
            while (true)
            {
                while (channel.Reader.TryRead(out var frame))
                {
                    var drainedOutcome = ProcessLiveFrame(
                        acc,
                        plan,
                        in frame,
                        window,
                        highWater: highWater,
                        allowAppend: !historyTruncated,
                        canAdvanceNextSeq,
                        ref sawDirected,
                        ref settlePhase,
                        ref lastDirectedTs,
                        ref matched,
                        ref nextSeq);

                    if (drainedOutcome == LiveFrameOutcome.OverflowBeforeMatch)
                    {
                        return WaitOverflowFailure(acc, tap, nextSeq);
                    }

                    if (drainedOutcome == LiveFrameOutcome.OverflowAfterMatch)
                    {
                        acc.Overflowed = true;
                    }

                    if (drainedOutcome == LiveFrameOutcome.RegexBudgetExceeded)
                    {
                        if (acc.Frames.Count == 0)
                        {
                            return ScanBudgetFailure(nextSeq);
                        }

                        acc.Truncated = true;
                        budgetStopped = true;
                        break;
                    }
                }

                if (budgetStopped)
                {
                    break;
                }

                if (tap.DroppedFrames > 0)
                {
                    if (!matched)
                    {
                        return WaitOverflowFailure(acc, tap, nextSeq);
                    }

                    acc.Overflowed = true;
                }

                var nowTs = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(startTs, nowTs);
                if (elapsed >= waitBudget)
                {
                    timedOut = !matched;
                    break;
                }

                if (matched && plan.SettleIdleMs == 0)
                {
                    break;
                }

                if (plan.WaitPattern is null && plan.SettleIdleMs == 0 && sawDirected)
                {
                    break;
                }

                var idleElapsed = Stopwatch.GetElapsedTime(lastDirectedTs, nowTs);
                if (settlePhase && sawDirected && idleElapsed >= settle)
                {
                    break;
                }

                var delay = waitBudget - elapsed;
                if (settlePhase && sawDirected)
                {
                    var settleRemaining = settle - idleElapsed;
                    if (settleRemaining < delay)
                    {
                        delay = settleRemaining;
                    }
                }

                if (delay <= TimeSpan.Zero)
                {
                    continue;
                }

                DataFrame nextFrame;
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(delay);
                    nextFrame = await channel.Reader.ReadAsync(readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return AgentResult<McpReadResult>.Fail(
                        McpErrorCodes.Cancelled,
                        "The serial_read wait was cancelled.");
                }
                catch (OperationCanceledException)
                {
                    continue;
                }
                catch (ChannelClosedException)
                {
                    break;
                }

                var liveOutcome = ProcessLiveFrame(
                    acc,
                    plan,
                    in nextFrame,
                    window,
                    highWater: highWater,
                    allowAppend: !historyTruncated,
                    canAdvanceNextSeq,
                    ref sawDirected,
                    ref settlePhase,
                    ref lastDirectedTs,
                    ref matched,
                    ref nextSeq);

                if (liveOutcome == LiveFrameOutcome.OverflowBeforeMatch)
                {
                    return WaitOverflowFailure(acc, tap, nextSeq);
                }

                if (liveOutcome == LiveFrameOutcome.OverflowAfterMatch)
                {
                    acc.Overflowed = true;
                }

                if (liveOutcome == LiveFrameOutcome.RegexBudgetExceeded)
                {
                    if (acc.Frames.Count == 0)
                    {
                        return ScanBudgetFailure(nextSeq);
                    }

                    acc.Truncated = true;
                    break;
                }
            }

            acc.Matched = matched;
            acc.TimedOut = timedOut;
            acc.DroppedFrames = TotalDroppedFrames(acc, tap);
            acc.Overflowed |= acc.DroppedFrames > 0;
            return AgentResult<McpReadResult>.Ok(
                BuildResult(session, plan, acc, nextSeq, evictedBefore, cleared));
        }
        finally
        {
            session.DetachTap(tap.Id);
        }
    }

    private HistoryWaitScanOutcome ScanRemainingHistoryForWaitPattern(
        ChingSerials.Core.Session.IRawFrameStore store,
        ReadPlan plan,
        ReadAccumulator acc,
        ByteWindow window,
        ref long highWater,
        ref bool sawDirected)
    {
        var page = new List<DataFrame>(_limits.PageSize);
        while (true)
        {
            page.Clear();
            if (store.CopySince(highWater, page, _limits.PageSize) == 0)
            {
                return HistoryWaitScanOutcome.NotMatched;
            }

            for (var i = 0; i < page.Count; i++)
            {
                var frame = page[i];
                if (acc.ScannedFrames >= _limits.MaxScannedFrames)
                {
                    return HistoryWaitScanOutcome.BudgetExceeded;
                }

                highWater = frame.SequenceId;
                acc.ScannedFrames++;

                if (!MatchesDirection(frame.Direction, plan.Direction)
                    || !MatchesChannel(frame.ChannelId, plan.Channel))
                {
                    continue;
                }

                sawDirected = true;
                window.Append(frame.Payload.Span);
                if (EvaluateWaitPattern(acc, plan, window))
                {
                    return HistoryWaitScanOutcome.Matched;
                }

                if (acc.Meter.ElapsedMilliseconds > _limits.MaxRegexCpuMilliseconds)
                {
                    return HistoryWaitScanOutcome.BudgetExceeded;
                }
            }
        }
    }

    private LiveFrameOutcome ProcessLiveFrame(
        ReadAccumulator acc,
        ReadPlan plan,
        in DataFrame frame,
        ByteWindow window,
        long highWater,
        bool allowAppend,
        bool canAdvanceNextSeq,
        ref bool sawDirected,
        ref bool settlePhase,
        ref long lastDirectedTs,
        ref bool matched,
        ref long nextSeq)
    {
        if (frame.SequenceId <= highWater)
        {
            // Already observed by the history snapshot (or absent from the caller's window); never duplicate.
            return LiveFrameOutcome.None;
        }

        if (IsDataLossMarker(in frame))
        {
            acc.MarkerDroppedFrames++;
            return matched
                ? LiveFrameOutcome.OverflowAfterMatch
                : LiveFrameOutcome.OverflowBeforeMatch;
        }

        if (!MatchesDirection(frame.Direction, plan.Direction)
            || !MatchesChannel(frame.ChannelId, plan.Channel))
        {
            if (canAdvanceNextSeq && !acc.CapReached)
            {
                nextSeq = frame.SequenceId;
            }

            return LiveFrameOutcome.None;
        }

        var hasRegexWork = plan.WaitPattern is not null || plan.Filter is not null;
        if (hasRegexWork)
        {
            if (acc.ScannedFrames >= _limits.MaxScannedFrames)
            {
                acc.ScanBudgetExceeded = true;
                return LiveFrameOutcome.RegexBudgetExceeded;
            }

            acc.ScannedFrames++;
        }

        sawDirected = true;
        lastDirectedTs = Stopwatch.GetTimestamp();
        window.Append(frame.Payload.Span);

        if (plan.WaitPattern is not null && !matched)
        {
            matched = EvaluateWaitPattern(acc, plan, window);
            if (matched)
            {
                settlePhase = true;
            }
            else if (acc.Meter.ElapsedMilliseconds > _limits.MaxRegexCpuMilliseconds)
            {
                acc.ScanBudgetExceeded = true;
                return LiveFrameOutcome.RegexBudgetExceeded;
            }
        }

        if (plan.WaitPattern is null && plan.SettleIdleMs > 0)
        {
            settlePhase = true;
        }

        if (!allowAppend || acc.CapReached)
        {
            return LiveFrameOutcome.None;
        }

        var formatted = FormatIfSelected(acc, plan, in frame);
        if (plan.Filter is not null && acc.Meter.ElapsedMilliseconds > _limits.MaxRegexCpuMilliseconds)
        {
            if (formatted is not null)
            {
                switch (TryAppend(acc, plan, formatted.Value))
                {
                    case AppendOutcome.Appended:
                    case AppendOutcome.FirstTruncated:
                        nextSeq = frame.SequenceId;
                        break;
                    case AppendOutcome.CapReached:
                    default:
                        break;
                }
            }

            acc.ScanBudgetExceeded = true;
            return LiveFrameOutcome.RegexBudgetExceeded;
        }

        if (formatted is null)
        {
            nextSeq = frame.SequenceId;
            return LiveFrameOutcome.None;
        }

        switch (TryAppend(acc, plan, formatted.Value))
        {
            case AppendOutcome.Appended:
            case AppendOutcome.FirstTruncated:
                nextSeq = frame.SequenceId;
                break;
            case AppendOutcome.CapReached:
            default:
                break;
        }

        return LiveFrameOutcome.None;
    }

    private static bool EvaluateWaitPattern(ReadAccumulator acc, ReadPlan plan, ByteWindow window)
    {
        if (plan.WaitPattern is null)
        {
            return false;
        }

        var bytes = window.ToArray();
        var input = plan.Format == ReceiveViewMode.Text
            ? EncodingRegistry.GetEncoding(plan.Encoding).GetString(bytes)
            : HexCodec.FormatHex(bytes);
        return MatchesRegex(acc, plan.WaitPattern, input);
    }

    private static bool IsDataLossMarker(in DataFrame frame) =>
        frame.Direction == FrameDirection.Marker
        && frame.Payload.Span.StartsWith("marker:data_loss"u8);

    private static int TotalDroppedFrames(ReadAccumulator acc, WaitTap tap) =>
        tap.DroppedFrames + acc.MarkerDroppedFrames;

    private static AgentResult<McpReadResult> WaitOverflowFailure(
        ReadAccumulator acc,
        WaitTap tap,
        long nextSeq)
    {
        var dropped = TotalDroppedFrames(acc, tap);
        acc.DroppedFrames = dropped;
        acc.Overflowed = true;
        return AgentResult<McpReadResult>.Fail(
            McpErrorCodes.WaitOverflow,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Receive overflow before a wait match was observed ({dropped} frame(s) lost, next_seq {nextSeq})."));
    }

    private enum LiveFrameOutcome
    {
        None,
        OverflowBeforeMatch,
        OverflowAfterMatch,
        RegexBudgetExceeded,
    }

    private enum HistoryWaitScanOutcome
    {
        NotMatched,
        Matched,
        BudgetExceeded,
    }
}
