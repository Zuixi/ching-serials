# Spec 05: Automation Block (`ChingSerials.Core.Automation`)

- **Owned Directory**: `src/ChingSerials.Core/Automation/`
- **Scope Milestone**: v1.0 (`QuickCommandStore`, `QuickCommandSequenceRunner`, `PeriodicSender`); v1.1 (`AutoReplyTap`, `AutoReplyRule`, `IAutoReplyRuleStore`, `SendHistoryStore`); v2.0 interactive `Send + Expect` sequences (`IInteractiveSequenceRunner`, `ISequenceDefinitionStore`) are specified in [Spec 11](11-sequence-runner.md).

---

## 1. Scope & Non-Goals

- **Owns (v1.0)**:
  - **Quick Commands (`QuickCommandGroup`, `QuickCommand`, `QuickCommandsDocument`, `IQuickCommandStore`, `SscomQuickCommandParser`)**: Two-level group + command data model persisted as schema v2 JSON (with automatic lossless migration from v1 arrays). Supports group creation/rename/reorder/deletion, aliases, payload formats (`Text`/`Hex`/`Mixed`), per-command line ending/checksum/delay, optional shortcut slot (`1..9`), single-group and full JSON export, and JSON / SSCOM `.ini` import.
  - **Sequential Runner (`IQuickCommandSequenceRunner`, `SequenceRunStatus`)**: Executes an ordered sequence of quick commands with per-command or group-default inter-command delays, live step progress, and strict stop-on-disconnect/error safety.
  - **Periodic Sender (`IPeriodicSender`, `PeriodicSendOptions`)**: High-reliability timed transmission bound to an `IPortSession`, with strict stop-on-disconnect/error safety and optional repeat count limit.
- **Owns (v1.1 — Implemented)**:
  - **Send History (`SendHistoryEntry`, `ISendHistoryStore`, `SendHistoryStore`)**: Atomic-JSON persisted command history (`send-history.json`) supporting deduplication by `(Payload, Format)`, pin-to-top ordering, format/EOL/checksum restoration, deletion, and clear-unpinned while capping unpinned entries at 100.
  - **Auto-Reply (`AutoReplyTap`, `AutoReplyRule`, `AutoReplyDryRunMatch`, `IAutoReplyRuleStore`, `IAutoReplyEngine`)**: Declarative "when this RX arrives, send that" rules with text/regex/HEX matching, an independent reply encoding/format/checksum, optional delay, per-rule cooldown, optional lifetime fire cap, echo/rate loop guards, JSON rule import/export, and side-effect-free `EvaluateDryRun` testing. **Safety rule (binding)**: the engine master switch MUST default to **OFF** on every app launch and is never persisted as ON, so forgotten rules can never spam attached hardware unexpectedly.
- **Does NOT own**: Persisting JSON directly (delegates to `IAtomicJsonStore` in `Storage`), or UI panel rendering (lives in `App/Panels/`).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Automation;

// --- Quick Commands ---
public sealed record QuickCommandGroup(
    string Id,
    string Name,
    int Order = 0,
    int DefaultDelayMs = 100);

public sealed record QuickCommand(
    string Id,
    string Name,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.None,
    string? ChecksumProviderId = null,
    string GroupName = "Default",
    int Order = 0,
    int? ShortcutSlot = null, // 1..9 for Ctrl+1..9
    string? GroupId = null,
    int? DelayAfterMs = null)
{
    public SendRequest ToSendRequest(FrameOrigin origin = FrameOrigin.User) => new(
        Payload,
        Format,
        Encoding,
        Format == PayloadFormat.Hex ? LineEndingKind.None : LineEnding,
        ChecksumProviderId,
        origin); // v2.1 (M11, ADR-0010): User default (manual clicks / Ctrl+1..9); QuickCommandSequenceRunner passes Automation
}

public sealed record QuickCommandsDocument(
    int SchemaVersion,
    IReadOnlyList<QuickCommandGroup> Groups,
    IReadOnlyList<QuickCommand> Commands);

public interface IQuickCommandStore
{
    IReadOnlyList<QuickCommandGroup> GetGroups();
    IReadOnlyList<QuickCommand> GetAll();
    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);
    Task UpsertGroupAsync(QuickCommandGroup group, CancellationToken ct = default);
    Task RenameGroupAsync(string groupId, string newName, CancellationToken ct = default);
    Task DeleteGroupAsync(string groupId, bool deleteCommands = false, CancellationToken ct = default);
    Task ReorderGroupsAsync(IReadOnlyList<string> orderedGroupIds, CancellationToken ct = default);
    Task UpsertAsync(QuickCommand command, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);
    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);
    Task MoveCommandsToGroupAsync(IReadOnlyList<string> commandIds, string targetGroupId, CancellationToken ct = default);
    Task ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);
    Task<int> ImportSscomAsync(string filePath, string? targetGroupName = null, CancellationToken ct = default);
    Task ExportAsync(string filePath, CancellationToken ct = default);
    Task ExportGroupAsync(string filePath, string groupId, CancellationToken ct = default);
}

