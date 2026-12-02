# Milestone M10: Interactive Command Sequence Runner & v2.0 Release Gate (v2.0 P1)

- **Status**: `[x] Completed`
- **Dependencies**:
  - `M10.1` (Sequence Core) requires `M7.0` and can run **in parallel** with `M7.1–M7.3`, `M8.2`, and `M9.1` (zero overlapping files).
  - `M10.2` (App Panel & TX Arbitration) requires **`M9.2` + `M10.1`** (runs sequentially after `M8.3 -> M9.2` so shared `CoreServiceCollectionExtensions.cs`, `App.xaml.cs`, `SessionWorkspace.cs`, and `Strings/**` merge cleanly).
  - `M10.3` (v2.0 Release Gate) requires `M10.2` complete.
- **Required Reading**:
  - [Spec 11: Interactive Command Sequence Runner](../specs/11-sequence-runner.md)
  - [Spec 00: Shared Contracts (Invariant #5 `O(1)` `OnFrame`)](../specs/00-shared-contracts.md)
  - [Spec 05: Automation](../specs/05-automation.md)
  - [Spec 07: Workbench Shell (Mutual Exclusion & `IsManualTxBlocked`)](../specs/07-ui-workbench.md)
  - [Localization Standards](../standards/localization.md)

---

## Scope

Add a dedicated `SequenceRunnerPanel` (`IToolPanel`, `Order = 50`) backed by `IInteractiveSequenceRunner` (`Send -> Expect RX -> Delay / Retry / Loop / Single-Step`) with `O(1)` channel handoff, Arm-Before-Send background matching, full mutual exclusion with `AutoReply` / `PeriodicSender` / manual TX, and close out the v2.0 release gate.

---

## Tasks

### [x] M10.1 Core `InteractiveSequenceRunner` (Async Background Matcher) & `SequenceDefinitionStore`
- **Owned Paths**:
  - `src/ChingSerials.Core/Automation/InteractiveSequence*.cs`
  - `src/ChingSerials.Core/Automation/SequenceDefinition*.cs`
  - `tests/ChingSerials.Core.Tests/Automation/InteractiveSequenceRunnerTests.cs`
  - `tests/ChingSerials.Core.Tests/Automation/SequenceDefinitionStoreTests.cs`
  *(100% isolated file prefix — exposes `InteractiveSequenceServiceCollectionExtensions` wired into `CoreServiceCollectionExtensions.cs` during `M10.2`; leaves `QuickCommandSequenceRunner.cs` untouched.)*
- **Deliverables**:
  - Contracts (`SequenceFailurePolicy`, `SequenceStepExpectation`, `SequenceStep`, `SequenceDefinition`, `SequenceStepState` incl. `FailedQueueOverflow`, `SequenceStepResult`, `SequenceRunMode`, `InteractiveSequenceStatus`, `IInteractiveSequenceRunner`, `ISequenceDefinitionStore`).
  - `InteractiveSequenceRunner`:
    - Single-reader bounded `_rxQueue` (`Capacity = 4096`, `SingleReader = true`, `FullMode = Wait` paired strictly with non-blocking `Writer.TryWrite` — **never `DropOldest`** and **never touched by control-thread `TryRead`**).
    - **Monotonic `GateGeneration` (`Arm-Before-Send`)**: publishes `_activeGate` with `++_gateGeneration` before `SendAsync`; single background matcher discards stale frames with `item.Generation != gate.Generation`, maintains an `8 KB` per-step rolling RX window, and evaluates precompiled `AutoReplyMatcher` rules (`100 ms` regex timeout) off the session pipeline thread.
    - **Flag-Only Overflow and Timeout + Post-Terminal Admission Cutoff**: On `TryWrite == false` or `marker:data_loss:*`, `OnFrame` ONLY calls `gate.MarkOverflow()` (plus an `OverflowMarker` wake on data-loss) and **NEVER clears `_activeGate` or completes `gate.Tcs`**. Once `gate.HasTimedOut || gate.HasOverflow` is set, `OnFrame` stops admitting *new* post-deadline/post-overflow frames so the queue drains in finite time (`<= 4,096` already-queued in-time items). On `TimeoutMs` expiry the control thread ONLY calls `gate.MarkTimedOut()` and `TryWrite`s a `TimeoutMarker` — it must **not** `WhenAny` the gate with `Task.Delay`, and must **not** clear `_activeGate` because the timer fired. Only the background matcher completes the gate: an in-time queued reply still **Passes** (including when a `100 ms` regex is in flight); dequeuing `TimeoutMarker` completes immediately (`HasOverflow` -> **`FailedQueueOverflow`**, else **`FailedTimeout`**) without waiting for `!TryPeek`; after draining remaining items when full, `HasOverflow` beats `HasTimedOut`.
    - Explicit serialized concurrency (`_controlLock` + `_runGeneration`) for `StartAsync` (stops any prior run, launches background loop, and returns immediately — never awaiting full sequence completion), `StepNextAsync` (executes and awaits that single step; rejects calls during `RunningAll` or `IsStepInFlight`), `StopAsync`, finite/infinite loops (`LoopIntervalMs >= 10 ms` floor), and disconnect auto-abort.
  - `SequenceDefinitionStore`: atomic JSON persistence (`IStoragePaths.SequencesFilePath`), `.json` import/export, and `CreateFromQuickCommandGroup` converter.
  - Deterministic unit tests using `FakeTimeProvider`, synchronous zero-delay loopback echo, split-chunk responses, stale-generation discard, queued-reply-passes-despite-subsequent-overflow, queued-reply-passes-when-`TimeoutMs` fires during an in-flight regex (control thread does not complete the gate), `FailedQueueOverflow` preferred over `FailedTimeout` after a drained overflow, plain `FailedTimeout` when nothing arrives or when continuous non-matching RX chatter streams past `TimeoutMs`, and `100 ms` backtracking regex non-blocking verification.

### [x] M10.2 `SequenceRunnerPanel`, Step Editor & Complete TX / AutoReply Mutual Exclusion
- **Owned Paths**:
  - `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`
  - `src/ChingSerials.App/Panels/SequenceRunner/**`
  - `src/ChingSerials.App/Shell/SessionWorkspace.cs`
  - `src/ChingSerials.App/Blocks/SendComposer/**`
  - `src/ChingSerials.App/Panels/QuickCommands/**`
  - `src/ChingSerials.App/App.xaml.cs`
  - `src/ChingSerials.App/Strings/**`
- **Deliverables**:
  - Register `AddInteractiveSequenceCore()` in `CoreServiceCollectionExtensions.cs` and wire `IInteractiveSequenceRunner` into `SessionWorkspace`:
    - Starting `InteractiveSequenceRunner` stops `PeriodicSender`, stops `SequenceRunner` (`IQuickCommandSequenceRunner`), **disarms `AutoReply.IsEnabled = false`** (with non-blocking `InfoBar` notice if it was armed — **AutoReply stays OFF after completion, failure, or Stop and MUST NEVER auto-re-arm**), and sets `IsManualTxBlocked = true` (locking manual Send in `SendComposer`, `QuickCommandsPanel`, and `Ctrl+1..9` while `Mode != Idle`).
    - Starting `PeriodicSender` / `SequenceRunner` or arming `AutoReply` stops `InteractiveSequenceRunner`.
    - Include `InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle` in `SessionWorkspace.HasActiveWorkForCloseConfirmation`.
  - Lazy-loaded `SequenceRunnerPanel` (`Order = 50`), `SequenceRunnerView`, `SequenceRunnerViewModel`, and `SequenceStepEditDialog` (`Run / Stop / Step / Reset`, loop pill, drag-reorderable step cards with live `PASS (ms)` / `WAIT` / `TIMEOUT` badges, and one-click `Import from Quick Command Group`).
  - Full `en-US` and `zh-CN` localization parity (`LocalizationGuardTests` + `LocalizationParityTests`).

### [x] M10.3 v2.0 Integration Polish, Packaging & Manual Release Matrix
- **Owned Paths**: `docs/tasks/M7-*.md`, `docs/tasks/M8-*.md`, `docs/tasks/M9-*.md`, `docs/tasks/M10-*.md`, `THIRD-PARTY-NOTICES.md`, `README.md`, `README-ZH.md`
- **Deliverables**:
  - Audit `THIRD-PARTY-NOTICES.md` against `Directory.Packages.props` (`ScottPlot.WinUI` / `SkiaSharp` notices).
  - Run `pwsh scripts/verify.ps1 -Release -Version 2.0.0` (0 warnings, all unit + architecture + localization + integration tests pass, unpackaged self-contained `win-x64` portable ZIP + SHA256SUMS verified).
  - Execute v2.0 manual smoke matrix:
    - Multi-tab concurrent connections + atomic port-lease conflict jump + active-work close confirmation (including cancel-and-reclose) + `SettingsWindow` live sync across tabs.
    - 921600 baud `Split` view (`ReceiveViewport` + `WaveformViewport` plotting `SEQ`, `V`, `T` on independent Y-axes simultaneously for 2 minutes with flat memory, plus layout restore across app restart).
    - Bus Monitor passive capture on `DEMO-BUS-A/B` (and dual USB-UART / `com0com` pair) verifying zero TX writes, `NullFrameStore` memory bound, `.bin` omission, and `[AliasA]/[AliasB]` log/CSV export.
    - Interactive Sequence `Send + Expect` pass, Auto-Reply auto-disarm, manual TX lockout, timeout retry, and single-step debugging.

---

## Verification Commands
```powershell
pwsh scripts/verify.ps1 -Milestone M10
pwsh scripts/verify.ps1 -Release -Version 2.0.0
```

## Handoff Notes
- M10.1 core landed in `src/ChingSerials.Core/Automation/InteractiveSequence*` and `SequenceDefinition*` (contracts, gate/matcher, runner partials, store, `AddInteractiveSequenceCore()`); 16 runner + 10 store tests in `Core.Tests/Automation` (`FakeSession`/`ManualTimeProvider` doubles live in `SequenceDefinitionStoreTests.cs` to keep each file ≤700 lines).
- Arm-before-send `GateGeneration`, flag-only overflow/timeout with post-terminal admission cutoff, and matcher-only gate completion match Spec 11; timeout fires only `MarkTimedOut()` + `TimeoutMarker`.
- M10.2 landed `Panels/SequenceRunner/**` (panel `Order = 50`, view, VM partials, drag-reorder step cards, step editor dialog, quick-group import) plus `Shell/SessionWorkspace.Sequence.cs` bidirectional TX arbitration and `IsManualTxBlocked` lockout in SendComposer/QuickCommands; `AddInteractiveSequenceCore()` is wired and the sequence store loads on workspace init.
- M10.3 fixed the `BusMonitorSession` `_reconnectCts` atomic initialization race (20/20 stress runs pass), audited `THIRD-PARTY-NOTICES.md` against `Directory.Packages.props`, updated `README.md`/`README-ZH.md`/`AGENTS.md`, and passed Debug x64 `--demo` `WM_CLOSE` smoke + `pwsh scripts/verify.ps1 -Milestone M10` + `pwsh scripts/verify.ps1 -Release -Version 2.0.0`. Hardware-only visual/physical dual-dongle manual checks remain operator-side before public tag release.
