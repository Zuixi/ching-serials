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
                highWater = Math.Max(store.LatestSequenceId, scanOutcome.NextSeq);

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
            var settlePhase = matched
                || (plan.WaitPattern is null && plan.SettleIdleMs > 0 && sawDirected);
            var lastDirectedAt = DateTimeOffset.UtcNow;
            var deadline = lastDirectedAt + TimeSpan.FromMilliseconds(plan.WaitTimeoutMs);
            var settle = TimeSpan.FromMilliseconds(plan.SettleIdleMs);
            var canAdvanceNextSeq = !historyTruncated;

            if ((matched && plan.SettleIdleMs == 0)
                || (plan.WaitPattern is null && plan.SettleIdleMs == 0 && sawDirected))
            {
                acc.Matched = matched;
                acc.DroppedFrames = TotalDroppedFrames(acc, tap);
                return AgentResult<McpReadResult>.Ok(
                    BuildResult(session, plan, acc, nextSeq, evictedBefore, cleared));
            }

            var timedOut = false;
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
                        ref lastDirectedAt,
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
                        return ScanBudgetFailure(nextSeq);
                    }
                }

                if (tap.DroppedFrames > 0)
                {
                    if (!matched)
                    {
                        return WaitOverflowFailure(acc, tap, nextSeq);
                    }

                    acc.Overflowed = true;
                }

                var now = DateTimeOffset.UtcNow;
                if (now >= deadline)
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

                if (settlePhase && sawDirected && now - lastDirectedAt >= settle)
                {
                    break;
                }

                var waitUntil = deadline;
                if (settlePhase && sawDirected)
                {
                    var settleAt = lastDirectedAt + settle;
                    if (settleAt < waitUntil)
                    {
                        waitUntil = settleAt;
                    }
                }

                var delay = waitUntil - now;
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
                    ref lastDirectedAt,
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
                    return ScanBudgetFailure(nextSeq);
                }
            }

            acc.Matched = matched;
            acc.TimedOut = timedOut;
            acc.DroppedFrames = TotalDroppedFrames(acc, tap);
            return AgentResult<McpReadResult>.Ok(
                BuildResult(session, plan, acc, nextSeq, evictedBefore, cleared));
        }
        finally
        {
            session.DetachTap(tap.Id);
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
        ref DateTimeOffset lastDirectedAt,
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

        sawDirected = true;
        lastDirectedAt = DateTimeOffset.UtcNow;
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
}
