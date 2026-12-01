namespace ChingSerials.Core.Automation;

/// <summary>Kind of item queued from <see cref="InteractiveSequenceRunner.OnFrame"/> to the matcher.</summary>
internal enum SequenceRxItemKind : byte
{
    Rx = 0,
    OverflowMarker = 1,
    TimeoutMarker = 2,
}

/// <summary>
/// Queue envelope carrying the gate generation so stale frames from a prior step are discarded
/// by the single background matcher without any control-thread <c>ChannelReader</c> access.
/// </summary>
internal readonly record struct SequenceRxItem(long Generation, SequenceRxItemKind Kind, DataFrame Frame)
{
    public static SequenceRxItem ForRx(long generation, in DataFrame frame) =>
        new(generation, SequenceRxItemKind.Rx, frame);

    public static SequenceRxItem Overflow(long generation) =>
        new(generation, SequenceRxItemKind.OverflowMarker, default);

    public static SequenceRxItem Timeout(long generation) =>
        new(generation, SequenceRxItemKind.TimeoutMarker, default);
}

internal enum GateOutcomeKind : byte
{
    Matched = 0,
    FailedQueueOverflow = 1,
    FailedTimeout = 2,
}

internal readonly record struct GateOutcome(GateOutcomeKind Kind, double ElapsedMs, string? MatchedPreview);

/// <summary>
/// One expectation window. Owned and mutated exclusively by the matcher task for its rolling
/// window; control threads may only publish terminal flags (<see cref="MarkOverflow"/> /
/// <see cref="MarkTimedOut"/>) and await <see cref="Tcs"/>.
/// </summary>
internal sealed class ExpectationGate
{
    public const int MaxWindowBytes = 8192;

    private const int PreviewBytes = 128;
    private const int PreviewChars = 80;

    private readonly CompiledAutoReplyRule _compiled;
    private readonly TimeProvider _timeProvider;
    private readonly byte[] _window = new byte[MaxWindowBytes];
    private int _windowLength;
    private volatile bool _hasOverflow;
    private volatile bool _hasTimedOut;

    public ExpectationGate(
        long generation,
        CompiledAutoReplyRule compiled,
        long startTimestamp,
        TimeProvider timeProvider)
    {
        Generation = generation;
        _compiled = compiled;
        StartTimestamp = startTimestamp;
        _timeProvider = timeProvider;
    }

    public long Generation { get; }

    public long StartTimestamp { get; }

    public TaskCompletionSource<GateOutcome> Tcs { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HasOverflow => _hasOverflow;

    public bool HasTimedOut => _hasTimedOut;

    /// <summary>Flag-only overflow: never clears the active gate or completes <see cref="Tcs"/>.</summary>
    public void MarkOverflow() => _hasOverflow = true;

    /// <summary>Flag-only timeout: never clears the active gate or completes <see cref="Tcs"/>.</summary>
    public void MarkTimedOut() => _hasTimedOut = true;

    /// <summary>
    /// Appends the frame payload to the per-step rolling window and evaluates the precompiled rule
    /// against both the frame and the window. Matcher-task only.
    /// </summary>
    public GateOutcome? TryMatch(ReadOnlySpan<byte> payload)
    {
        var decodeCache = new FrameDecodeCache();
        if (_compiled.Matches(payload, ref decodeCache))
        {
            return new GateOutcome(GateOutcomeKind.Matched, ElapsedMs(), BuildPreview(payload));
        }

        AppendToWindow(payload);

        // A fresh decode cache is required: the cache above memoizes the frame payload string and
        // would otherwise be compared against itself for the rolling window.
        var windowCache = new FrameDecodeCache();
        if (_windowLength > payload.Length
            && _compiled.Matches(_window.AsSpan(0, _windowLength), ref windowCache))
        {
            return new GateOutcome(
                GateOutcomeKind.Matched,
                ElapsedMs(),
                BuildPreview(_window.AsSpan(0, _windowLength)));
        }

        return null;
    }

    public bool TryComplete(GateOutcome outcome) => Tcs.TrySetResult(outcome);

    public double ElapsedMs() => _timeProvider.GetElapsedTime(StartTimestamp).TotalMilliseconds;

    private void AppendToWindow(ReadOnlySpan<byte> payload)
    {
        if (payload.Length >= MaxWindowBytes)
        {
            payload[^MaxWindowBytes..].CopyTo(_window);
            _windowLength = MaxWindowBytes;
            return;
        }

        var overflow = _windowLength + payload.Length - MaxWindowBytes;
        if (overflow > 0)
        {
            _window.AsSpan(overflow, _windowLength - overflow).CopyTo(_window);
            _windowLength -= overflow;
        }

        payload.CopyTo(_window.AsSpan(_windowLength));
        _windowLength += payload.Length;
    }

    private string? BuildPreview(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        var sample = payload.Length > PreviewBytes ? payload[..PreviewBytes] : payload;
        var preview = _compiled.Rule.MatchMode == AutoReplyMatchMode.HexPrefix
            ? Convert.ToHexString(sample)
            : AutoReplyMatcher.Decode(_compiled.Rule, sample).Trim();

        if (preview.Length > PreviewChars)
        {
            preview = preview[..PreviewChars];
        }

        return preview.Length == 0 ? null : preview;
    }
}
