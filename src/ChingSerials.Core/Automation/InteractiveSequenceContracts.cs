using ChingSerials.Core.Session;

namespace ChingSerials.Core.Automation;

/// <summary>
/// Policy applied when a <see cref="SequenceStep"/> does not receive its expected RX assertion.
/// </summary>
public enum SequenceFailurePolicy : byte
{
    /// <summary>Abort the entire sequence immediately on step failure.</summary>
    Stop = 0,

    /// <summary>Re-send the step up to <see cref="SequenceStep.MaxRetries"/> times before aborting.</summary>
    RetryThenStop = 1,

    /// <summary>Record the failure, wait <see cref="SequenceStep.DelayAfterMs"/>, and advance to the next step.</summary>
    Continue = 2,
}

/// <summary>
/// Declarative RX assertion evaluated by the background matcher while a step is waiting.
/// Reuses the same matching semantics as Auto-Reply (<see cref="AutoReplyMatchMode"/>).
/// </summary>
public sealed record SequenceStepExpectation(
    string MatchPattern,
    AutoReplyMatchMode MatchMode = AutoReplyMatchMode.Contains,
    bool CaseSensitive = false,
    TextEncodingKind MatchEncoding = TextEncodingKind.Utf8,
    int TimeoutMs = 1000);

/// <summary>
/// One send-then-expect step of an <see cref="SequenceDefinition"/>.
/// </summary>
public sealed record SequenceStep(
    string Id,
    string Name,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.CrLf,
    string? ChecksumProviderId = null,
    SequenceStepExpectation? Expectation = null,
    int DelayAfterMs = 100,
    SequenceFailurePolicy OnFailure = SequenceFailurePolicy.Stop,
    int MaxRetries = 0,
    int RetryDelayMs = 200,
    bool IsEnabled = true)
{
    /// <summary>
    /// Builds the outbound request for this step. HEX payloads never carry a line ending,
    /// mirroring the send composer, quick commands, and auto-reply behavior.
    /// </summary>
    public SendRequest ToSendRequest() => new(
        RawInput: Payload ?? string.Empty,
        Format: Format,
        Encoding: Encoding,
        LineEnding: Format == PayloadFormat.Hex ? LineEndingKind.None : LineEnding,
        ChecksumProviderId: ChecksumProviderId);
}

/// <summary>
/// Ordered, loopable collection of interactive sequence steps.
/// <see cref="LoopCount"/> 0 means run continuously until stopped.
/// </summary>
public sealed record SequenceDefinition(
    string Id,
    string Name,
    IReadOnlyList<SequenceStep> Steps,
    int LoopCount = 1,
    int LoopIntervalMs = 500,
    int Order = 0);

/// <summary>
/// Lifecycle state of a single sequence step. <see cref="FailedQueueOverflow"/> means expected
/// RX was lost because the runner queue filled or the session emitted a <c>marker:data_loss</c> marker.
/// </summary>
public enum SequenceStepState : byte
{
    Idle = 0,
    Sending,
    WaitingExpect,
    Delaying,
    Passed,
    FailedTimeout,
    FailedQueueOverflow,
    FailedTransport,
    Skipped,
    Cancelled,
}

/// <summary>Final or live result for one sequence step execution.</summary>
public readonly record struct SequenceStepResult(
    string StepId,
    SequenceStepState State,
    int AttemptsUsed,
    long ElapsedMs,
    string? MatchedPreview);

/// <summary>Top-level runner mode surfaced to the workbench for TX arbitration.</summary>
public enum SequenceRunMode : byte
{
    Idle = 0,
    RunningAll,
    PausedSingleStep,
}

/// <summary>Immutable status snapshot suitable for UI binding and manual-TX lockout decisions.</summary>
public sealed record InteractiveSequenceStatus(
    SequenceRunMode Mode,
    bool IsStepInFlight,
    string? ActiveSequenceId,
    int CurrentStepIndex,
    int TotalSteps,
    int CurrentLoopIteration,
    int TargetLoopCount,
    int PassedCount,
    int FailedCount,
    IReadOnlyList<SequenceStepResult> StepResults)
{
    public static InteractiveSequenceStatus Initial { get; } = new(
        SequenceRunMode.Idle,
        IsStepInFlight: false,
        ActiveSequenceId: null,
        CurrentStepIndex: -1,
        TotalSteps: 0,
        CurrentLoopIteration: 0,
        TargetLoopCount: 0,
        PassedCount: 0,
        FailedCount: 0,
        StepResults: []);
}

/// <summary>
/// Single-reader, non-lossy interactive sequence engine. Attach as a session tap; the runner is
/// enabled by default so the session fans frames in even while no step is waiting.
/// </summary>
public interface IInteractiveSequenceRunner : ISessionTap, IAsyncDisposable
{
    InteractiveSequenceStatus Status { get; }

    event EventHandler<InteractiveSequenceStatus>? StatusChanged;

    /// <summary>
    /// Stops any prior run, launches the background loop, and returns immediately
    /// (it never awaits full sequence completion, so <c>LoopCount == 0</c> cannot hang callers).
    /// </summary>
    Task StartAsync(IPortSession session, SequenceDefinition sequence);

    /// <summary>
    /// Executes and awaits the next single enabled step. Throws <see cref="InvalidOperationException"/>
    /// while <see cref="SequenceRunMode.RunningAll"/> or another step is in flight.
    /// </summary>
    Task StepNextAsync(IPortSession session, SequenceDefinition sequence, CancellationToken ct = default);

    Task StopAsync();

    void ResetResults();
}

/// <summary>Atomic-JSON persistence and JSON import/export for sequence definitions.</summary>
public interface ISequenceDefinitionStore
{
    IReadOnlyList<SequenceDefinition> GetAll();

    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task UpsertAsync(SequenceDefinition sequence, CancellationToken ct = default);

    Task DeleteAsync(string sequenceId, CancellationToken ct = default);

    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);

    SequenceDefinition CreateFromQuickCommandGroup(QuickCommandGroup group, IReadOnlyList<QuickCommand> commands);

    Task<int> ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);

    Task ExportAsync(string filePath, string? sequenceId = null, CancellationToken ct = default);
}