// --- Sequential Group Runner ---
public readonly record struct SequenceRunStatus(
    bool IsRunning,
    int CurrentIndex,
    int TotalCount,
    string? CurrentCommandId,
    string? CurrentCommandName);

public interface IQuickCommandSequenceRunner : IAsyncDisposable
{
    SequenceRunStatus Status { get; }
    event EventHandler<SequenceRunStatus>? StatusChanged;

    void Start(IPortSession session, IReadOnlyList<QuickCommand> commands, int defaultDelayMs = 100);
    Task StopAsync();
}

// --- Periodic Sender ---
public sealed record PeriodicSendOptions(
    SendRequest Request,               // v2.1 (M11): PeriodicSender dispatches Request with { Origin = FrameOrigin.Automation }
    int IntervalMs,
    int? MaxCount = null); // null = infinite until stopped

public readonly record struct PeriodicSendStatus(
    bool IsRunning,
    long SentCount,
    int IntervalMs,
    int? MaxCount);

public interface IPeriodicSender : IAsyncDisposable
{
    PeriodicSendStatus Status { get; }
    event EventHandler<PeriodicSendStatus>? StatusChanged;

    void Start(IPortSession session, PeriodicSendOptions options);
    Task StopAsync();
}

// --- Auto-Reply (v1.1) ---
public enum AutoReplyMatchMode : byte
{
    Contains = 0, Equals = 1, StartsWith = 2, Regex = 3, HexPrefix = 4,
}

public sealed record AutoReplyRule(
    string Id,
    string Name,
    string MatchPattern,
    AutoReplyMatchMode MatchMode = AutoReplyMatchMode.Contains,
    bool CaseSensitive = false,
    TextEncodingKind MatchEncoding = TextEncodingKind.Utf8,
    string ReplyPayload = "",
    PayloadFormat ReplyFormat = PayloadFormat.Text,
    TextEncodingKind ReplyEncoding = TextEncodingKind.Utf8,
    LineEndingKind ReplyLineEnding = LineEndingKind.None,
    string? ReplyChecksumProviderId = null,
    int DelayMs = 0,
    int CooldownMs = 1000,
    int? MaxFires = null,
    bool IsEnabled = true)
{
    public SendRequest ToSendRequest(FrameOrigin origin = FrameOrigin.Automation); // Hex replies force LineEnding=None; v2.1 (M11) origin defaults to Automation
}

public sealed record AutoReplyDryRunMatch(
    AutoReplyRule Rule, byte[] ReplyBytes, byte[] ChecksumBytes);

public readonly record struct AutoReplyStatus(
    bool IsEnabled, long RepliesSent, long SuppressedReplies,
    string? LastRuleName, DateTimeOffset? LastReplyUtc);

public readonly record struct AutoReplyValidationResult(
    bool IsValid, string? ErrorKey = null, int? ErrorPosition = null);

public interface IAutoReplyEngine : ISessionTap, IAsyncDisposable
{
    AutoReplyStatus Status { get; }
    event EventHandler<AutoReplyStatus>? StatusChanged;

    void Attach(IPortSession session);
    void Detach();
    void SetRules(IReadOnlyList<AutoReplyRule> rules);
    void ResetCounters();
}

public interface IAutoReplyRuleStore
{
    IReadOnlyList<AutoReplyRule> GetAll();
    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);
    Task UpsertAsync(AutoReplyRule rule, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);
    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);
    Task<int> ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);
    Task ExportAsync(string filePath, CancellationToken ct = default);
}

// --- Send History (v1.1) ---
public sealed record SendHistoryEntry(
    string Id,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    LineEndingKind LineEnding = LineEndingKind.CrLf,
    string? ChecksumProviderId = null,
    bool IsPinned = false,
    DateTimeOffset LastUsedUtc = default);

public interface ISendHistoryStore
{
    IReadOnlyList<SendHistoryEntry> GetAll();
    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);
    Task RecordAsync(SendRequest request, CancellationToken ct = default);
    Task TogglePinAsync(string id, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);
    Task ClearUnpinnedAsync(CancellationToken ct = default);
}

