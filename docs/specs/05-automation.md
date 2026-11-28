# Spec 05: Automation Block (`ChingSerials.Core.Automation`)

- **Owned Directory**: `src/ChingSerials.Core/Automation/`
- **Scope Milestone**: v1.0 (`QuickCommandStore`, `PeriodicSender`); v1.1 (`AutoReplyTap` slot reserved only — do not implement Auto-Reply in v1.0).

---

## 1. Scope & Non-Goals

- **Owns (v1.0)**:
  - **Quick Commands (`QuickCommand`, `QuickCommandGroup`, `IQuickCommandStore`)**: Managing saved reusable commands with friendly names, groups, format (`Text`/`Hex`), per-command line ending, per-command checksum, and optional shortcut slot (`1..9`).
  - **Periodic Sender (`IPeriodicSender`, `PeriodicSendOptions`)**: High-reliability timed transmission bound to an `IPortSession`, with strict stop-on-disconnect/error safety and optional repeat count limit.
- **Owns (v1.1 — Deferred)**: `AutoReplyTap : ISessionTap` and `AutoReplyRule` (contract placeholder noted below for clean future extension; do NOT build UI or engine in v1.0. **Safety rule for v1.1**: Auto-Reply MUST always default to **OFF** on every app launch so forgotten rules never spam attached hardware unexpectedly).
- **Does NOT own**: Persisting JSON directly (delegates to `IAtomicJsonStore` in `Storage`), or UI panel rendering (lives in `App/Panels/`).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Automation;

// --- Quick Commands ---
public sealed record QuickCommand(
    string Id,
    string Name,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.CrLf,
    string? ChecksumProviderId = null,
    string GroupName = "Default",
    int Order = 0,
    int? ShortcutSlot = null) // 1..9 for Ctrl+1..9
{
    public SendRequest ToSendRequest() => new(Payload, Format, Encoding, LineEnding, ChecksumProviderId);
}

public interface IQuickCommandStore
{
    IReadOnlyList<QuickCommand> GetAll();
    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);
    Task UpsertAsync(QuickCommand command, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);
    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);
    Task ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);
    Task ExportAsync(string filePath, CancellationToken ct = default);
}

// --- Periodic Sender ---
public sealed record PeriodicSendOptions(
    SendRequest Request,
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

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Port disconnects or unplugs while periodic send is active** | Immediately stops `PeriodicSender` cleanly and raises `StatusChanged(IsRunning: false)` — never fires bursts on reconnect. |
| **Send takes longer than `IntervalMs`** (e.g., 10 ms interval sending 1 KB at 9600 baud) | `PeriodicTimer` naturally avoids overlapping concurrent sends; never spawns runaway parallel `WriteAsync` tasks. |
| **Calling `Start()` while already running** | Stops previous loop cleanly before starting the new loop. |
| **Duplicate `ShortcutSlot` (`Ctrl+1..9`)** | `UpsertAsync` clears the conflicting slot on the previous command so at most one command owns each hotkey. |
| **Corrupted quick-commands JSON file** | `LoadAsync` logs diagnostic warning, backs up corrupted file as `.corrupt`, and falls back to an empty list without crashing startup. |
| **Importing quick commands from another machine** | Validates JSON schema, regenerates colliding IDs when `merge == true`. |

---

## 5. Threading & Performance Budget

- `PeriodicSender` uses `System.Threading.PeriodicTimer` (zero `System.Timers.Timer` re-entrancy hazards).
- `QuickCommandStore` keeps an in-memory snapshot guarded by a short lock and delegates file persistence to `IAtomicJsonStore`.

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Automation/`)

- `PeriodicSenderTests`:
  - Sends exact `MaxCount` frames and auto-stops.
  - Stops automatically when `IPortSession` transitions from `Connected` to `Disconnected` or `Reconnecting`.
  - Rejects `IntervalMs < 10` and invalid Hex payloads immediately before starting.
  - Calling `StopAsync()` mid-run exits cleanly without exceptions.
- `QuickCommandStoreTests`:
  - CRUD + reorder + persistence round-trip via temp folder.
  - Assigning an existing `ShortcutSlot` cleanly reassigns it from the previous command.
  - Export + Import (merge & replace modes).
