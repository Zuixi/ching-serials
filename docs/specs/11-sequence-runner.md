# Spec 11: Interactive Command Sequence Runner (`ChingSerials.Core.Automation` + `Panels/SequenceRunner`)

- **Owned Directories**: `src/ChingSerials.Core/Automation/InteractiveSequence*`, `src/ChingSerials.Core/Automation/SequenceDefinition*`, `src/ChingSerials.App/Panels/SequenceRunner/`
- **Scope Milestone**: v2.0 (`M10`)
- **Related Specs**: [Spec 00: Shared Contracts](00-shared-contracts.md), [Spec 05: Automation](05-automation.md), [Spec 07: Workbench Shell](07-ui-workbench.md)

---

## 1. Scope & Non-Goals

- **Owns (`ChingSerials.Core.Automation`)**:
  - **Declarative Step-by-Step Sequence Model (`SequenceDefinition`, `SequenceStep`, `SequenceStepExpectation`)**: Ordered steps combining a TX payload (`Text` / `Hex` / `Mixed` + EOL + optional checksum), an optional **Expected RX Assertion** (reusing `AutoReplyMatchMode` / `AutoReplyMatcher`), post-step delay, timeout, and failure policy (`Stop`, `RetryThenStop`, `Continue`).
  - **Single-Reader, Non-Lossy Execution Engine (`IInteractiveSequenceRunner`, `InteractiveSequenceRunner`)**:
    - Distinct from v1.0's delay-only `IQuickCommandSequenceRunner` (which remains untouched as `ISessionWorkspace.SequenceRunner` for Quick Command group sends).
    - Strictly obeys **Spec 00 Invariant #5**: `OnFrame` performs an `O(1)` non-blocking `TryWrite` into a single-reader bounded channel; all text decoding, 8 KB raw RX byte window accumulation, and `100 ms` Regex evaluation run exclusively on the single background matcher task.
    - Uses **Monotonic Gate Generation (`Arm-Before-Send`)** so control threads never compete with the background matcher on `ChannelReader`, stale frames from prior steps are discarded deterministically, and sub-millisecond loopback echoes inside `SendAsync` are never missed.
    - **Zero Silent RX Drops During `Expect`**: Never uses `DropOldest` (which could silently evict an expected reply and misreport `FailedTimeout`). If the `4,096`-frame step queue overflows or `PortSession` emits a `marker:data_loss:*` frame while armed, the step fails explicitly with **`SequenceStepState.FailedQueueOverflow`** (`LOST RX`) only after the matcher has drained frames already queued. `TimeoutMs` expiry never clears `_activeGate` and never completes the gate on the control thread.
  - **Persisted Store & Importer (`ISequenceDefinitionStore`, `SequenceDefinitionStore`)**: Atomic-JSON persistence (`sequences.json` via `IStoragePaths.SequencesFilePath`), standalone `.json` import/export, and one-click conversion from an existing `QuickCommandGroup`.
- **Owns (`ChingSerials.App/Panels/SequenceRunner`)**:
  - Lazy-loaded `SequenceRunnerPanel` (`IToolPanel`, `Id = "sequence-runner"`, `Order = 50`) keeping `QuickCommandsPanel` lightweight and uncluttered.
- **Does NOT own**:
  - Replacing `IQuickCommandSequenceRunner` in `QuickCommandsPanel`.
  - Arbitrary Turing-complete scripting / Lua loops / variables (deferred to v2.1+ sandboxed scripting).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Automation;

public enum SequenceFailurePolicy : byte
{
    Stop = 0,           // Abort entire sequence immediately on step failure
    RetryThenStop = 1,  // Re-send step up to MaxRetries times before aborting
    Continue = 2        // Record step failure, wait DelayAfterMs, and advance to next step
}

public sealed record SequenceStepExpectation(
    string MatchPattern,
    AutoReplyMatchMode MatchMode = AutoReplyMatchMode.Contains,
    bool CaseSensitive = false,
    TextEncodingKind MatchEncoding = TextEncodingKind.Utf8,
    int TimeoutMs = 1000);

