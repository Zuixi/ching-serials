# Reference: Model Context Protocol (MCP) Specification & .NET Integration

> **Purpose**: Authoritative technical reference on the Model Context Protocol (MCP) specification, transport mechanics, security requirements, and official .NET SDK ecosystem to guide Ching Serials v2.1+ MCP design (prior to drafting an ADR and `docs/specs/12-mcp.md`).
>
> **Status**: Reference material (non-normative; MCP integration is accepted for v2.1 `M11` — see [ADR-0009](../adr/0009-mcp-dual-transport-and-safety-model.md) as amended by [ADR-0010](../adr/0010-mcp-isolation-and-zero-side-effect-amendments.md), [ADR-0011](../adr/0011-mcp-protocol-sdk-authorization-and-testability-corrections.md), and [ADR-0018](../adr/0018-mcp-http-optional-lan-bind.md), and [Spec 12](../specs/12-mcp.md); this document does not override them).
> **Verified against**: MCP Specification `2026-07-28` (and `2025-11-25` legacy era) and `ModelContextProtocol` C# SDK `v2.4.0` (verified 2026-12-02).

---

## 1. Protocol Overview & Architecture

The **Model Context Protocol (MCP)** ([modelcontextprotocol.io](https://modelcontextprotocol.io/)) is an open protocol that standardizes how AI host applications connect language models to external tools, data sources, and workflows over **JSON-RPC 2.0** (UTF-8 encoded).

### 1.1 Three-Party Role Model

```mermaid
flowchart LR
    subgraph Host["AI Host Application (IDE / Agent / Chat)"]
        H["Host Orchestrator"]
        C1["MCP Client 1"]
        C2["MCP Client 2"]
        H --> C1
        H --> C2
    end

    S1["MCP Server 1 (Ching Serials)"]
    S2["MCP Server 2 (Other Tool)"]
    HW["Serial Ports & Active Tabs"]

    C1 <-->|"JSON-RPC 2.0 (Streamable HTTP / stdio)"| S1
    C2 <-->|"JSON-RPC 2.0"| S2
    S1 <--> HW
```

- **Host**: The user-facing AI application (e.g., Claude Code, Cursor, VS Code Copilot, Antigravity). Manages model orchestration, user consent prompts, and security boundaries.
- **Client**: A protocol client maintained by the Host with a 1:1 connection to a specific MCP Server.
- **Server**: The service exposing domain capabilities (tools, resources, prompts). **Ching Serials acts as an MCP Server.**

### 1.2 Protocol Eras & Lifecycle Evolution

MCP protocol versions use ISO-8601 date strings (`YYYY-MM-DD`). Revision **`2026-07-28`** introduced a major architectural transition from sessionful to stateless requests:

| Era | Revisions | Handshake & Metadata | HTTP Sessions & Notifications |
|---|---|---|---|
| **Legacy** | `2024-11-05`, `2025-03-26`, `2025-06-18`, `2025-11-25` | Stateful `initialize` -> `notifications/initialized` handshake | `Mcp-Session-Id` header + `GET` SSE stream + `resources/subscribe` |
| **Modern** | `2026-07-28`+ | **Stateless** — no `initialize` handshake; every request carries `_meta` (`io.modelcontextprotocol/protocolVersion` and `io.modelcontextprotocol/clientCapabilities` are **required**; `io.modelcontextprotocol/clientInfo` is **optional**); servers MUST implement `server/discover` | No protocol-level sessions or `Mcp-Session-Id`; `GET` stream replaced by `POST subscriptions/listen`; server-initiated requests replaced by Multi Round-Trip Requests (`MRTR` / `InputRequiredResult`) |
| **Dual-Era** | Both | Server handles `server/discover` + per-request `_meta` statelessly AND still honors `initialize` for legacy clients | Recommended for real-world desktop tools so both older and current AI hosts interoperate seamlessly |

> **`clientInfo` correction**: Earlier drafts of this reference (and of ADR-0009) listed `clientInfo` as required per request. The `2026-07-28` specification makes `clientInfo` **optional**; only `protocolVersion` and `clientCapabilities` are mandatory in request `_meta`. A server must therefore never reject a request solely because `clientInfo` is absent (ADR-0011 §1.1).

Key rules in **`2026-07-28`**:
- Every result includes a required `resultType` (`"complete"` or `"input_required"` for MRTR).
- Version mismatches return JSON-RPC error code `-32022` (`UnsupportedProtocolVersionError`) with `data.supported` listing supported revisions.
- Discovery and list responses (`server/discover`, `tools/list`, `resources/list`, `resources/read`, `resources/templates/list`, `prompts/list`) implement `CacheableResult` with `ttlMs` and `cacheScope` (`"public"` | `"private"`).
- Resource-not-found uses standard JSON-RPC `-32602` (Invalid Params) instead of legacy `-32002`.
- Server error codes `-32020` to `-32099` are reserved for MCP specification errors (`-32020` `HeaderMismatch`, `-32021` `MissingRequiredClientCapability`, `-32022` `UnsupportedProtocolVersion`).

---

## 2. Server Primitives & Conventions

MCP defines three primary server-side primitives with distinct control models:

| Primitive | Control Model | RPC Methods | Intended Use in Serial Debugging |
|---|---|---|---|
| **Tools** | **Model-controlled** (LLM discovers & invokes; Host enforces human-in-the-loop approval) | `tools/list`, `tools/call` | Execute actions or filtered queries (e.g., list ports, read recent frames with filters, send payload, run `Send + Expect` sequence, release/reconnect port, toggle DTR/RTS) |
| **Resources** | **Application/user-controlled** (URI-addressed read-only context) | `resources/list`, `resources/templates/list`, `resources/read` | Expose passive snapshots via custom URIs (Ching Serials: `serial://ports`, `serial://sessions`, template `serial://sessions/{tabId}/recent`) |
| **Prompts** | **User-controlled** (explicitly triggered, e.g., slash commands) | `prompts/list`, `prompts/get` | Reusable diagnostic workflows (e.g., boot-log crash triage, protocol hex frame analysis) |

### 2.1 Tools: Schemas, Determinism, Annotations & Errors

1. **Tool naming**: 1–128 chars, case-sensitive, recommended characters `[A-Za-z0-9_.-]`, unique within the server.
2. **Deterministic ordering**: `tools/list` **SHOULD** return tools in a deterministic order to improve client caching and LLM prompt-cache hit rates.
3. **Schemas (`inputSchema` / `outputSchema`)**:
   - `inputSchema` **MUST** be a valid JSON Schema object (`"type": "object"` at root; defaults to JSON Schema `2020-12`). For parameterless tools, `{ "type": "object", "additionalProperties": false }` is recommended.
   - Optional `outputSchema` validates `structuredContent` (any JSON value). For backwards compatibility, tools returning `structuredContent` **SHOULD** also include serialized JSON in a `text` content block. Ching Serials follows this SHOULD by default in **every** protocol era (`OutputMode = Full`: `structuredContent` + full bounded compact JSON in `text`), because whether a host forwards `structuredContent` to the model is host behavior, not protocol era; a concise `<= 2 KB` text summary is an explicit opt-in (`OutputMode = ConciseText`) (Spec 12 §5.4, ADR-0010 §9).
4. **Tool Annotations (`annotations`)**: Optional behavioral hints (`title`, `readOnlyHint`, `destructiveHint`, `idempotentHint`, `openWorldHint`). Clients treat annotations from untrusted servers as untrusted hints; they complement — never replace — server-side authorization.
5. **Stateful operations in stateless MCP**: Because `2026-07-28` has no protocol-level sessions, cross-call state (such as a specific open tab or sequence run) is passed explicitly as opaque server-minted handles in tool arguments and results.
6. **Two error channels**:
   - **Protocol Errors** (JSON-RPC `error`): unknown tool, schema/request malformed, server failure.
   - **Tool Execution Errors** (`result.isError = true` with actionable text in `content`): port busy, port not connected, passive Bus Monitor write blocked, expect timeout, invalid hex string. Always use `isError: true` for recoverable domain errors so the model can self-correct.

### 2.2 Deprecated Features (Do Not Adopt in New Servers)

Per the `2026-07-28` [Deprecated Features Registry](https://modelcontextprotocol.io/specification/2026-07-28/deprecated.md):
- **HTTP+SSE transport (`2024-11-05`)**: Deprecated since `2025-03-26`; use **Streamable HTTP**.
- **Roots, Sampling, Logging (`notifications/message` / `logging/setLevel`)**: Deprecated in `2026-07-28` (SEP-2577). Log server diagnostics to `stderr` (stdio) or local app diagnostics/OpenTelemetry instead.
- **OAuth Dynamic Client Registration (RFC 7591)**: Deprecated in favor of Client ID Metadata Documents (only relevant for remote OAuth servers, not local loopback servers).

### 2.3 Official Extensions

Optional capabilities live under `capabilities.extensions`:
- **`io.modelcontextprotocol/tasks`** (SEP-2663): Asynchronous long-running tool invocations via polling (`tasks/get`, `tasks/update`). Relevant if long-running `Send + Expect` sequences or timed captures exceed normal single-call HTTP/tool timeouts.
- **`io.modelcontextprotocol/ui` (MCP Apps)**: Interactive HTML UI inside MCP hosts (not needed for Ching Serials, which already has a native WinUI 3 UI).

---

## 3. Transports & Local Security Requirements

MCP defines two standard transports:

### 3.1 `stdio` Transport

- The MCP client spawns the server as a child process and exchanges newline-delimited JSON-RPC messages over `stdin` and `stdout`.
- **Strict stream hygiene**: `stdout` **MUST** contain only valid MCP JSON-RPC messages (no embedded newlines, no debug logs). All diagnostics go to `stderr`.
- **Lifecycle**: Client initiates graceful shutdown by closing `stdin`; server **SHOULD** exit promptly on EOF.
- **Desktop GUI implication**: Spawning a full WinUI 3 GUI process per AI client via `stdio` does not share an open COM port with an existing user window. If `stdio` compatibility is needed for stdio-only hosts, the clean pattern is a tiny **stdio-to-local-IPC/HTTP bridge** (or subcommand) that forwards calls to the running Ching Serials GUI instance.

### 3.2 `Streamable HTTP` Transport

- Server exposes a **single HTTP endpoint** accepting `POST` (e.g., `http://127.0.0.1:<port>/mcp`).
- Client sends each JSON-RPC request as an HTTP `POST` with `Accept: application/json, text/event-stream` and required headers (`MCP-Protocol-Version`, `Mcp-Method`, and `Mcp-Name` for `tools/call` / `resources/read` / `prompts/get`; tool arguments that the transport chooses to mirror are carried in `Mcp-Param-<name>` headers, with non-ASCII/unsafe values encoded as `=?base64?<utf8-base64>?=`. A server that receives mirrored headers inconsistent with the JSON body returns `-32020` `HeaderMismatch`).
- Server responds with either:
  - `Content-Type: application/json` (single response), or
  - `Content-Type: text/event-stream` (SSE stream scoped to that request, carrying `notifications/progress` followed by the final JSON-RPC response, ideally with `X-Accel-Buffering: no`).
- Closing an SSE response stream signals request cancellation.
- **Session-mode split**: in the modern `2026-07-28` era there is **no** `Mcp-Session-Id`; every POST is self-contained. Legacy clients (`2025-11-25` and earlier) expect the server to mint and echo `Mcp-Session-Id` after `initialize`. A dual-era host must therefore run in an explicit "stateful for initialize clients" mode rather than the SDK's default stateless mode (`ADR-0011 §1.2`).
- Long-lived change notifications (e.g., port list changed, tab list changed) use `POST subscriptions/listen` returning an SSE stream (with optional `:\r\n` keep-alive comments). The request names the notification classes to listen for; legacy clients instead call `resources/subscribe` per resource URI.

```mermaid
sequenceDiagram
    participant Host as AI Host / Client
    participant App as Ching Serials (127.0.0.1/mcp)

    Host->>App: POST server/discover (MCP-Protocol-Version: 2026-07-28)
    App-->>Host: 200 OK (application/json: supportedVersions, capabilities)

    Host->>App: POST tools/call (Mcp-Name: serial_read)
    App-->>Host: 200 OK (application/json: DataFrame slice + structuredContent)

    Host->>App: POST tools/call (Mcp-Name: serial_run_sequence)
    App-->>Host: 200 OK (text/event-stream: progress... -> final result)
```

### 3.3 Mandatory Local Security Requirements

The MCP Streamable HTTP specification explicitly highlights local-server attack vectors (especially browser-based **DNS rebinding** and cross-origin requests hitting `localhost`):

1. **Loopback-by-default binding**: Local servers **SHOULD** bind strictly to `127.0.0.1` (and optionally `[::1]`) by default, never `0.0.0.0` without explicit opt-in and user acknowledgement (see [ADR-0018](../adr/0018-mcp-http-optional-lan-bind.md) for Ching Serials' confirmed opt-in LAN mode).
2. **Strict `Origin` validation (MUST)**: If an HTTP `Origin` header is present and not explicitly allowed, the server **MUST** return `403 Forbidden`. (Non-browser native MCP clients typically omit `Origin`; browser origins must be rejected unless explicitly whitelisted.)
3. **Authentication (SHOULD)**: Even on loopback, local multi-user or malicious local processes can probe known localhost ports. Using a generated per-instance or user-configured local bearer token (stored locally with user-only ACLs or copied into client config) prevents unauthorized local access.
4. **Human-in-the-loop & hardware safety**:
   - The specification mandates that servers validate all tool inputs, enforce access controls, rate-limit invocations, and sanitize outputs.
   - For physical serial hardware, default-off opt-in, clear UI badges showing active MCP access, and strict write gating are essential.

---

## 4. Official C# SDK & Licensing Assessment

Microsoft and the MCP organization maintain the official .NET SDK at [github.com/modelcontextprotocol/csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk).

### 4.1 NuGet Package Family (Verified `v2.4.0`, 2026-11-07)

| Package | License | Target Frameworks | Role & Dependency Impact |
|---|---|---|---|
| `ModelContextProtocol.Core` | **Apache-2.0** | `net10.0`, `net9.0`, `net8.0`, `netstandard2.0` | Minimal-dependency protocol types, JSON-RPC client, and low-level server APIs |
| `ModelContextProtocol` | **Apache-2.0** | `net10.0`, `net9.0`, `net8.0`, `netstandard2.0` | Adds `Microsoft.Extensions.DependencyInjection` and hosting extensions (`stdio` transport, `[McpServerTool]` attribute discovery) |
| `ModelContextProtocol.AspNetCore` | **Apache-2.0** | `net10.0`, `net9.0`, `net8.0` | Streamable HTTP server integration (`MapMcp()`). **Important caveat**: includes `<FrameworkReference Include="Microsoft.AspNetCore.App" />` |
| `ModelContextProtocol.Extensions.Tasks` | **Apache-2.0** | `net10.0`, `net9.0`, `net8.0`, `netstandard2.0` | Optional async Tasks extension (`io.modelcontextprotocol/tasks`) |

### 4.2 Compatibility & Architectural Caveats for Ching Serials

1. **License compliance**: **Apache-2.0** is explicitly permitted by Ching Serials license policy (MIT / Apache-2.0 / BSD / Ms-PL). Adding any package requires central registration in `Directory.Packages.props` and an attribution entry in `THIRD-PARTY-NOTICES.md`.
2. **Dual-era support is opt-in, not the default**: `ModelContextProtocol` `v2.4.0` can answer both modern (`2026-07-28`) and legacy (`2024-11-05` through `2025-11-25`) protocol versions, but its HTTP hosting default is **stateless only** (`HttpServerSessionMode.Stateless`): a legacy `initialize` is served for that single POST without a `Mcp-Session-Id`, so any session-dependent behavior requires the hybrid mode. Ching Serials MUST set `SessionMode = HttpServerSessionMode.StatefulForInitializeClients` explicitly (`ADR-0011 §1.2`) and MUST keep `EnableLegacySse = false` (legacy HTTP+SSE is deprecated). See [HttpServerSessionMode API](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.AspNetCore.HttpServerSessionMode.html) and [Stateless concepts](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/stateless/stateless.html).
3. **.NET 11 compatibility is not officially declared**: the `v2.4.0` packages ship `net8.0` / `net9.0` / `net10.0` (and `netstandard2.0` for the non-AspNetCore packages) assets only. `net10.0` assets are expected to roll forward onto `net11.0-windows10.0.19041.0`, but this is **unverified by the upstream project** and MUST be proven by the `M11.0` SDK compatibility spike (restore, build, pipe round-trip, dual-era HTTP round-trip, self-contained publish) before any production code depends on it (`ADR-0011 §1.6`).
4. **Per-connection servers for the Named Pipe**: `WithStreamServerTransport(...)` registers one `McpServer`/transport as a DI singleton, so a second concurrent pipe connection would share (and corrupt) the first connection's stream. The SDK API [issue #1172](https://github.com/modelcontextprotocol/csharp-sdk/issues/1172) tracks this. Ching Serials therefore constructs **one `McpServer` per accepted pipe connection** via `McpServer.Create(new StreamServerTransport(pipe, pipe), options, loggerFactory, connectionScope.ServiceProvider)` and never calls `WithStreamServerTransport` for the multi-client pipe host (`ADR-0011 §1.3`). The `McpServer.Create` overload is documented on the [McpServer API page](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.Server.McpServer.html).
5. **Core boundary preservation**: `ChingSerials.Core` must stay free of UI, ASP.NET Core, **and MCP SDK** dependencies (ADR-0010 §6). The SDK-free domain (policy, query engine, agent service interfaces) lives in `ChingSerials.Core/Mcp`; `[McpServerTool]` wrappers, catalog, and pipe hosting live in the `ChingSerials.Mcp.Protocol` class library (references `ModelContextProtocol`, never ASP.NET Core or WinUI); `ModelContextProtocol.AspNetCore` is referenced only by `ChingSerials.App` and used only under `src/ChingSerials.App/Mcp/Http/**`.
6. **Self-contained bundle size tradeoff**: Because `ModelContextProtocol.AspNetCore` pulls `Microsoft.AspNetCore.App`, adding it to an unpackaged self-contained WinUI 3 publish (`publish/win-x64`) will noticeably increase the portable ZIP and installer footprint. The measured delta is `+30.75 MB` uncompressed / `+13.40 MB` ZIP (ADR-0009 §3.4); re-measure in the `M11.0` spike and keep the `verify.ps1` publish smoke/bundle check.

### 4.3 Host Lifecycle Quirks That Shape the `stdio` Relay

A `stdio` MCP server is a child process owned by the AI host, and each host terminates that child differently. These are the verified behaviors the relay must survive (`ADR-0011 §1.4`):

| Host | Verified behavior | Consequence for `ChingSerials.Mcp.exe` |
|---|---|---|
| **Claude Code (Windows)** | On shutdown it closes the server's `stdin`, then terminates the **entire process tree** if the child has not exited after a short grace period (~300 ms). There is no universal auto-restart of a crashed `stdio` server. | The relay must exit promptly on `stdin` EOF (target `250 ms`) and must be **stateless**, so the host can restart it without losing anything. All durable state stays in the GUI / pipe. See [Claude Code MCP docs](https://code.claude.com/docs/en/mcp). |
| **VS Code / GitHub Copilot** | The extension host runs inside a Windows **Job Object without breakaway permission**; a child spawned from it cannot create its own breakaway GUI process. `Process.Start` from such a job inherits the restriction. | Launching the GUI from the relay must detect `IsProcessInJob` / job breakaway limits and fall back to the shell (`IShellDispatch2.ShellExecute` on an STA thread) when `CREATE_BREAKAWAY_FROM_JOB` is unavailable (`ADR-0011 §1.5`). See [Job Objects](https://learn.microsoft.com/windows/win32/procthread/job-objects). |
| **Cursor / other hosts** | Host-specific shutdown is not documented and some hosts kill only the direct child. | The relay is disposable; the Named Pipe host in the GUI is the durable endpoint. If a relay is orphaned, it must self-exit via idle timeout rather than holding a pipe instance forever. |

Ching Serials' answer is the **persistent lazy relay**: `ChingSerials.Mcp.exe` owns `stdio`, answers `server/discover` / `tools/list` / `resources/list` / `prompts/list` locally (so discovery never pays a GUI-launch cost), and forwards real calls over a session-scoped Named Pipe (`CurrentUserOnly`, `FirstPipeInstance` election). If the GUI is not running, the relay launches it and waits; if the GUI restarts, the relay reconnects because nothing session-specific is cached in the relay.

---

## 5. Prior Art: COMrade MCP Design Notes

Our primary MIT architectural reference, [COMrade](https://github.com/antoniovazquezblanco/Comrade) (`.NET 10` / WinUI 3, MIT — see [Competitive Survey](../competitive/competitive-survey.md)), already ships built-in MCP support for serial debugging. Key UX and safety lessons observed from its design:

1. **Shared GUI-tab execution**: Everything an AI assistant does executes inside COMrade's live tabs, so the user sees every command and device reply in real time and can type or intervene at any moment.
2. **Traffic provenance**: Data exchanged over a port is attributed by direction and actor (user typing vs. AI assistant vs. app), keeping auditability clear.
3. **Opt-in two-tier permission model (OFF by default)**:
   - Disabled completely until explicitly enabled in Settings.
   - **Per-tab mode**: Assistants may access only tabs where the user explicitly toggled **MCP** on in the tab toolbar.
   - **All-ports mode**: Assistants may enumerate and open any serial port on the machine.
4. **Exposed serial capabilities**: List/open ports, send commands and wait for replies, read terminal output, drive `DTR` / `RTS` / `Break`, and manage tab logging/clearing.
5. **Privacy caution noted by COMrade**: Because assistants read everything flowing through an enabled tab, credentials or passwords typed in that tab are also visible to the assistant — a risk that should be surfaced clearly in UI copy.

---

## 6. Design Implications & Mapping to Ching Serials Architecture

Ching Serials already has clean v2.0 seams that map naturally onto an MCP layer without modifying `PortSession`'s RX/TX hot path (see [Architecture](../architecture.md)):

| Existing Ching Serials Seam | Potential MCP Exposure | Safety / Architectural Notes |
|---|---|---|
| `IPortDiscoveryService` | Read-only tool / resource (`serial://ports`) | Returns `PortDescriptor` + `DeviceIdentity` (VID/PID/Serial) + cross-tab lease status (`IPortLeaseRegistry`) |
| `ISessionWorkspace` / Tab Registry | Read-only tab list + opaque `tabId` handles | Stateless `2026-07-28` calls pass `tabId` explicitly; never rely on implicit connection state |
| `IRawFrameStore` (`DataFrame`) | Read-only tool / resource (cursor by `SequenceId`, format as Text/HEX/HEX+ASCII) | Raw-first storage lets AI request either decoded text (UTF-8/GBK) or exact raw hex bytes losslessly; bound max bytes/frames per call to avoid flooding LLM context |
| `IWaveformEngine` (M8) | Read-only tool (latest samples / channel summary) | Compact statistical summaries (min/max/avg/latest per channel) are far more token-efficient than raw sample dumps |
| `IBusMonitorSession` (M9) | **Strictly read-only** (`ChannelId` 1 = A, 2 = B) | **MUST NEVER** expose TX, DTR/RTS, or sequence execution on Bus Monitor tabs (enforced structurally by `ReadOnlySerialTransportDecorator` and MCP policy) |
| `IPortSession.SendAsync` | Gated write tool (`readOnlyHint: false`, `destructiveHint: true`) | Routed through `ISessionWorkspace` arbitration (plain sends have parity with manual sends; `expect` / sequences / hardware control set the manual-TX lockout `IsManualTxBlocked`), optional checksums (`IChecksumProvider`), and TX frames recorded visibly in `RawFrameStore` with `FrameOrigin.Mcp` |
| `IInteractiveSequenceRunner` (M10) | Gated interactive tool (`Send + Expect` probe or saved sequence) | Runs on a **per-tab MCP-owned runner instance** (never the user's Sequence Runner panel) with Arm-Before-Send matching and bounded timeouts; long runs are capped at `55 s` with progress notifications instead of the Tasks extension in v2.1 |
| `IPortSession` Open/Close + `PinSignals` | Gated control tools (release/reopen for flashing, explicit `SetDtr`/`SetRts`, break) | Never implicitly toggle DTR/RTS on open; require explicit hardware-control authorization because DTR/RTS resets MCUs (ESP32/Arduino); pin **state** is read-only metadata in `serial_discover` |

### Decisions Settled in ADR-0009 / ADR-0010 / Spec 12 (v2.1 `M11`)

The design questions below were all resolved before implementation; this list is retained as rationale, not as open work:
1. **Transport topology**: Hosted inside `ChingSerials.App` — session-scoped Named Pipe (`CurrentUserOnly` on both ends, `FirstPipeInstance` election) for `stdio` via a persistent, lazy `ChingSerials.Mcp.exe` relay that answers discovery locally and launches the GUI only when a call needs it + opt-in, lazily constructed Streamable HTTP `:11228` (`127.0.0.1` default, or confirmed opt-in `0.0.0.0` per ADR-0018); no separate HTTP daemon.
2. **Permission granularity**: Master switch OFF, `PerTab` default vs. `AllPorts`, and independent `AllowRead` / `AllowWrite` / `AllowHardwareControl` / `AllowCapture` tiers stored in an isolated `mcp.json` (Spec 12 §2.1).
3. **Authentication & port selection**: Fixed default port `11228` (configurable, loopback by default with confirmed opt-in LAN `0.0.0.0`), fail-closed CSPRNG Bearer token stored DPAPI-protected, with Settings copy-paste templates (Spec 12 §7.1).
4. **Bundle footprint**: Measured `+30.75 MB` uncompressed / `+13.40 MB` ZIP for `ModelContextProtocol.AspNetCore`; accepted and codified as a `verify.ps1` publish smoke/bundle check (`M11.6`). ASP.NET Core assemblies are never loaded unless HTTP is enabled.
5. **Provenance markers**: `DataFrame.Origin` (`Unknown`/`User`/`Automation`/`Mcp`) fits existing struct padding at **0-byte overhead** (pinned by a layout test); manual Quick Command clicks are `User`; `origin` is emitted for TX frames and MCP agent-note markers in `serial_read` output (Spec 12 §3.1, §6.4).
6. **Tool surface**: 8 tools (`serial_discover`, `serial_connection`, `serial_read`, `serial_send`, `serial_run_sequence`, `serial_waveform_summary`, mutation-only `serial_control_pins` incl. `send_break`, `serial_log` notes + sandboxed capture), 2 static resources + 1 template with subscriptions, 2 prompts (Spec 12 §6).

---

## 7. M11.0 Spike Results (2026-12-03)

Probe source was a throwaway project and is not retained in the repository (nothing under `src/` or the solution was touched). All runs used `net11.0-windows10.0.19041.0`, SDK `11.0.100`, `ModelContextProtocol` / `ModelContextProtocol.AspNetCore` `2.4.0`, `TreatWarningsAsErrors=true` + `EnforceCodeStyleInBuild=true`.

| Probe | Result |
|---|---|
| Restore/build on .NET 11 | `0` warnings, `0` errors. The `net10.0` assets roll forward onto `net11.0-windows`; no compatibility warning surfaced. |
| `WithStreamServerTransport` DI lifetime | Resolving `ITransport` twice from the built provider returns the **same instance** -> confirmed singleton (issue #1172); it cannot back a second concurrent pipe connection. |
| Per-connection pipe host | `McpServer.Create(new StreamServerTransport(pipe, pipe, "spike-pipe"), options)` served **8 concurrent** `NamedPipeServerStream` clients; every client completed legacy `initialize` + `tools/call` with the correct isolated response. The 9th concurrent client timed out (max 8 instances), which the host maps to a busy result. |
| HTTP hybrid mode | `SessionMode = HttpServerSessionMode.StatefulForInitializeClients`: modern `server/discover` and `tools/call` succeeded with **no** `Mcp-Session-Id`; legacy `initialize` returned a session id and the subsequent `tools/call` with `Mcp-Session-Id` succeeded. Modern `GET` / `DELETE` returned `405`; foreign `Origin` `403`; missing token `401`. |
| Modern result shape | `server/discover` carried `resultType: "complete"`, `ttlMs: 0`, `cacheScope: "private"`. The SDK supplies these fields; the relay must reproduce them in local answers. |
| Schemas | `[Range(1,10)]` produced `minimum`/`maximum`; `[MinLength(2)]`/`[MaxLength(8)]` produced `minLength`/`maxLength`; `[McpServerTool(UseStructuredContent = true)]` advertised `outputSchema` and emitted `structuredContent`. **There is no `OutputSchemaType` API**; use `UseStructuredContent` (attribute) or `McpServerToolCreateOptions.UseStructuredContent` + `OutputSchema` (`JsonElement?`). |
| `tools/list` order | Stable across calls (`echo,bounded,fail,sized`). |
| `subscriptions/listen` | `200` + `text/event-stream`; the SDK requires `Accept` to include **both** `application/json` and `text/event-stream` (otherwise `-32000 Not Acceptable`). |
| Footprint (self-contained `win-x64`) | vs. a plain console baseline: **+30.79 MB** uncompressed, **+13.42 MB** ZIP, **+140 files** (reproduces ADR-0009's `+30.75 MB` / `+13.40 MB` / `+138`). Of that, the ASP.NET Core shared framework is almost all of it; the MCP SDK itself adds only **+2.18 MB** uncompressed / **+4 files** over an ASP.NET-only app. |

Operational notes for implementation:
- HTTP responses may be `text/event-stream` even for single requests when the client advertises both media types; probes/clients must parse the `data:` frame, not assume a JSON body.
- `StreamServerTransport` and `McpServer`/`McpServerOptions` live in the `ModelContextProtocol.Server` namespace (`ModelContextProtocol.Core` assembly).
- The spike confirms ADR-0011 §1.1-§1.3 and §3 as written; no production-code workaround is required.

## 8. Primary Sources

- MCP Specification (`2026-07-28`): [https://modelcontextprotocol.io/specification/2026-07-28](https://modelcontextprotocol.io/specification/2026-07-28)
- MCP `2026-07-28` Changelog: [https://modelcontextprotocol.io/specification/2026-07-28/changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog)
- MCP Streamable HTTP Transport: [https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http)
- MCP stdio Transport: [https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio)
- MCP Caching Utilities (`ttlMs` / `cacheScope`): [https://modelcontextprotocol.io/specification/2026-07-28/server/utilities/caching](https://modelcontextprotocol.io/specification/2026-07-28/server/utilities/caching)
- MCP Deprecated Features Registry: [https://modelcontextprotocol.io/specification/2026-07-28/deprecated](https://modelcontextprotocol.io/specification/2026-07-28/deprecated)
- Official MCP C# SDK (Apache-2.0): [https://github.com/modelcontextprotocol/csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk)
- C# SDK `HttpServerSessionMode` API: [https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.AspNetCore.HttpServerSessionMode.html](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.AspNetCore.HttpServerSessionMode.html)
- C# SDK stateless-server concepts: [https://csharp.sdk.modelcontextprotocol.io/v2/concepts/stateless/stateless.html](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/stateless/stateless.html)
- C# SDK `McpServer.Create` API: [https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.Server.McpServer.html](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.Server.McpServer.html)
- C# SDK `WithStreamServerTransport` singleton issue: [https://github.com/modelcontextprotocol/csharp-sdk/issues/1172](https://github.com/modelcontextprotocol/csharp-sdk/issues/1172)
- Claude Code MCP client (Windows shutdown / process-tree behavior): [https://code.claude.com/docs/en/mcp](https://code.claude.com/docs/en/mcp)
- VS Code MCP configuration (`servers` shape): [https://code.visualstudio.com/docs/agents/reference/mcp-configuration](https://code.visualstudio.com/docs/agents/reference/mcp-configuration)
- Windows Job Objects (breakaway limits): [https://learn.microsoft.com/windows/win32/procthread/job-objects](https://learn.microsoft.com/windows/win32/procthread/job-objects)
- Named Pipe security / `PipeOptions.CurrentUserOnly`: [https://learn.microsoft.com/dotnet/api/system.io.pipes.pipeoptions](https://learn.microsoft.com/dotnet/api/system.io.pipes.pipeoptions)
- DPAPI `ProtectedData` (current-user scope): [https://learn.microsoft.com/dotnet/api/system.security.cryptography.protecteddata](https://learn.microsoft.com/dotnet/api/system.security.cryptography.protecteddata)
- COMrade Serial Terminal (MIT): [https://github.com/antoniovazquezblanco/Comrade](https://github.com/antoniovazquezblanco/Comrade)