// Pure, side-effect-free matcher (unit-tested without a session)
public static class AutoReplyMatcher
{
    public const int MaxDelayMs = 60_000;
    public const int MaxCooldownMs = 3_600_000;
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    public static bool Matches(AutoReplyRule rule, ReadOnlySpan<byte> payload);
    public static string Decode(AutoReplyRule rule, ReadOnlySpan<byte> payload);
    public static AutoReplyValidationResult Validate(AutoReplyRule rule, IChecksumRegistry? checksumRegistry = null);
    public static bool IsValid(AutoReplyRule rule, out string? errorKey);
    public static IReadOnlyList<AutoReplyDryRunMatch> EvaluateDryRun(
        IReadOnlyList<AutoReplyRule> rules,
        ReadOnlySpan<byte> payload,
        IChecksumRegistry? checksumRegistry = null);
}
```

---

## 3. Core Flows

### Periodic Send Loop (`PeriodicSender`)
1. Validate `IntervalMs >= 10` (clamp or reject `< 10 ms` to avoid starving the thread pool / USB stack) and `session.State == SessionState.Connected`.
2. Pre-validate `SendRequest` (e.g., valid Hex syntax) BEFORE starting the timer so invalid payloads fail immediately rather than spamming errors every 100 ms.
3. Use `PeriodicTimer(TimeSpan.FromMilliseconds(options.IntervalMs))` inside a background task:
   - On each tick, check `session.State == SessionState.Connected`; if disconnected/reconnecting, **automatically stop** (never queue up stale sends during an unplug!).
   - Call `await session.SendAsync(options.Request, ct)` (no overlapping ticks — next tick waits until current send completes).
   - Increment `SentCount`, raise `StatusChanged`, and auto-stop once `MaxCount` is reached.
4. Also subscribe to `session.StateChanged`: leaving `Connected` immediately stops the periodic sender and notifies UI.

### Auto-Reply Loop (`AutoReplyTap`)
`AutoReplyTap` implements `IAutoReplyEngine` (which inherits `ISessionTap`) and is attached to the session fan-out via DI.

1. **Zero-blocking `OnFrame` & armed gate**: `OnFrame` checks a volatile fast-path flag and returns immediately when disarmed or disposed. When armed, `Tx` payloads are recorded zero-copy (`ReadOnlyMemory<byte>`) into a bounded 32-entry recent-send ring, and `Rx` frames are handoff-enqueued (`TryWrite`, O(1)) into a bounded RX channel (`Capacity = 512`, `DropOldest`) so regex or decoding work never stalls `PortSession` or `FileRecorderTap`.
2. **Disconnect auto-disarm**: `Attach(session)` subscribes to `session.StateChanged`; leaving `SessionState.Connected` (disconnect, unplug, or auto-reconnect) immediately disarms `IsEnabled = false`, cancels all in-flight delayed replies via a per-arm `CancellationTokenSource`, and drains pending queues.
3. **Precompiled RX matching & echo suppression**: `SetRules` pre-parses `HexPrefix` byte arrays and pre-compiles `Regex` instances once. The background matcher decodes each frame at most once per encoding (`FrameDecodeCache`) and evaluates enabled rules (`Contains`/`Equals`/`StartsWith`/`Regex`/`HexPrefix`, supporting `Text`/`Hex`/`Mixed` replies). Only when at least one enabled rule matches is the 500 ms echo suppression window checked — preventing unrelated manual TX echoes from inflating `SuppressedReplies`.
4. **Enqueue guards & quota refund**: an enqueue is rejected (counting `SuppressedReplies`) when the rule's `MaxFires` cap is reached, its `CooldownMs` has not elapsed, or the global sliding window exceeds 50 replies / 1 s (using monotonic `TimeProvider` timestamps). If a reserved reply is later cancelled by disarm/disconnect or fails during `SendAsync`, its `MaxFires` slot is refunded (guarded by a counter generation so `ResetCounters()` is never corrupted).
5. **Non-blocking delayed scheduling & background send**: rules with `DelayMs == 0` enqueue directly into the bounded send channel (`Capacity = 256`); rules with `DelayMs > 0` schedule independently (bounded by `MaxPendingDelayed = 256`) using `Task.Delay(..., TimeProvider, linkedArmToken)` so a slow delayed rule never head-of-line blocks immediate rules, and disarming cancels pending delays instantly. One single-reader send worker calls `session.SendAsync(rule.ToSendRequest())` (which applies line ending first, then checksum).
6. **Counters**: successful sends increment `RepliesSent` and set `LastRuleName`/`LastReplyUtc`; both counters and `IsEnabled` surface through `StatusChanged`.

---

### TX Arbitration Gate (`TxArbitrationGate`)

UI-free async mutual-exclusion gate used by `SessionWorkspace` to serialize every automated TX transition (interactive sequence, periodic send, quick-command group run, Auto-Reply arming).

```csharp
public sealed class TxArbitrationGate : IAsyncDisposable
{
    bool IsDisposed { get; }
    CancellationTokenSource? TryCreateLinkedSource(CancellationToken ct);   // null once disposed
    Task<TxArbitrationLease?> TryEnterAsync(CancellationToken ct = default); // null once disposed / while disposing
    ValueTask DisposeAsync();                                                // cancels waiters + owners' tokens, drains the gate
}
public sealed class TxArbitrationLease : IDisposable { CancellationToken Token { get; } }
```

- Disposal is a normal outcome, never an exception: late fire-and-forget callers (e.g. Auto-Reply arming during tab close) receive `null` and no-op, so no `ObjectDisposedException` or unobserved task exception can occur.
- `ct` cancellation on a live gate still throws `OperationCanceledException`.

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Port disconnects or unplugs while periodic send is active** | Immediately stops `PeriodicSender` cleanly and raises `StatusChanged(IsRunning: false)` — never fires bursts on reconnect. |
| **Send takes longer than `IntervalMs`** (e.g., 10 ms interval sending 1 KB at 9600 baud) | `PeriodicTimer` naturally avoids overlapping concurrent sends; never spawns runaway parallel `WriteAsync` tasks. |
| **Calling `Start()` while already running** | Stops previous loop cleanly before starting the new loop. |
| **Duplicate `ShortcutSlot` (`Ctrl+1..9`)** | `UpsertAsync` clears the conflicting slot on the previous command so at most one command owns each hotkey. |
| **Corrupted quick-commands JSON file** | `LoadAsync` logs diagnostic warning, backs up corrupted file as `.corrupt`, and falls back to an empty list without crashing startup. |
| **Importing quick commands from another machine** | Validates JSON schema, regenerates colliding IDs when `merge == true`. |
| **Auto-Reply left armed from a previous session** | Master switch always resets to OFF on launch; rules persist but never fire until explicitly re-armed. |
| **Reply payload is echoed back as RX (loopback / device echo)** | Recent-send echo window suppresses identical RX within 500 ms; plus per-rule cooldown, optional fire cap, and a 50/s global rate window bound any residual loop. |
| **Replies chain across multiple rules** | RX-only matching plus echo suppression caps chain depth; rate window throttles bursts; counters expose suppression volume. |
| **Port disconnects with replies queued** | Worker re-checks `Connected` before sending and silently drops; disabling the switch drains the queue immediately. |
| **Pathological regex pattern** | Regex executes with a 100 ms timeout and fails closed (no match), never stalling the RX pipeline. |

---

## 5. Threading & Performance Budget

- `PeriodicSender` uses `System.Threading.PeriodicTimer` (zero `System.Timers.Timer` re-entrancy hazards).
- `QuickCommandStore` keeps an in-memory snapshot guarded by a short lock and delegates file persistence to `IAtomicJsonStore`.

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Automation/`)