public sealed record SequenceStep(
    string Id,
    string Name,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.CrLf,
    string? ChecksumProviderId = null,
    SequenceStepExpectation? Expectation = null, // null = fire-and-delay without waiting for RX
    int DelayAfterMs = 100,
    SequenceFailurePolicy OnFailure = SequenceFailurePolicy.Stop,
    int MaxRetries = 0,
    int RetryDelayMs = 200,
    bool IsEnabled = true)
{
    public SendRequest ToSendRequest(FrameOrigin origin = FrameOrigin.Automation); // Forces LineEnding=None when Format == Hex; the MCP-owned runner passes FrameOrigin.Mcp
}

public sealed record SequenceDefinition(
    string Id,
    string Name,
    IReadOnlyList<SequenceStep> Steps,
    int LoopCount = 1,          // 1..10_000; 0 = continuous until stopped
    int LoopIntervalMs = 500,
    int Order = 0);

public enum SequenceStepState : byte
{
    Idle = 0,
    Sending,
    WaitingExpect,
    Delaying,
    Passed,
    FailedTimeout,
    FailedQueueOverflow, // RX queue filled (4096 frames) or upstream marker:data_loss occurred while waiting
    FailedTransport,
    Skipped,
    Cancelled
}

public readonly record struct SequenceStepResult(
    string StepId,
    SequenceStepState State,
    int AttemptsUsed,
    long ElapsedMs,
    string? MatchedPreview,
    long? TxSequenceId = null,   // v2.1 (M11): emitted TX frame; null when the step never reached the wire
    int BytesSent = 0);          // v2.1 (M11): exact wire bytes from SendOutcome

public sealed record SequenceRunCompletion(
    InteractiveSequenceStatus FinalStatus,
    bool WasStoppedExternally,   // true when StopAsync aborted THIS run (MCP maps to CANCELLED)
    bool WasDisconnected);       // true on transport loss during THIS run (MCP maps to TRANSPORT_ERROR)

// v2.1 (M11, ADR-0010): generation-bound handle; Completion completes exactly when THIS run generation ends,
// so a later run can never be reported for an earlier handle.
public sealed class SequenceRunHandle
{
    public long Generation { get; }
    public Task<SequenceRunCompletion> Completion { get; }
}

public enum SequenceRunMode : byte
{
    Idle = 0,
    RunningAll,
    PausedSingleStep
}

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
    IReadOnlyList<SequenceStepResult> StepResults);

public interface IInteractiveSequenceRunner : ISessionTap, IAsyncDisposable
{
    InteractiveSequenceStatus Status { get; }
    event EventHandler<InteractiveSequenceStatus>? StatusChanged;

    Task StartAsync(IPortSession session, SequenceDefinition sequence); // Stops any prior run, launches background loop, and returns immediately (does NOT await full sequence completion); TX Origin = Automation
    Task StepNextAsync(IPortSession session, SequenceDefinition sequence, CancellationToken ct = default); // Executes and awaits completion of the next single enabled step; TX Origin = Automation

    // v2.1 (M11, ADR-0010): used ONLY by the per-tab MCP-owned runner instance (never the user's runner).
    // Like StartAsync but stamps `origin` on every TX and returns a generation-bound completion handle.
    Task<SequenceRunHandle> StartTrackedAsync(IPortSession session, SequenceDefinition sequence, FrameOrigin origin, CancellationToken ct = default);
    // Executes exactly one step (honoring its OnFailure/MaxRetries policy) with Mode == RunningAll for its duration,
    // returns to Idle, never touches the single-step cursor; result carries TxSequenceId/BytesSent.
    Task<SequenceStepResult> ExecuteStepAsync(IPortSession session, SequenceStep step, FrameOrigin origin, CancellationToken ct = default);
    Task StopAsync();
    void ResetResults();
}

