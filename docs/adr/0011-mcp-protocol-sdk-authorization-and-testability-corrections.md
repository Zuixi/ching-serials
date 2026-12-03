# ADR-0011: MCP Protocol/SDK Corrections, Device-Bound Tab Grants & App-Testable Arbitration

- **Status**: Accepted (amends [ADR-0009](0009-mcp-dual-transport-and-safety-model.md) and [ADR-0010](0010-mcp-isolation-and-zero-side-effect-amendments.md); this ADR wins on the protocol, SDK, authorization, and test-placement points below)
- **Date**: 2026-12-03

## Context

A post-acceptance review of ADR-0009, ADR-0010, [Spec 12](../specs/12-mcp.md), and the M11 task plan against the shipped v2.0 code base, re-verified against the MCP `2026-07-28` specification and the official C# SDK `2.4.0`, found defects that would either fail at runtime or weaken the hardware safety model:

1. **Multi-connection pipe hosting**: `WithStreamServerTransport` registers a **singleton** `ITransport` in the DI container, so one container cannot serve multiple Named Pipe connections. This is the pattern ADR-0009 §1.1 describes, and the official issue [modelcontextprotocol/csharp-sdk#1172](https://github.com/modelcontextprotocol/csharp-sdk/issues/1172) confirms the singleton limitation.
2. **HTTP dual-era assumption**: the SDK's `HttpServerTransportOptions.SessionMode` defaults to `Stateless`; plain `Stateful` rejects modern `2026-07-28` requests with `-32022`. The code that serves both eras on one endpoint must explicitly set `StatefulForInitializeClients`, as documented by the SDK ([enum](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.AspNetCore.HttpServerSessionMode.html), [concepts](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/stateless/stateless.html)).
3. **Relay protocol compliance**: locally answered modern results must carry `resultType: "complete"` and cache hints (`ttlMs`, `cacheScope`); legacy connections must also have `notifications/initialized` replayed; unsupported versions must return `-32022` with `data.supported`; stdin EOF is the shutdown signal and Claude Code terminates the process tree 300 ms after closing it on Windows ([stdio](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio), [Claude Code MCP](https://code.claude.com/docs/en/mcp)).
4. **Tab grant ≠ device grant**: `McpTabAuthorizationSnapshot` authorizes a tab, not a physical device. With `PerTab` scope, an agent can `close` the tab and `open` a different COM port in the same tab, bypassing the user's device-level consent.
5. **Headless scope gap**: `McpPolicyProfile.PinnedPortSpec` is documented but not enforced by the policy gate; `--allow-write` / `--allow-hw-control` without `--port` would expose every port.
6. **Read-tier note side effect**: `serial_log(action="note")` is classified `Read`, but it writes Marker frames into the bounded 10,000-frame store and can evict real device frames. This conflicts with the "read-only observer" promise.
7. **Settings and connection hardening gaps**: `mcp.json` lacks an explicit current-user ACL/UNC rule and a field-level write contract; Emergency Pause cancellation ordering; connection identity, connection limits, and HTTP 401 throttling; launcher absolute-path/signature checks; duplicate GUI launches.
8. **App-layer test gap**: the M11 plan routes arbitration, host election, HTTP, and pause tests through `ChingSerials.App` types, but `ChingSerials.IntegrationTests` references only `ChingSerials.Core`; the tests cannot compile as planned.
9. **Bounded-read and wall-clock gaps**: `serial_read` can live-lock when the first matching frame exceeds `max_bytes`; tail mode can miss frames appended between `CopyLatest` and reading `LatestSequenceId`; regex scans are not budgeted; `serial_send(expect)` and `serial_run_sequence` can exceed the host's 60 s per-call timeout.
10. **Bus Monitor provenance**: `BusMonitorSession.EmitMergedFrame` rebuilds the `DataFrame` without copying `Origin`, so MCP notes lose their `[MCP]` badge.

## Decision

### 1. Protocol and SDK corrections (normative)

1. **Per-connection SDK server for Named Pipes.** `McpPipeHost` MUST create one `McpServer` per accepted pipe connection:
   ```csharp
   var transport = new StreamServerTransport(pipe, pipe);
   var server = McpServer.Create(
       transport,
       serverOptions,
       loggerFactory,
       connectionScope.ServiceProvider);
   ```
   `McpServerOptions` is built once from the shared `McpCatalog`. The accept loop creates the next `NamedPipeServerStream` immediately after accepting a connection, using `PipeOptions.FirstPipeInstance | CurrentUserOnly | Asynchronous` for the first instance and `CurrentUserOnly | Asynchronous` for the rest. `WithStreamServerTransport` MUST NOT be used for the multi-connection pipe host. A dedicated `McpConnectionCts` is cancelled on pipe EOF/error and disposed with the server.
2. **Explicit HTTP dual-era mode.** `McpHttpHost` MUST set `SessionMode = HttpServerSessionMode.StatefulForInitializeClients` (not rely on the default), keep `EnableLegacySse = false`, and retain explicit `Origin` / `Host` validation in middleware. The SDK's `MapMcp` result must be re-probed on .NET 11 with `TreatWarningsAsErrors`; an M11.0 spike records the exact version and result.
3. **Relay local-answer contract.** Local `server/discover`, `tools/list`, `resources/list`, `resources/templates/list`, `prompts/list`, and `ping` answers MUST include `resultType: "complete"`; the cacheable ones MUST include `ttlMs` and `cacheScope`. Unsupported versions MUST return `-32022` with `data.supported`. Legacy connections MUST have both the cached `initialize` response and `notifications/initialized` replayed. On `stdin` EOF, cancel pending work, close the pipe, and exit within 250 ms (Claude Code kills the tree after 300 ms). `ERROR_PIPE_BUSY` means "instances full", not "no GUI"; it must not trigger a GUI launch.
4. **Do not assume .NET 11 support.** SDK `2.4.0` ships `net8.0` / `net9.0` / `net10.0` assets ([NuGet](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.4.0)). Consuming `net10.0` from `net11.0-windows` is expected to roll forward, but it is not an official support statement; M11.0 must prove a zero-warning build and publish.

### 2. Authorization and hardening (normative)

1. **Device-bound tab grants.** `McpTabAuthorizationSnapshot` gains `DeviceFingerprint`. Clicking the tab MCP badge snapshots the connected device's `DeviceIdentity.Fingerprint`. `serial_connection(action="open")` on an existing tab MUST match that fingerprint; a mismatch returns `TAB_MCP_NOT_AUTHORIZED`, and the user must re-authorize. `reconnect` may use the snapshot fingerprint, then a unique VID/PID **of the same authorized device**, then the original port name; it MUST NOT resolve to a different physical device. `serial_discover` reports `mcp_authorized: false` when the current device no longer matches the grant.
2. **Headless pinned-port enforcement.** When `PinnedPortSpec` is non-null, the policy gate allows only that port for `serial_connection open` / `reconnect` and exposes only it in `serial_discover`. `--allow-write` and `--allow-hw-control` require `--port`; `create_tab` requires `--all-ports`. A headless process is a separate authorization boundary and does not inherit GUI consent.
3. **Notes require write consent.** `serial_log(action="note")` requires `AllowWrite` (not `AllowRead`). A future annotate-only tier may split this, but v2.1 keeps the write tier as the simplest fail-closed rule. Notes are still bounded per tab and never evict device frames silently.
4. **`mcp.json` integrity.** All UI writes use `IMcpSettingsStore.UpdateAsync(s => s with { ... })`; no caller writes a whole stale `McpSettings` snapshot. Add a monotonic `Revision` to detect stale whole-record writes. Apply a current-user DACL to `mcp.json`, `mcp.json.lock`, and `captures/` in both installed and Portable modes, and reject or warn on a UNC/remote `DataDirectory`. Emergency Pause MUST cancel `ServerCts` synchronously **before** persisting; if persistence fails, the in-memory pause stays active and the UI reports the storage error.
5. **Connection identity and limits.** Record the pipe client process ID (for example `GetNamedPipeClientProcessId`) in the audit entry. Add an idle timeout and a per-connection wait cap (`max(1, ceil(MaxConcurrentWaits / 2))`). The 9th pipe connection receives a clear busy result rather than causing another GUI launch. HTTP 401 responses are rate-limited; token rotation stops the old listener before starting the new one; the token is never sent to a port that failed the `Host`/`Origin` checks.
6. **Launcher hardening.** Resolve the sibling `ChingSerials.App.exe` through `Environment.ProcessPath`'s directory, pass an absolute `lpApplicationName`, reject reparse points and other-user-writable directories, and verify the Authenticode signer when available. If a `ChingSerials.App` process already exists in this session but the pipe is not ready, do not launch a second GUI; return `GUI_UNAVAILABLE` and ask the user to enable MCP in the running window. The Explorer fallback runs on a dedicated STA thread.
7. **Lazy ASP.NET boundary.** Always-loaded types (`McpHostManager`, `App.xaml.cs`, DI registration) MUST hold only `IMcpHttpHost` (defined in Core/Protocol), never a concrete `McpHttpHost` field or static constructor. `McpHttpHost` is resolved from the factory only when HTTP is enabled. A test asserts that no `Microsoft.AspNetCore.*` assembly is loaded after startup with MCP disabled.

### 3. Correctness and testability (normative)

1. **Pure arbitration state machine.** Extract `McpTabArbiter` into Core (or `ChingSerials.Mcp.Protocol`): inputs are the user runner status, MCP runner status, other automation modes, `_mcpWriteActive`, `ReleasedForFlash`, and connection state; outputs are acquire/reject, lock order, `IsManualTxBlocked`, conflict source, and cancellation. `SessionWorkspace` delegates to it and only marshals UI. Table-driven tests run in `ChingSerials.Core.Tests` / `ChingSerials.Mcp.Tests` without WinUI.
2. **Host/HTTP test seams.** `McpHostManager` and `McpHttpHost` expose interfaces/adapters that can be tested from `ChingSerials.Mcp.Tests` and `ChingSerials.IntegrationTests`; do not require a WinUI app host. If an App-only assertion is unavoidable, add `ChingSerials.App.Tests` rather than pretending IntegrationTests can reference App.
3. **`serial_read` bounds.**
   - Scan budget: at most `2,500` frames or `2,000 ms` of regex CPU per request; exceed -> `SCAN_BUDGET_EXCEEDED` (or `truncated: true` with a diagnostic), never an unbounded scan.
   - `max_bytes` smaller than the first matching frame: return that frame truncated with `payload_truncated: true` and advance `next_seq`; never return an empty page with an unchanged cursor.
   - Tail mode: snapshot `highWater = LatestSequenceId` **before** `CopyLatest`, filter to `SequenceId <= highWater`, and set `next_seq = highWater`.
4. **Wall-clock budgets.** `serial_send(expect)` has a 55 s total budget (write timeout + expect). `serial_run_sequence` has a 55 s hard wall-clock deadline independent of per-step timeouts; delays/retries are clamped to the remaining budget. The host's 60 s per-call timeout is the outer limit.
5. **Bus Monitor provenance.** `BusMonitorSession.EmitMergedFrame` copies `source.Origin` (TX is still dropped). `AppendMarker` passes its origin. `serial_read` emits `origin` for Marker frames with `Origin == Mcp`.
6. **Exact layout.** `Unsafe.SizeOf<DataFrame>()` MUST be exactly `48` on x64; `Origin` is appended after `ChannelId`; a source guard rejects positional `Deconstruct` on `DataFrame`.

### 4. M11 sequencing (no M12)

M11 remains one milestone. Insert **M11.0 SDK spike** before `M11.1a`; it is a time-boxed 2–3 day task, not a deliverable feature. The rest of `M11.1a`–`M11.6` stays as planned, with the corrections above folded into the existing tasks. There is no M12 document in this repository.

## Consequences

- **Positive**: the pipe host actually supports multiple agents; HTTP dual-era behavior is explicit and testable; device consent cannot be bypassed by closing and reopening a tab; headless write scope is pinned; read-only agents cannot evict frames; arbitration and pause logic become unit-testable without WinUI; `serial_read` cannot live-lock or lie about `next_seq`; MCP notes retain provenance on Bus Monitor.
- **Negative / Trade-offs**: one more ADR and a short spike before implementation; `McpSettings` gains a revision field; `serial_log note` moves to the write tier (agents that only have Read can no longer annotate); pipe hosting code is more explicit than the SDK's DI helper.
- **Neutral**: the 8-tool surface, `mcp.json` isolation, MCP-owned runner, `FrameOrigin`, and `ReleasedForFlash` designs are unchanged.

## References

- MCP specification `2026-07-28`: [base protocol / `_meta`](https://modelcontextprotocol.io/specification/2026-07-28/basic), [versioning](https://modelcontextprotocol.io/specification/2026-07-28/basic/versioning), [`server/discover`](https://modelcontextprotocol.io/specification/2026-07-28/server/discover), [caching](https://modelcontextprotocol.io/specification/2026-07-28/server/utilities/caching), [subscriptions](https://modelcontextprotocol.io/specification/2026-07-28/basic/patterns/subscriptions), [Streamable HTTP](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http), [stdio](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio), [tasks extension](https://modelcontextprotocol.io/extensions/tasks/overview).
- Official C# SDK `2.4.0`: [NuGet](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.4.0), [`HttpServerSessionMode`](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.AspNetCore.HttpServerSessionMode.html), [stateless/stateful concepts](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/stateless/stateless.html), [`McpServer.Create`](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.Server.McpServer.html), [multi-transport limitation #1172](https://github.com/modelcontextprotocol/csharp-sdk/issues/1172).
- Client lifecycle: [Claude Code MCP](https://code.claude.com/docs/en/mcp) (stdin close + 300 ms process-tree termination on Windows; no universal stdio auto-restart), [VS Code MCP configuration](https://code.visualstudio.com/docs/agents/reference/mcp-configuration) (`servers` shape, `.vscode/mcp.json`).
- Windows: [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects), [`PipeOptions`](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.pipeoptions?view=net-10.0), [`ProtectedData`](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.protecteddata?view=net-10.0), [`RegexOptions`](https://learn.microsoft.com/en-us/dotnet/api/system.text.regularexpressions.regexoptions?view=net-10.0), [`FileSystemAclExtensions`](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemaclesextensions?view=net-10.0).
