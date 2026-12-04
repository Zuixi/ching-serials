# Milestone M11: Dual-Transport MCP Server & Agent Integration (v2.1)

- **Status**: `[x] Completed`
- **Dependencies** (strictly ordered unless noted):
  - `M11.0` (2–3 day SDK compatibility spike: .NET 11 + SDK `2.4.0`, per-connection pipe hosting, dual-era HTTP, schemas/subscriptions/output schema, publish footprint) is a hard prerequisite for `M11.1a`; no production code is kept from the spike.
  - `M11.1a` (Core contract extensions, zero-side-effect invariants) builds on v2.0 (`M10` complete). Useful on its own; changes no user-visible behavior.
  - `M11.1b` (SDK-free Core MCP domain) requires `M11.1a`.
  - `M11.2` (`ChingSerials.Mcp.Protocol` library + `ChingSerials.Mcp.Tests`) requires `M11.1b`.
  - `M11.3` (relay exe, detached launch, `--headless`, **read-only E2E slice**) requires `M11.2`.
  - `M11.4` (GUI host, workspace arbitration, `ReleasedForFlash`, lazy HTTP) requires `M11.2`; may run in parallel with `M11.3` (disjoint `Owned Paths`), but write tools are enabled end-to-end only after the `M11.3` read-only slice passes.
  - `M11.5` (Settings / badges / provenance / Emergency Pause UI) requires `M11.4`.
  - `M11.6` (packaging, `verify.ps1`, notices, E2E acceptance suite, v2.1 release gate) requires `M11.3` + `M11.5`.
- **Required Reading**:
  - [ADR-0009: Dual-Transport MCP & Safety Model](../adr/0009-mcp-dual-transport-and-safety-model.md) **as amended by** [ADR-0010: MCP Zero-Side-Effect Amendments](../adr/0010-mcp-isolation-and-zero-side-effect-amendments.md) and [ADR-0011: MCP Protocol/SDK Corrections, Device-Bound Tab Grants & App-Testable Arbitration](../adr/0011-mcp-protocol-sdk-authorization-and-testability-corrections.md) (ADR-0011 wins on protocol/SDK, authorization, and test-placement points; otherwise ADR-0010 wins)
  - [Spec 12: MCP Integration](../specs/12-mcp.md) (normative; §1.1 invariants `Z1`-`Z10` are acceptance criteria)
  - [MCP Protocol Reference](../references/mcp-protocol-reference.md)
  - [Spec 00](../specs/00-shared-contracts.md), [Spec 04](../specs/04-session.md), [Spec 05](../specs/05-automation.md), [Spec 06](../specs/06-storage.md), [Spec 07](../specs/07-ui-workbench.md), [Spec 08](../specs/08-ui-receive-viewport.md), [Spec 10](../specs/10-bus-monitor.md), [Spec 11](../specs/11-sequence-runner.md)
  - [Localization Standards](../standards/localization.md), [Test Strategy](../testing/test-strategy.md)

---

## Scope

Ship production-hardened AI agent integration for Ching Serials v2.1 **with zero side effects for users who never enable MCP** (Spec 12 §1.1):
- **Local desktop & WSL2 agents**: persistent, lazy `ChingSerials.Mcp.exe` (`stdio`) answering discovery locally from the shared `McpCatalog`, connecting over a session-and-Portable-scoped Named Pipe (`CurrentUserOnly` on server **and** client, pipe-based `FirstPipeInstance` election) to the GUI only when a call needs it, surviving GUI restarts/failover, and launching the GUI Job-Object-detached with `bInheritHandles = FALSE`.
- **Remote SSH / container / HTTP-only agents**: opt-in (`EnableHttpTransport = false` default), lazily constructed loopback Streamable HTTP (`127.0.0.1:11228/mcp` + best-effort `[::1]`), fail-closed DPAPI-protected Bearer token (`401`), strict `Origin` / `Host` (`403`), `256 KB` body cap.
- **8 tools** (`serial_discover`, `serial_connection`, `serial_read`, `serial_send`, `serial_run_sequence`, `serial_waveform_summary`, `serial_control_pins` mutation-only incl. `send_break`, `serial_log` notes + sandboxed capture), 2 static resources + 1 template with subscriptions, 2 prompts, untrusted-device `ServerInstructions`.
- Isolated `mcp.json` (locked read-modify-write, persisted Emergency Pause), per-tab **MCP-owned** sequence runner (user panel never touched), single lockout recompute with **user-always-wins**, commit/drain TX path, honest wire accounting (`marker:tx_aborted`), `ReleasedForFlash` surviving USB re-enumeration, `FrameOrigin` provenance (`[MCP]` badge on TX + agent notes).

---

## Tasks