- `QuickCommandOriginTests` (v2.1): `QuickCommand.ToSendRequest()` yields `FrameOrigin.User`; `QuickCommandSequenceRunner` sends with `FrameOrigin.Automation`; `PeriodicSender` frames carry `Automation`; `AutoReplyTap` replies carry `Automation`.
- `PeriodicSenderTests`:
  - Sends exact `MaxCount` frames and auto-stops.
  - Stops automatically when `IPortSession` transitions from `Connected` to `Disconnected` or `Reconnecting`.
  - Rejects `IntervalMs < 10` and invalid Hex payloads immediately before starting.
  - Calling `StopAsync()` mid-run exits cleanly without exceptions.
- `QuickCommandStoreTests`:
  - CRUD + reorder + persistence round-trip via temp folder.
  - Assigning an existing `ShortcutSlot` cleanly reassigns it from the previous command.
  - Export + Import (merge & replace modes).
- `AutoReplyMatcherTests`:
  - Contains/Equals/StartsWith/Regex/HexPrefix matching, case sensitivity, empty-payload and invalid-pattern fail-closed.
  - `ToSendRequest` forces `LineEnding=None` for HEX replies.
  - `IsValid` rejects empty pattern, invalid regex/HEX, empty text reply, out-of-range delay/cooldown/fires.
- `AutoReplyTapTests` (fake `IPortSession`):
  - Disabled-by-default ignores frames; enabled matching rule sends via `SendAsync`.
  - Echo of a just-sent payload is suppressed; per-rule cooldown and `MaxFires` throttle; disabled rule ignored.
  - Disable/detach drop replies; reset clears counters.
- `AutoReplyRuleStoreTests`:
  - CRUD + reorder + persistence round-trip; missing file loads empty; upsert normalizes defaults.