// v2.1 (M11): InteractiveSequenceRunner gains `public InteractiveSequenceRunner(string tapId)`; the default constructor keeps
// TapId "interactive-sequence". The MCP-owned runner uses "mcp-interactive-sequence" because AttachTap replaces taps with equal Ids.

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
```

---

## 3. Core Execution Flows & Concurrency Invariants

### 3.1 Single-Reader `O(1)` `OnFrame`, Gate Generation & Explicit Overflow Failure
To guarantee zero `ChannelReader` races, zero `PortSession` blocking, and zero silent reply drops:

1. **Channel Configuration (Strictly Single Reader, Never `DropOldest`)**:
   - `_rxQueue` is created once per runner with:
     ```csharp
     Channel.CreateBounded<SequenceRxItem>(new BoundedChannelOptions(capacity: 4096)
     {
         SingleReader = true,
         SingleWriter = false,
         FullMode = BoundedChannelFullMode.Wait // Paired strictly with non-blocking Writer.TryWrite!
     });
     ```
   - **Invariant**: **ONLY** the dedicated background matcher loop ever touches `_rxQueue.Reader`. Control threads (`StartAsync`, `StepNextAsync`, `StopAsync`) NEVER call `_rxQueue.Reader.TryRead`.

2. **Arm-Before-Send via Monotonic `GateGeneration` (Zero Fast-Reply Race)**:
   - Before calling `await session.SendAsync(...)` for a step attempt with an `Expectation`:
     1. Increment `long gateGen = Interlocked.Increment(ref _gateGeneration)`.
     2. Construct `gate = new ExpectationGate(gateGen, precompiledRule, startTimestamp)` (owning its own empty `8 KB` raw RX byte buffer and `TaskCompletionSource<GateOutcome>(RunContinuationsAsynchronously)`).
     3. Publish `Volatile.Write(ref _activeGate, gate)` **before** invoking `SendAsync`.

3. **Hot-Path `OnFrame(in DataFrame frame)` (`O(1)`, Flag-Only Overflow & Post-Terminal Admission Cutoff — Never Completes `Tcs`)**:
   ```csharp
   public void OnFrame(in DataFrame frame)
   {
       var gate = Volatile.Read(ref _activeGate);
       if (gate is null || frame.Direction == FrameDirection.Tx || gate.HasTimedOut || gate.HasOverflow)
       {
           // Once HasTimedOut or HasOverflow is set, stop admitting NEW post-deadline / post-overflow
           // items so the queue drains in bounded time (<= 4,096 already-queued in-time items) even on
           // a continuously chatty port, without touching _activeGate or completing gate.Tcs.
           return;
       }

       if (frame.Direction == FrameDirection.Marker)
       {
           if (IsDataLossMarker(frame.Payload.Span)) // UTF-8 prefix "marker:data_loss:"
           {
               // Mark overflow on gate WITHOUT clearing _activeGate or completing gate.Tcs:
               // queued frames ahead of this marker MUST still be evaluated by the matcher!
               // Enqueue a wake marker so an idle matcher wakes immediately if queue was empty.
               gate.MarkOverflow();
               _rxQueue.Writer.TryWrite(SequenceRxItem.OverflowMarker(gate.Generation));
           }
           return;
       }

       if (!_rxQueue.Writer.TryWrite(new SequenceRxItem(gate.Generation, frame)))
       {
           // Queue hit 4,096 unconsumed RX frames while matcher is busy:
           // ONLY set gate.MarkOverflow() — NEVER clear _activeGate or complete gate.Tcs here,
           // because the expected reply may already be inside those 4,096 queued frames!
           gate.MarkOverflow();
       }
   }
   ```

4. **Single Background Matcher Loop (Sole Owner of Match, Overflow, and Timeout Completion)**:
   - **Only** this loop calls `TryCompleteMatched` / `TryCompleteOverflow` / `TryCompleteTimedOut`, and **only** this loop clears `_activeGate` for those outcomes. The control thread must not.
   - Continuously awaits `_rxQueue.Reader.WaitToReadAsync(_disposeCts.Token)` and drains `SequenceRxItem` entries.
   - Reads `var gate = Volatile.Read(ref _activeGate)`.
   - If `gate is null || item.Generation != gate.Generation`, **discards `item` immediately** — cleanly dropping stale frames left over from any previous step or retry without dual-reader races.
   - **`TimeoutMarker` Immediate Cutoff**: `TimeoutMarker` carries no payload and marks the exact deadline boundary. Because every `Rx` item queued ahead of `TimeoutMarker` has already been evaluated without matching, dequeuing `TimeoutMarker` **immediately completes the gate** (`gate.HasOverflow ? TryCompleteOverflow() : TryCompleteTimedOut()`) and clears `_activeGate` — **never** waiting for `!TryPeek`, since any items queued behind `TimeoutMarker` are post-deadline!
   - **`Rx` Item Evaluation**: Appends `item.Frame.Payload.Span` into `gate`'s `8 KB` raw RX byte window (trimming oldest bytes if `> 8192`) and evaluates `AutoReplyMatcher` (`100 ms` regex timeout) against both the frame payload and the `8 KB` raw RX byte window.
     - **Match Wins**: On match, clears `Interlocked.CompareExchange(ref _activeGate, null, gate)` and completes `gate.TryCompleteMatched(elapsedMs, preview)` -> step **`Passed`**, even if `gate.HasOverflow` or `gate.HasTimedOut` is already set. A reply that was queued before the deadline must not become `FailedTimeout` or `FailedQueueOverflow` just because a `100 ms` regex is still running.
   - **Drain-Before-Fail (for `OverflowMarker` or non-matching `Rx` when `TimeoutMarker` could not be enqueued on a full queue)**:
     - After an `OverflowMarker` or a non-matching `Rx` item, if `!_rxQueue.Reader.TryPeek(out var next) || next.Generation != gate.Generation` (every already-queued in-time frame of `gate.Generation` has been evaluated; guaranteed finite because `OnFrame` stops admitting new frames once `HasTimedOut || HasOverflow` is set) **and** a terminal flag is set:
       - `gate.HasOverflow == true` -> `TryCompleteOverflow()` -> **`FailedQueueOverflow`** (`LOST RX`). Overflow beats timeout.
       - Else `gate.HasTimedOut == true` -> `TryCompleteTimedOut()` -> **`FailedTimeout`**.
       - Otherwise keep waiting. Do not complete merely because the queue was momentarily empty.

5. **Step Await (Control Thread Never Completes the Gate on Timeout)**:
   - After `SendAsync`, the control thread awaits **only** `gate.Tcs.Task` (honoring step cancellation). It must **not** `WhenAny` that task with `Task.Delay(TimeoutMs)`, and it must **not** `CompareExchange(ref _activeGate, null)` because the delay elapsed. Clearing the gate there drops a reply that is already queued or inside the in-flight regex (`TimeoutMs` may be `50 ms` while one regex is allowed `100 ms`).
   - A timer (`Task.Delay(TimeoutMs, _timeProvider, stepCt)` continuation) on expiry does only:
     1. `gate.MarkTimedOut()` (which immediately stops `OnFrame` from admitting any post-deadline frames).
     2. `_rxQueue.Writer.TryWrite(SequenceRxItem.TimeoutMarker(gate.Generation))` so a matcher blocked in `WaitToReadAsync` wakes and completes at the exact deadline cutoff.
     3. If that `TryWrite` returns `false`, the queue is at 4,096 capacity. Do **not** clear `_activeGate`; because `gate.HasTimedOut` is now `true`, `OnFrame` admits zero further frames, so the matcher deterministically drains the `<= 4,096` already-queued in-time items and then completes (`HasOverflow` -> `FailedQueueOverflow`, else `FailedTimeout`).
   - When `gate.Tcs` completes, record the matcher's outcome. Both `FailedTimeout` and `FailedQueueOverflow` honor `SequenceFailurePolicy` (`Stop`, `RetryThenStop`, `Continue`) and keep distinct badges (`TIMEOUT` vs `LOST RX`).
   - `finally` may clear `_activeGate` only when the wait is **cancelled** (`StopAsync` or a superseded run). That is an explicit abort, not a timeout.

### 3.2 Re-Entrancy & Concurrency State Machine (`StartAsync` / `StepNextAsync` / `StopAsync`)
All lifecycle transitions serialize through an async `SemaphoreSlim(1, 1)` (`_controlLock`) + `_runGeneration`:
- **`StartAsync(session, sequence)`**:
  - If currently `RunningAll` or `PausedSingleStep`, cancels and awaits the previous run cleanly, then launches generation `N + 1` on a background task starting at step `0` and **returns immediately** (it MUST NOT await full sequence completion, so `LoopCount == 0` never hangs callers).
- **`StepNextAsync(session, sequence, ct)`**:
  - If `Status.Mode == SequenceRunMode.RunningAll` or `Status.IsStepInFlight == true`, throws `InvalidOperationException` (UI disables `Step` while `RunningAll` or `IsStepInFlight`).
  - If `Status.Mode == SequenceRunMode.Idle` (or `sequence.Id != Status.ActiveSequenceId`), initializes a single-step session at the first enabled step, executes and **awaits** that single step, and transitions to `PausedSingleStep` (or `Idle` if it was the final enabled step).
- **`StopAsync()`**:
  - Cancels active CTS, clears `_activeGate = null`, awaits any in-flight step/run task exit, and transitions `Mode -> Idle, IsStepInFlight -> false` while keeping the latest `StepResults` visible (`ResetResults()` resets badges to `Idle`).

### 3.3 Complete TX & Automation Mutual Exclusion (`SessionWorkspace`)
1. **Starting `InteractiveSequenceRunner` (`StartAsync` or `StepNextAsync`)** in `SessionWorkspace` automatically:
   - Stops `PeriodicSender` (`await PeriodicSender.StopAsync()`).
   - Stops `QuickCommandSequenceRunner` (`await SequenceRunner.StopAsync()`).
   - **Disarms `AutoReply` (`AutoReply.IsEnabled = false`)** with a non-blocking `InfoBar` notice if it was armed. **Binding Safety Rule**: `AutoReply` MUST stay **OFF** after the sequence finishes, fails, or is stopped — it MUST NEVER auto-re-arm itself!
2. **Reverse Mutual Exclusion**: Starting `PeriodicSender`, starting `QuickCommandSequenceRunner`, or arming `AutoReply.IsEnabled = true` calls `await InteractiveSequenceRunner.StopAsync()`.
3. **Manual TX Lockout (`ISessionWorkspace.IsManualTxBlocked`)**: True whenever `InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle`; disables `SendComposer` Send / Enter-to-send, `QuickCommandsPanel` send actions, and `Ctrl+1..9`.
4. **v2.1 (M11, ADR-0010) MCP isolation**: MCP never uses the user's `InteractiveSequenceRunner`; each `SessionWorkspace` lazily owns a separate MCP runner (`"mcp-interactive-sequence"`). `IsManualTxBlocked` is recomputed in a single `RecomputeManualTxBlocked()` from the user runner, the MCP runner, and the MCP write flag; the conflicting-TX safety net in `OnInteractiveSequenceStatusChanged` fires only for the user runner. Starting a user run, Periodic, Quick group, or arming Auto-Reply cancels any active MCP operation first ("user always wins"). See [Spec 12 §3.2](12-mcp.md).

---

## 4. UI Specification (`SequenceRunnerPanel`, `Order = 50`)

- **Top Toolbar**:
  - Sequence selector dropdown + `+ New` + `...` overflow menu (`Import from Quick Command Group`, `Duplicate`, `Rename`, `Import JSON`, `Export Current / All`, `Delete`).
  - Execution bar: **`▶ Run`** / **`■ Stop`**, **`⏭ Step`**, **`↺ Reset`**, **Loop pill** (`1x`, `10x`, `∞`, custom), and live summary badge (`Pass 4/4 · Loop 1/1`).
- **Step List (Drag-Reorderable Cards)**:
  - Step number, enable checkbox, step name, `TX` payload badge, optional `WAIT` expectation badge (`Contains "OK" · 1000ms`), and live status pill (`● PASS 14 ms` / `⏳ WAIT…` / `✕ TIMEOUT` / `⚠ LOST RX`).
- **`SequenceStepEditDialog`**:
  - `PayloadFormat` + live byte/checksum preview on top; toggleable *"Wait for expected RX response"* section on bottom (`AutoReplyMatchMode`, timeout `50–60,000 ms`, `OnFailure` policy, retry count `0–10`).

---

## 5. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Pathological Regex expectation (`100 ms` timeout) during 921600 RX flood** | Runs strictly on the single background matcher task; `PortSession` pipeline and `FileRecorderTap` suffer **zero** stall. |
| **4,096 RX frames accumulate while slow Regex is still evaluating, or upstream `marker:data_loss` fires** | `OnFrame` only sets `gate.MarkOverflow()` without clearing `_activeGate`. The matcher drains already-queued frames of this generation first (an already-queued reply still **Passes**). It completes `FailedQueueOverflow` (`LOST RX`) only after that drain finds no match. |
| **`TimeoutMs` elapses while the reply is already queued or inside the in-flight `100 ms` regex, OR while a chatty device streams non-matching RX continuously** | The control thread only calls `gate.MarkTimedOut()` (immediately halting further `OnFrame` admission) and enqueues a `TimeoutMarker`. It does not clear `_activeGate` or complete `gate.Tcs`. The matcher evaluates every `Rx` item dequeued before `TimeoutMarker` (match wins); upon dequeuing `TimeoutMarker` (or draining bounded in-time items when full), it immediately completes `FailedQueueOverflow` if `HasOverflow`, else `FailedTimeout` — never hanging on continuous RX chatter. |
| **Stale frames from Step 1 remain in `_rxQueue` when Step 2 arms** | Background matcher compares `item.Generation == gate.Generation` and discards Step 1 leftovers with zero dual-reader `ChannelReader` contention. |
| **Loopback / high-speed USB device replies in `< 0.1 ms` during `SendAsync`** | `_activeGate` with `gateGen` is published before `SendAsync` runs, capturing the synchronous echo deterministically. |
| **Response split across two chunks without newline (`"O"` then `"K"` after 30 ms)** | Background matcher's `8 KB` raw RX byte window matches `"OK"` as soon as the second chunk arrives. |
| **`LoopCount == 0` (infinite loop) with `DelayAfterMs == 0` and no `Expectation`** | Enforces minimum `LoopIntervalMs >= 10 ms` between iterations. |

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Automation/`)