### [x] M11.0 SDK Compatibility Spike (2–3 Days, No Production Code)
- **Owned Paths**: `patches/spike-mcp/**` (throwaway), `docs/references/mcp-protocol-reference.md` (record results only)
- **Deliverables**:
  - A minimal `net11.0-windows10.0.19041.0` console/app probe referencing `ModelContextProtocol` / `ModelContextProtocol.AspNetCore` `2.4.0` under `TreatWarningsAsErrors=true`; record the exact restore/build result and any `net10.0` roll-forward warnings.
  - **Per-connection pipe host**: 8 concurrent `NamedPipeServerStream` clients, each served by `McpServer.Create(new StreamServerTransport(pipe, pipe), options, loggerFactory, scope.ServiceProvider)`; verify `WithStreamServerTransport` cannot serve a second connection (issue #1172) and record the working pattern.
  - **Dual-era HTTP**: one `MapMcp("/mcp")` endpoint with `HttpServerSessionMode.StatefulForInitializeClients`; modern `server/discover`/`tools/call` (no session) and legacy `initialize`/`tools/call` (`Mcp-Session-Id`) both pass; `Origin` 403, token 401, `GET`/`DELETE` 405 for modern.
  - **Schema/runtime probes**: input schema `minimum`/`maximum`/`minLength`/`maxLength`, `UseStructuredContent` (`outputSchema` inferred + `structuredContent` emitted), `isError`, `subscriptions/listen` (`resourceSubscriptions` + `subscriptionId`), `tools/list` deterministic order, `server/discover` `resultType`/`ttlMs`/`cacheScope`.
  - **Footprint**: publish self-contained `win-x64` and record compressed/uncompressed delta against the ADR-0009 numbers.
  - **Exit criteria**: a short results section in [MCP Protocol Reference](../references/mcp-protocol-reference.md) with SDK version, probe outcomes, and any workaround; no spike code merged into `src/`.
  - **Gate**: `pwsh scripts/verify.ps1 -Docs` passes; no production project changes.
  - **Result (2026-12-03)**: all probes pass; details and the exact footprint numbers are recorded in [MCP Protocol Reference §7](../references/mcp-protocol-reference.md). Key correction: SDK `2.4.0` has **no `OutputSchemaType`**; use `[McpServerTool(UseStructuredContent = true)]` or `McpServerToolCreateOptions.UseStructuredContent` + `OutputSchema`.

### [x] M11.1a Core Contract Extensions & Zero-Side-Effect Invariants (No MCP Code)
- **Owned Paths**:
  - `src/ChingSerials.Core/DataFrame.cs`, `src/ChingSerials.Core/PipelineContracts.cs`
  - `src/ChingSerials.Core/Session/SessionContracts.cs`, `RawFrameStore.cs`, `NullFrameStore.cs`, `PortSession.cs`, `BusMonitorSession*.cs` (+ Bus Monitor contracts)
  - `src/ChingSerials.Core/Automation/AutomationContracts.cs`, `AutoReplyContracts.cs`, `PeriodicSender.cs`, `QuickCommandSequenceRunner.cs`, `InteractiveSequence*.cs`
  - `src/ChingSerials.Core/Storage/StorageContracts.cs`, `StoragePaths.cs`, `FileRecorderTap.cs`
  - `docs/specs/00-shared-contracts.md`, `docs/specs/04-session.md`, `docs/specs/05-automation.md`, `docs/specs/06-storage.md`, `docs/specs/10-bus-monitor.md`, `docs/specs/11-sequence-runner.md` (anti-drift; already updated by ADR-0010 — keep in sync with code)
  - `tests/ChingSerials.Core.Tests/**` (new and updated tests listed below; update `FakeSession` stubs)
- **Deliverables**:
  - `FrameOrigin { Unknown, User, Automation, Mcp }` as trailing `DataFrame.Origin` (default `Unknown`) and `SendRequest.Origin` (default `User`). Defaults: `QuickCommand.ToSendRequest(origin = User)` (**only** `QuickCommandSequenceRunner` passes `Automation`), `SequenceStep` / `AutoReplyRule` `Automation`, `PeriodicSender` stamps `Automation`, `SendComposer` stays `User`.
  - `PortSession` **commit/drain split** (`CommitFrame` under `_emitLock`, `DrainTaps` outside all locks); a **new** `SemaphoreSlim _writeLock` held only across `transport.WriteAsync` + `CommitFrame`; `SendWithResultAsync(request, ct)`, `SendRawWithResultAsync(payload, origin, ct)` (ct last, CA1068), `AppendMarker(text, origin)`; `SendAsync` / `SendRawAsync` delegate. `Origin == Mcp` writes cancelled/timed out after `WriteAsync` commit `marker:tx_aborted:<n>`.
  - `IRawFrameStore.CopyLatest(destination, maxCount)` and `ClearedThroughSequenceId` (`RawFrameStore`, `NullFrameStore`).
  - `IBusMonitorSession.AppendMarker(text, origin)` (merged store only; never touches either port).
  - `InteractiveSequenceRunner(string tapId)` ctor (default keeps `"interactive-sequence"`), `SequenceStepResult.TxSequenceId` / `BytesSent`, `StartTrackedAsync` -> generation-bound `SequenceRunHandle`, `ExecuteStepAsync` (no cursor mutation); existing `StartAsync` / `StepNextAsync` signatures **unchanged**.
  - `FileRecorderTap(string tapId)` ctor (default keeps `"file-recorder"`); `IStoragePaths.McpSettingsFilePath` + `CapturesDirectory` (path only; directories not created until used).
  - `WireTimeEstimator` (pure, `Core/Mcp` or `Core/Session` per Spec 12 §5.3) with unit tests across baud/parity/stop-bit combinations.
  - **Tests**: `DataFrameLayoutTests` (`Z10`: `Unsafe.SizeOf<DataFrame>() == 48` exactly + source guard that no production code calls positional `Deconstruct`), `PortSessionCommitDrainTests` (`Z4`: 50 ms blocking tap does not extend a concurrent writer; tap that sends synchronously does not deadlock; wire order == TX `SequenceId` order under 8 concurrent writers; `marker:tx_aborted` only for `Mcp`), `QuickCommandOriginTests` (`Z5`: click path, hotkey path, sequence runner path), `RawFrameStoreTests` (`CopyLatest` ascending tail, `ClearedThroughSequenceId` after `Clear()`), runner tests (`StartTrackedAsync` handle never reports a later generation; `ExecuteStepAsync` leaves cursor untouched; two runners with distinct tap IDs coexist on one session), `FileRecorderTapTests` / `FrameExporterTests` golden files (`Z6`).
  - **Gate**: `verify.ps1 -Fast` passes with **no** `ChingSerials.App` behavior change (App compiles unchanged except stub updates if required).

### [x] M11.1b SDK-Free Core MCP Domain (`src/ChingSerials.Core/Mcp/**`)
- **Owned Paths**:
  - `src/ChingSerials.Core/Mcp/**`
  - `tests/ChingSerials.Core.Tests/Mcp/**`
  - `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`
- **Deliverables** (Core references **no** `ModelContextProtocol*` / `Microsoft.AspNetCore*` package):
  - `McpSettings`, `McpAccessScope`, `McpOutputMode`, `IMcpSettingsStore` + `McpSettingsStore` (`mcp.json` envelope via `AtomicJsonStore`, `mcp.json.lock` exclusive lock file with jittered `2 s` retry, `UpdateAsync` reload-apply-sanitize-write with **field-level callbacks + monotonic `Revision`**, current-user DACL for `mcp.json`/lock/captures, UNC rejection/warning, DPAPI `CurrentUser` token with fixed entropy, undecryptable token -> `null`, missing file = defaults and **never created by reads**).
  - `McpErrorCodes`, `AgentResult<T>` (English `Message`), `McpCapability` (incl. `Capture`), authorization/runtime seams (`McpTabAuthorizationSnapshot.DeviceFingerprint`, `McpAuditEntry.ClientProcessId`), `McpAuditEntry` / `McpAuditLog` (10,000-entry redacted ring, records denials, `ConnectionId` + PID).
  - `McpPolicyGate` (deterministic 6 steps, global + per-connection `ceil(max/2)` rate, global + per-tab + per-connection wait slots; one slot per sequence; **device-bound PerTab grants**; **headless `PinnedPortSpec` enforcement**; `serial_log(note)` in `Write`), `McpOperationCoordinator` (`ServerCts` / `HttpCts` / `ConnectionCts` / `TabCts[id]`, fresh instance after every cancellation, `CancelTabOperation`; pause cancels synchronously before persistence).
  - `McpTabArbiter` pure state machine (inputs: user/MCP runner mode, automation modes, `_mcpWriteActive`, `ReleasedForFlash`, connection state; outputs: decision, conflict source, lock plan, `IsManualTxBlocked`), so the matrix is unit-testable without WinUI (ADR-0011 §3.1).
  - `FrameReadQueryEngine` implementing Spec 12 §6.4 **normatively** (filter-before-caps forward scan, `scanned_through_seq` / `next_seq`, tail high-water snapshot, `evicted_before`, `cleared`, attach-before-snapshot wait taps with `highWaterSeq` dedup, `WAIT_OVERFLOW`, settle matrix, `NonBacktracking` / `100 ms` regex, **2,500-frame / 2,000 ms scan budget**, **oversize-first-frame truncate-and-consume**, `strip_ansi`, baud-mismatch hint via `GarbledDataDetector`).
  - `ISerialAgentService` (plain C# facade consumed by `ChingSerials.Mcp.Protocol`), request/response DTOs for all 8 tools, `McpConnectionRequest`, `McpLineControlRequest` / `McpLineAction`, `ConnectionOperationResult`, `PinControlResult`.
  - `ArchitectureGuardTests`: `ChingSerials.Core` and the `ChingSerials.Core.Tests` dependency closure reference no `ModelContextProtocol*` / `Microsoft.AspNetCore*`.
  - **Tests**: 6-step policy matrix incl. Resources/Prompts and denied-call auditing; rate limits (global vs per-connection); wait-slot accounting (sequence holds one slot; per-connection cap); device-bound grant (close COM5 then open COM7 -> `TAB_MCP_NOT_AUTHORIZED`); headless pinned port (different port denied; write/hw without `--port` refused); `McpSettingsStoreTests` (`Z3`: never touches `settings.json`; concurrent `UpdateAsync` from two store instances loses no update; stale-snapshot window cannot roll back a regenerated token or `IsEnabled = false`; Revision increments; DPAPI round-trip; corrupt/undecryptable token -> `null`; `Sanitize` edge cases incl. `MaxConcurrentWaitsPerTab <= MaxConcurrentWaits`, invalid enums; pause cancels before a failing persist); query engine (5,000-frame history: tail, `since_seq = 4500`, filtered search across the whole buffer, truncation + `next_seq` round-trip never skips/repeats, `max_bytes` below one frame -> truncated frame + advanced cursor, Clear -> `cleared: true`, eviction -> `evicted_before`, tail race with `highWater`, TX-contains-pattern with `direction = rx` -> `timed_out`, gap injection between attach and snapshot, forced channel full -> `WAIT_OVERFLOW`, `marker:data_loss` -> overflow, scan budget -> `SCAN_BUDGET_EXCEEDED`); `McpTabArbiterTests` (full state-pair matrix, user-wins, lock order, `IsManualTxBlocked`); coordinator (pause/revoke mid-wait, fresh CTS after cancel, connection-scoped cancellation isolates other connections).

### [x] M11.2 `ChingSerials.Mcp.Protocol` Library & `ChingSerials.Mcp.Tests`
- **Owned Paths**:
  - `Directory.Packages.props` (add `ModelContextProtocol`, `ModelContextProtocol.AspNetCore`, `Microsoft.Extensions.Hosting` via CPM; Apache-2.0 / MIT only)
  - `ChingSerials.sln` (register `ChingSerials.Mcp.Protocol`, `ChingSerials.Mcp.Tests`)
  - `src/ChingSerials.Mcp.Protocol/**`
  - `tests/ChingSerials.Mcp.Tests/**`
- **Deliverables**:
  - `ChingSerials.Mcp.Protocol` (`net11.0-windows10.0.19041.0`, `Library`; references Core + `ModelContextProtocol`; **no** ASP.NET Core, **no** WinUI).
  - 8 `[McpServerTool]` wrappers in deterministic order with `ToolAnnotations` per Spec 12 §6.2, `[McpServerTool(UseStructuredContent = true)]` output schemas, input-schema bounds matching Spec 12 tables.
  - Static `McpCatalog` (tools, resources, templates, prompts, `ServerInstructions`) + `catalogHash` (SHA-256 of canonical JSON) advertised under `io.chingserials/catalogHash`.
  - `McpToolResultFactory`: `OutputMode.Full` (default; `structuredContent` + full bounded JSON in `text`) / `ConciseText` (`<= 2,048` chars); **never** keyed on protocol version; errors `isError: true` with `{ error_code, message, conflict_source? }`.
  - Resources (`serial://ports`, `serial://sessions`, template `serial://sessions/{tabId}/recent`) with `subscribe = true`, debounced `500 ms` updates; prompts `diagnose_boot_log`, `analyze_hex_protocol`.
  - `McpPipeHost` (`FirstPipeInstance | CurrentUserOnly | Asynchronous`, max 8 instances, **one `McpServer.Create(new StreamServerTransport(pipe, pipe), options, loggerFactory, connectionScope.ServiceProvider)` per accepted connection**; `WithStreamServerTransport` is not used; `ConnectionCts`, per-connection wait cap, idle timeout, client PID audit, 9th connection -> busy) + pipe-based election helper (primary / secondary retry `2 s` ± jitter / squatted detection via client `UnauthorizedAccessException`).
  - `McpSettingsWatcher` (`mcp.json`, `Changed | Created | Renamed`, `200 ms` debounce, slice-based restart decisions).
  - Relay message router (local-answer method set, legacy `initialize` cache/replay with relay-reserved id, pending-request bookkeeping for `GUI_UNAVAILABLE` on disconnect, catalog-hash skew -> `notifications/tools/list_changed` + proxy mode).
  - `ChingSerials.Mcp.Tests` (references Protocol + SDK; Core.Tests stays SDK-free): in-memory JSON-RPC dispatch for every tool incl. error paths, `tools/list` order + annotation snapshot, input schema bounds snapshot, catalog hash stable and equal between host and relay builds, `Full` vs `ConciseText` projection for both protocol eras, **8 concurrent pipe connections each served by its own `McpServer.Create`**, 9th -> busy, pipe election (two hosts -> one primary; primary exit -> secondary promotes), client `CurrentUserOnly` rejects foreign-owner pipe (simulated), router replay/skew/disconnect behavior, modern local `resultType`/cache hints and `-32022`, `Z2` assembly-load check (pipe host never loads `Microsoft.AspNetCore.*`).

### [x] M11.3 Companion `ChingSerials.Mcp.exe` (Persistent Lazy Relay, Detached Launch, `--headless`) — Read-Only E2E Slice First
- **Owned Paths**:
  - `ChingSerials.sln` (register `ChingSerials.Mcp`)
  - `src/ChingSerials.Mcp/**` (incl. its own `NativeMethods.txt` for CsWin32)
  - `tests/ChingSerials.Mcp.Tests/Relay/**`, `tests/ChingSerials.Mcp.Tests/Headless/**`
- **Deliverables**:
  - `ChingSerials.Mcp` (`net11.0-windows10.0.19041.0`, `SupportedOSPlatformVersion=10.0.17763.0`, `Exe`, `win-x64`), references Core + Protocol only.
  - Relay per Spec 12 §7.3: interactive console without `--headless` -> usage on `stderr`, exit `2`; local discovery answers (IDE start **never** launches the GUI) with modern `resultType`/cache hints and legacy `initialize` + `notifications/initialized` replay; GUI-requiring calls connect (`CurrentUserOnly`, `500 ms`) or check `mcp.json` (`MCP_DISABLED` / `GUI_UNAVAILABLE`) then run the single-thread launch workflow (`Local\ChingSerials.Mcp.Launch.<suffix>`, `AbandonedMutexException` = acquired, re-check pipe, **do not duplicate an existing session GUI**, sibling-exe absolute-path/reparse/signature check, launch, `20 s` readiness); `ERROR_PIPE_BUSY` does not trigger launch; survives GUI exit/failover; exits within **250 ms** of `stdin` EOF (exit `0`); strict `stdout` hygiene.
  - Detached launch per Spec 12 §7.4 (`IsProcessInJob` / breakaway query, `CreateProcessW` with `bInheritHandles = FALSE` and no std handles, `IShellDispatch2.ShellExecute` fallback on a **dedicated STA thread** preserving `--minimized`, Session 0 -> `GUI_UNAVAILABLE` suggesting `--headless`); integrity-level mismatch diagnostic; VS Code/Copilot no-breakaway job is an explicit test case.
  - `--headless` per Spec 12 §7.5 (`HeadlessSerialAgentService`, synthetic deterministic tab, `InitialDtr = InitialRts = false`, reads no settings files, `--allow-write` / `--allow-hw-control` **require `--port`**, `--all-ports` for `create_tab`).
  - **Read-only E2E slice (exit criterion of this task)**: relay -> pipe -> GUI stub host (from `M11.2` test fixtures) serving `serial_discover` + `serial_read`, plus headless `serial_discover` -> `serial_read` round-trip over real `stdio`.
  - **Tests**: pipe naming (session + Portable hash), relay local answers without any host, `MCP_DISABLED` / `GUI_UNAVAILABLE` without launching, single-flight launch under two concurrent relays (exactly one launch), relay survives host restart and replays legacy `initialize`, pending calls receive `GUI_UNAVAILABLE` on host exit, **client observes `stdout` EOF after relay exit while the launched process keeps running** (no inherited handles), headless synthetic tab resolution by `PortName` and fingerprint.

### [x] M11.4 GUI Host, Workspace Arbitration, `ReleasedForFlash` & Lazy HTTP
- **Owned Paths**:
  - `src/ChingSerials.App/ChingSerials.App.csproj` (add `ChingSerials.Mcp.Protocol` project reference + `ModelContextProtocol.AspNetCore`)
  - `src/ChingSerials.App/Mcp/**` (`Mcp/Http/**` is the **only** App folder allowed to reference `Microsoft.AspNetCore.*`)
  - `src/ChingSerials.App/Shell/TabShellContracts.cs`, `ISessionWorkspace.cs`, `SessionWorkspace*.cs`, `BusMonitorWorkspace*.cs`, `MainWindow.xaml.cs`, `src/ChingSerials.App/App.xaml.cs`
  - `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs` (registrations for `IMcpSettingsStore` and MCP domain services only)
  - `docs/specs/07-ui-workbench.md` (anti-drift; already updated by ADR-0010)
- **Deliverables**:
  - `ISessionWorkspace` MCP members per Spec 07 / Spec 12 §3.2 (`SendFromMcpAsync`, `SendAndExpectFromMcpAsync`, `RunSequenceFromMcpAsync` with `IProgress`, `ExecuteConnectionFromMcpAsync`, `ControlLineFromMcpAsync`, `AppendMcpNoteAsync`, `IsReleasedForFlash`, `IsMcpOperationActive`); `BusMonitorWorkspace.AppendMcpNoteAsync`.
  - **Delegate arbitration to the pure `McpTabArbiter`** from M11.1b; `SessionWorkspace` only marshals UI and acquires locks. The `McpTabArbiterTests` matrix (M11.1b) is the primary correctness gate; App-layer tests only cover binding/dispatch.
  - Lazily created per-tab MCP runner (`"mcp-interactive-sequence"`), attached on first use, disposed on tab close (`Z1`, `Z7`).
  - **Device-bound grant**: badge click snapshots `DeviceIdentity.Fingerprint`; `open`/`reconnect` cross-check `ExpectedDeviceFingerprint`; a manual user port change revokes or updates the grant; test close COM5 -> open COM7 -> `TAB_MCP_NOT_AUTHORIZED`.
  - **Bus Monitor origin**: `BusMonitorSession.EmitMergedFrame` copies `source.Origin`; `AppendMarker` passes its origin; test an MCP note keeps `[MCP]` after merge.
  - **Lease retention**: `SessionWorkspace.PortLease` must not unconditionally `ReleaseAllForTab` on `Disconnected` while `ReleasedForFlash` is active; keep the lease until reconnect, user connect, or tab close.
  - **Replace** the `_manualTxBlocked` overwrite in `SessionWorkspace.Sequence.cs` (`OnInteractiveSequenceStatusChanged`) with a single `RecomputeManualTxBlocked()` called from both runners and MCP begin/end; conflicting-TX safety net fires **only** for the user runner (`Z8`).
  - Lock order `_mcpWriteLock` -> `_txGate` (released before any I/O await); plain-send parity (coexists with Periodic / Auto-Reply; blocked by user interactive run, MCP runner, `ReleasedForFlash`, disconnect); `TAB_BUSY` + `conflict_source` for expect/sequence/connection/line control; **user-always-wins** hooks in `StartInteractiveSequenceAsync`, `StepInteractiveSequenceAsync`, `StartPeriodicSendAsync`, `StartQuickSequenceAsync`, `SetAutoReplyEnabledAsync(true)`; baud-scaled write timeout via `WireTimeEstimator`.
  - `ReleasedForFlash` per Spec 12 §6.3: cancel MCP op, `TAB_BUSY` for user run, `force_stop_automation`, snapshot incl. `DeviceIdentity`, **suppress auto-reconnect** (restore on reconnect), **keep port lease**, fingerprint -> unique VID/PID -> port-name resolution with `wait_for_port_ms` and `PORT_BUSY` retry, `restore_pins = false`; `open` with different config -> `ALREADY_CONNECTED`.
  - `GuiSerialAgentService : ISerialAgentService` (all 8 tools via `IUiDispatcher`, Bus Monitor read-only, `NO_WAVEFORM_PARSER`, MCP capture via `FileRecorderTap("mcp-capture")` under `CapturesDirectory` with quota/auto-stop).
  - `McpHostManager` root singleton: no pipe while disabled (`Z9`), pipe-based election via `McpPipeHost`, secondary-window state exposed for UI, `IsEmergencyPaused` from `mcp.json` applied across windows, coordinator cancellation on pause/disable/revoke/close/manual disconnect. Holds `IMcpHttpHost?` (never a concrete `McpHttpHost`) so ASP.NET Core is not loaded when HTTP is off (`Z2`).
  - `McpHttpHost` in `App/Mcp/Http/` constructed **only** when `IsEnabled && EnableHttpTransport && primary` (`Z2`); `SessionMode = HttpServerSessionMode.StatefulForInitializeClients` explicitly (SDK default is `Stateless`), `EnableLegacySse = false`, fail-closed token (`GetBearerToken` / `RegenerateBearerTokenAsync`, refuse to bind on persistence failure), `FixedTimeEquals`, `Origin` / `Host` middleware, `MaxRequestBodySize = 262_144`, 401 rate limit, header-redacted logging, stop-before-start restart on port/token/toggle; bind failure isolated from the pipe.
  - `--minimized` startup flag honored in `App.xaml.cs` / `MainWindow`.
  - **Tests** (App-layer / integration): `McpZeroSideEffectTests` (`Z1`, `Z8`, `Z9`), lockout recompute under interleaved runner/MCP transitions (via `McpTabArbiterTests`), user-wins cancellation returns `CANCELLED` with `conflict_source: "user_*"`, `Z7` user runner status unchanged across MCP expect + sequence, device re-bind denial, Bus Monitor `[MCP]` note survives merge, `Disconnected` during `ReleasedForFlash` keeps the lease. If a test needs WinUI types, add `ChingSerials.App.Tests`; do not force App references into `ChingSerials.IntegrationTests`.

### [x] M11.5 Settings AI/MCP UI, Badges, `ReleasedForFlash` Banner, `[MCP]` Provenance & Emergency Pause
- **Owned Paths**:
  - `src/ChingSerials.App/Blocks/Settings/**`, `Blocks/ConnectionBar/**`, `Blocks/BusMonitorBar/**`, `Blocks/ReceiveViewport/**`, `Blocks/SendComposer/**`, `Blocks/StatusStrip/**`
  - `src/ChingSerials.App/Panels/QuickCommands/**` (MCP lockout notice binding only)
  - `src/ChingSerials.App/Strings/**`
  - `docs/specs/08-ui-receive-viewport.md`, `docs/specs/10-bus-monitor.md` (anti-drift; already updated by ADR-0010)
- **Deliverables** (Spec 12 §8):
  - Settings -> AI / MCP: master switch + privacy notice, 4 capability checkboxes (incl. `Record Captures to Disk`; `serial_log(note)` is under Send & Run Sequences), scope radio, auto-launch + minimized toggles, output mode (`Full` / `Concise`), HTTP opt-in + port + masked token (Copy / Regenerate) + DPAPI/ACL note, templates (Claude Code, Cursor, VS Code **`servers`** shape, Generic `stdio`, **WSL2**, Streamable HTTP, `ssh -N -R` labeled for local Windows), live status (host role, pipe, HTTP, squat warning, pause/token persistence errors), **Test Local Endpoint**, last 50 redacted audit entries. All writes via `IMcpSettingsStore.UpdateAsync`.
  - Tab badges: `MCP` / `MCP (RO)` (PerTab, default off, not persisted), `MCP (All)` / `MCP (All · RO)` (AllPorts), disabled with tooltip in secondary windows. Clicking a PerTab badge stores the current `DeviceFingerprint`; a device change shows the badge off and requires re-authorization.
  - `ReleasedForFlash` banner with **Reconnect** in `ConnectionBar`.
  - `[MCP]` badge for TX **and** Marker frames with `Origin == Mcp` (`[MCP] note: <text>`); `ShowMcpBadge` computed in `FrameViewProjector` (unit-tested).
  - MCP-specific manual-TX lockout notice + **Stop AI operation** in `SendComposer` and Quick Commands (v2.0 sequence-runner notice unchanged).
  - `StatusStrip` states (`MCP`, `MCP :11228`, `MCP HTTP Error`, `MCP Paused`, `MCP (other window)`, `MCP pipe conflict`) + one-click **Emergency Pause** (persisted).
  - Full `en-US` / `zh-CN` parity (`LocalizationGuardTests` + `LocalizationParityTests`); no MCP UI visible while `IsEnabled == false` except the Settings section.

### [x] M11.6 Packaging, `verify.ps1`, Notices, Mandatory E2E Acceptance Suite & v2.1 Release Gate
- **Owned Paths**:
  - `scripts/verify.ps1`, `packaging/inno/ChingSerials.iss` (staging list only)
  - `tests/ChingSerials.IntegrationTests/Mcp/**`
  - `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs` (final project-graph rules)
  - `THIRD-PARTY-NOTICES.md`, `README.md`, `README-ZH.md`, `AGENTS.md`, `docs/architecture.md`, `docs/testing/test-strategy.md`, `docs/tasks/M11-mcp-integration.md`, `docs/tasks/README.md`
- **Deliverables**:
  - `verify.ps1`: add `M11` to `ValidateSet`, `$filterMap` (`FullyQualifiedName~Mcp|FullyQualifiedName~FrameOrigin|FullyQualifiedName~CommitDrain|FullyQualifiedName~DataFrameLayout|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization`), and the full-extra-gates milestone list; run `ChingSerials.Mcp.Tests` **conditionally when the project exists** (the M11 gate must not fail on pre-M11 checkouts); publish/stage `ChingSerials.Mcp.exe/.dll/.deps.json/.runtimeconfig.json` + `ChingSerials.Mcp.Protocol.dll` into `publish/win-x64`; smoke the **published** relay (local `tools/list` without a GUI, no GUI process spawned; `--headless serial_discover` round-trip); bundle footprint budget check against the ADR-0009 measured delta.
  - `ArchitectureGuardTests` final graph: Core / Core.Tests ban `ModelContextProtocol*` + `Microsoft.AspNetCore*`; `ChingSerials.Mcp.Protocol` and `ChingSerials.Mcp` ban `Microsoft.AspNetCore*` + WinUI / WindowsAppSDK; in `ChingSerials.App`, `Microsoft.AspNetCore` usings only under `Mcp/Http/**`. Add the assembly-load test: with MCP disabled, no `Microsoft.AspNetCore.*` assembly is loaded after startup.
  - `THIRD-PARTY-NOTICES.md`: Apache-2.0 attributions for `ModelContextProtocol*` (and any transitive packages newly shipped).
  - `docs/testing/test-strategy.md` + `AGENTS.md` manual matrix: Emergency Pause, dual-client contention, SSH reverse tunnel, `release_for_flash` with a renumbering ESP32/RP2040, HTTP port conflict, elevated-GUI vs non-elevated relay, IDE start without GUI launch.
  - **Mandatory acceptance integration tests** (`tests/ChingSerials.IntegrationTests/Mcp/**`, com0com where hardware is needed):
    1. **Contention & arbitration**: concurrent `send`/`send`, `send`/`sequence`, `sequence`/`sequence`, manual send during MCP plain send (both succeed, zero interleaved bytes), manual send during MCP sequence (blocked + notice), `close` / `pulse_reset` during MCP sequence (`TAB_BUSY` or `cancel_active_mcp_operation`), user starting Periodic during MCP sequence (MCP `CANCELLED`, `user_periodic`).
    2. **Pause & revoke**: Emergency Pause and badge revoke during a `30 s` `serial_read` wait and step N of `serial_run_sequence` -> immediate `PAUSED` / `CANCELLED`, no new MCP write afterwards; Pause persists across GUI restart and applies to a second window; a forced `mcp.json` write failure leaves the process paused.
    3. **Fail-closed HTTP**: missing/invalid token `401`, non-empty `Origin` `403`, bad `Host` `403`, **both protocol eras on the same endpoint** (`StatefulForInitializeClients`; modern no session, legacy `Mcp-Session-Id`), token rotation invalidates the old token (stop-before-start), port-occupied leaves pipe operational, HTTP off -> no `Microsoft.AspNetCore.*` assembly loaded (`Z2`).
    4. **Provenance & accounting**: MCP plain send, `expect`, and sequence alongside Periodic -> only MCP frames `Mcp`, Periodic `Automation`, manual QC click/hotkey `User`, agent note Marker `Mcp`; `bytes_sent` equals the recorded frame length; slow-baud oversized payload -> `PAYLOAD_TOO_LARGE`; forced write timeout -> `SEND_TIMEOUT` + `marker:tx_aborted`; Bus Monitor note survives merge with `Origin == Mcp`.
    5. **Settings isolation**: two processes interleaving `UpdateAsync`; window B with a stale snapshot closing after window A regenerates the token / disables MCP cannot roll either back; `settings.json` byte-identical before/after any MCP settings change (`Z3`); `Revision` rejects a stale whole-record write.
    6. **Failover & relay survival**: primary exits -> secondary promotes; relay stays alive, pending call gets `GUI_UNAVAILABLE`, next call succeeds against the new primary; concurrent relays launch exactly one GUI; an existing disabled GUI is not duplicated; pipe squat by a foreign-owner server is rejected by the relay; 8 concurrent pipes work and the 9th is busy; relay exits within 250 ms of stdin EOF; `ERROR_PIPE_BUSY` does not launch.
    7. **`ReleasedForFlash`**: auto-reconnect suppressed while released; port lease retained (second tab cannot open it; disconnect does not release it); device returning on a **different COM number** is resolved by fingerprint within `wait_for_port_ms`; `restore_pins` default leaves DTR/RTS untouched.
    8. **Authorization & read bounds**: PerTab close COM5 -> open COM7 -> `TAB_MCP_NOT_AUTHORIZED`; headless `--allow-write` without `--port` refuses; pinned port hides others; `serial_log(note)` with only Read -> `WRITE_DISABLED`; `max_bytes` below one frame advances `next_seq`; tail high-water never skips a newly appended frame; pathological filter -> `SCAN_BUDGET_EXCEEDED`; send+expect and a 32-step sequence cannot exceed 55 s.
    9. **Published bundle**: `publish/win-x64/ChingSerials.Mcp.exe` local `tools/list` (no GUI spawned), `--headless --port` round-trip, pipe round-trip against published `ChingSerials.App.exe`, both executables present in portable ZIP and installer staging.
  - Pass `pwsh scripts/verify.ps1 -Milestone M11` and `pwsh scripts/verify.ps1 -Release -Version 2.1.0`.

---

## Verification Commands
```powershell
pwsh scripts/verify.ps1 -Docs
pwsh scripts/verify.ps1 -Fast
pwsh scripts/verify.ps1 -Milestone M11
pwsh scripts/verify.ps1 -Release -Version 2.1.0
```

## Handoff Notes
- *(Pending implementation.)* 2026-12-03: plan re-cut into `M11.0`–`M11.6` after the zero-side-effect review captured in ADR-0010 (isolated `mcp.json`, MCP-owned runner, commit/drain emit, SDK-free Core + `ChingSerials.Mcp.Protocol`, pipe-based election, persistent lazy relay, 8 tools). ADR-0011 corrects the protocol/SDK assumptions (per-connection `McpServer.Create`, explicit `StatefulForInitializeClients`, relay modern/local lifecycle), adds device-bound PerTab grants, headless pinning, `serial_log(note)` write consent, `mcp.json` ACL/CAS/pause ordering, read/scan/wall-clock budgets, Bus Monitor origin copy, and the pure `McpTabArbiter`. Specs 00/04/05/06/07/08/10/11/12 already reflect the target contracts; implementers must keep them in sync with code. `M11.0` must pass before any `src/` MCP code is written.
- 2026-12-03: **M11.0 complete.** Throwaway probe (not retained): .NET 11.0.100 + SDK 2.4.0 builds with 0 warnings; 8 concurrent per-connection pipe servers pass and the 9th is rejected; hybrid HTTP serves modern + legacy; `WithStreamServerTransport` confirmed singleton; footprint delta reproduces ADR-0009 (+30.79 MB / +13.42 MB ZIP vs console baseline; MCP SDK itself +2.18 MB over ASP.NET). Results in [MCP Protocol Reference §7](../references/mcp-protocol-reference.md). Caveats: HTTP clients must accept both JSON and SSE; `OutputSchemaType` does not exist.
- 2026-12-03: **M11.1a complete.** Core contract extensions landed: `FrameOrigin`/`DataFrame.Origin` + `SendRequest.Origin`, commit/drain `PortSession` writes under `_writeLock`, `SendRawWithResultAsync`/`AppendMarker`, `IRawFrameStore.CopyLatest`/`ClearedThroughSequenceId`, tracked `InteractiveSequenceRunner`, `IStoragePaths.McpSettingsFilePath`/`CapturesDirectory`, and `WireTimeEstimator`. Key tests: `DataFrameLayoutTests` (48 bytes), `PortSessionCommitDrainTests`, origin/`CopyLatest` suites; `verify.ps1 -Fast` green.
- 2026-12-03: **M11.1b complete.** SDK-free Core MCP domain under `src/ChingSerials.Core/Mcp/**` (settings store with DPAPI/ACL/locked read-modify-write/`Revision`, 6-step policy gate, operation coordinator, `McpTabArbiter`, `FrameReadQueryEngine`, audit ring, all DTOs). Tests in `tests/ChingSerials.Core.Tests/Mcp/**`; `ArchitectureGuardTests` proves Core/Core.Tests reference and load no MCP SDK / ASP.NET Core.
- 2026-12-03: **M11.2 complete.** `ChingSerials.Mcp.Protocol` ships the static `McpCatalog`/`McpCatalogSnapshot` + hash, 8 tool wrappers with result projection, resources/templates/prompts + subscription hub, per-connection `McpServer.Create` `McpPipeHost` with election, settings watcher, and relay router. `ChingSerials.Mcp.Tests` covers schema/order/hash parity, 8 concurrent pipes, election, legacy replay/catalog skew/disconnect, and Z2.
- 2026-12-03: **M11.3 complete.** `ChingSerials.Mcp` companion exe implements the persistent lazy stdio relay, single-flight Job-Object-detached GUI launch, and the `--headless` stdio host (pinned port, 8N1, DTR/RTS low, no settings reads). Tests cover local discovery answers, GUI-not-launched, 250 ms class stdin-EOF exit, pending-call `GUI_UNAVAILABLE`, and headless discover round-trips.
- 2026-12-03: **M11.4 complete.** GUI host: `GuiSerialAgentService` (8 tools, Bus Monitor read-only, sandboxed capture), `McpHostManager` (no pipe while disabled, election, lazy fail-closed HTTP), and `SessionWorkspace` arbitration delegated to `McpTabArbiter` (user-wins, `ReleasedForFlash`, single lockout recompute). `App/Mcp/Http/**` is the only ASP.NET Core consumer; `ChingSerials.App.Tests` covers dispatch/arbitration wiring; the `_txGate` 1 ms timer race is fixed.
- 2026-12-03: **M11.5 complete.** Added Settings -> AI / MCP (`AiMcpSettingsView`/`ViewModel`, `McpConfigTemplateBuilder` with masked on-screen HTTP template & 7 client snippets, live status, endpoint probe, 50-entry audit list), tab MCP badges (`ConnectionBar`/`BusMonitorBar`), `ReleasedForFlash` banner, `[MCP]` provenance & `note:` rendering in `FrameViewProjector`, MCP manual-TX lockout + Stop AI in `SendComposer`/`QuickCommands`, clickable `StatusStrip` MCP indicator (via `IMcpSettingsNavigator`) + Emergency Pause, and full `en-US`/`zh-CN` parity (`App.Tests` 49/49).
- 2026-12-03: **M11.6 complete & v2.1.0 release gate passed.** `verify.ps1` hardened (MSBuild node/server guards, `--blame-hang-timeout 30s`, `dotnet format` timeout, Core/Mcp/App/Integration gates, staged `ChingSerials.Mcp.exe` + dual publish smoke tests + `<= 280 MB` footprint check at 233.7 MB uncompressed / 95.1 MB ZIP). `ArchitectureGuardTests` enforces the final project graph; the 9-group acceptance suite lives in `tests/ChingSerials.IntegrationTests/Mcp/**`; `pwsh scripts/verify.ps1 -Milestone M11` and `pwsh scripts/verify.ps1 -Release -Version 2.1.0` both exited `0` (artifact `dist/ChingSerials-2.1.0-win-x64-portable.zip`, SHA256 `1e25fbffd6a9a4bf84409c86aba719d4f1d6ef026037518f72d371f9d819e389`).