- `InteractiveSequenceRunnerTests` (using `FakeTimeProvider` + `LoopbackSerialTransport` / mock `IPortSession`):
  - Verifies `OnFrame` returns in `< 1 ms` even when configured with a `100 ms` backtracking regex.
  - Verifies stale frames queued under generation `N` are ignored by generation `N + 1` with a single `ChannelReader`.
  - Verifies that when the expected reply is already inside the 4,096-item queue and a subsequent frame overflows (`TryWrite == false`) or `marker:data_loss` arrives, the matcher still drains and **Passes** the step.
  - Verifies that a reply already queued (or held inside an in-flight `100 ms` regex) when `TimeoutMs` fires still **Passes**. The control thread must not complete `gate.Tcs` or clear `_activeGate` on timer expiry.
  - Verifies that when queue overflow or `marker:data_loss:128` occurs with no matching frame in the drained queue, including when `TimeoutMs` also elapses, the step reports `SequenceStepState.FailedQueueOverflow` rather than `FailedTimeout`. An armed expect that receives nothing (or continuous non-matching RX chatter past `TimeoutMs`) and does not overflow reports `FailedTimeout` promptly without hanging.
  - Multi-step `AT -> OK`, `AT+VER -> v1.2` sequence passes and records exact latency; synchronous echo inside `SendAsync` and split-chunk `"RE" + "ADY>"` both match reliably.
  - Honors `Stop`, `RetryThenStop`, `Continue`, `StepNextAsync`, and re-entrant `StartAsync` / `StopAsync`.
  - v2.1: `StartTrackedAsync` handle completes only for its own generation (a run started after `StopAsync` never completes an earlier handle); `ExecuteStepAsync` returns to `Idle`, leaves the single-step cursor untouched, and populates `TxSequenceId`/`BytesSent`; every TX carries the requested `FrameOrigin`; two runners with distinct tap Ids attached to one session both receive frames.
- `SequenceDefinitionStoreTests`:
  - Atomic JSON persistence round-trip (`sequences.json`), `CreateFromQuickCommandGroup` conversion, and merge/replace JSON import.

### Transport Failure Surfacing

A step whose send throws (``SerialTransportException`` etc.) ends as ``SequenceStepState.FailedTransport`` and stops the run (unless ``OnFailure == Continue``). ``SequenceRunnerViewModel`` raises one error banner (``SequenceRunner_TransportFailedNotice``) per failing step per run, in addition to the ``ERROR`` step badge. The overflow badge is labelled ``RX OVERFLOW`` (formerly ``LOST RX``).
