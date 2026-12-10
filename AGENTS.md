# AGENTS.md

Guidance for AI coding agents working in this repository.

## Project

**Ching Serials** — a Windows-only serial port debugging tool: enumerate/inspect COM ports,
configure port settings, send commands, and inspect received data (Text / HEX / HEX+ASCII).

**Current status: M0–M14 implemented and verified (v2.3 Auto-Update & Global Menu complete)** — M0–M10 are shipped and verified (`verify.ps1 -Release -Version 2.0.0` exit 0), covering v1.x foundation plus v2.0 Multi-Port Tabs (`M7`), Split-Pane Live Waveform (`M8`), Strictly-Passive Dual-Port Bus Monitor (`M9`), and Interactive `Send + Expect` Sequence Runner (`M10`). v2.1 ships both M11 (zero-side-effect dual-transport MCP Server: [ADR-0009](docs/adr/0009-mcp-dual-transport-and-safety-model.md) as amended by [ADR-0010](docs/adr/0010-mcp-isolation-and-zero-side-effect-amendments.md), [ADR-0011](docs/adr/0011-mcp-protocol-sdk-authorization-and-testability-corrections.md), and [ADR-0018](docs/adr/0018-mcp-http-optional-lan-bind.md), [Spec 12 (MCP)](docs/specs/12-mcp.md), [M11 task plan](docs/tasks/M11-mcp-integration.md), [protocol reference](docs/references/mcp-protocol-reference.md)) and M12 (serial-to-network forwarding: [Spec 12 (Network Forwarding)](docs/specs/12-network-forwarding.md), [M12 task plan](docs/tasks/M12-network-forwarding.md)). v2.2 ships **M13 (`cserial.exe` command-line companion)** ([ADR-0013](docs/adr/0013-cli-companion-exe-and-terminal-passthrough.md), [Spec 13](docs/specs/13-cli.md), [M13 task plan](docs/tasks/M13-cli.md)), verified end-to-end across `M13.0`–`M13.3` (`verify.ps1 -Full` exit 0). v2.3 implements **M14 (Static-Manifest Auto-Update & Global Menu)** ([ADR-0014](docs/adr/0014-auto-update-and-global-menu.md), [Spec 14](docs/specs/14-updates.md), [M14 task plan](docs/tasks/M14-updates-and-global-menu.md)), verified across `M14.1`–`M14.4` (`verify.ps1 -Milestone M14` and `verify.ps1 -Full` exit 0). Follow the decisions and specs below — they are settled, do not re-litigate them.

## Documentation Routing Table (Read Only What Your Task Needs)

All engineering documentation under `docs/` is **English-only** (localized Chinese end-user guides live strictly under `docs/guide/zh-CN/`). Start here, then read ONLY the docs
mapped to your task to keep context lean and accurate:

| Working Area / Task | Required Reading | Forbidden Paths |
|---|---|---|
| **Any task (first time)** | [docs/architecture.md](docs/architecture.md), [docs/standards/acceptance-gates.md](docs/standards/acceptance-gates.md), [docs/tasks/README.md](docs/tasks/README.md) | — |
| **M0 Scaffold & CI** | [docs/tasks/M0-scaffold.md](docs/tasks/M0-scaffold.md), [docs/adr/0001-winui3-unpackaged.md](docs/adr/0001-winui3-unpackaged.md), [docs/standards/coding-and-mvvm.md](docs/standards/coding-and-mvvm.md) | — |
| **Shared Contracts** | [docs/specs/00-shared-contracts.md](docs/specs/00-shared-contracts.md), [docs/standards/coding-and-mvvm.md](docs/standards/coding-and-mvvm.md) | `src/ChingSerials.App/**` |
| **Core / Discovery** | [docs/specs/01-discovery.md](docs/specs/01-discovery.md), [docs/adr/0003-cfgmgr32-over-wmi.md](docs/adr/0003-cfgmgr32-over-wmi.md), [docs/standards/serial-quirks.md](docs/standards/serial-quirks.md) | `src/ChingSerials.App/**` |
| **Core / Transport** | [docs/specs/02-transport.md](docs/specs/02-transport.md), [docs/adr/0002-serialportstream-over-system-io-ports.md](docs/adr/0002-serialportstream-over-system-io-ports.md), [docs/standards/serial-quirks.md](docs/standards/serial-quirks.md) | `src/ChingSerials.App/**` |
| **Core / Processing** | [docs/specs/03-processing.md](docs/specs/03-processing.md), [docs/adr/0004-raw-first-frame-store-and-smart-framing.md](docs/adr/0004-raw-first-frame-store-and-smart-framing.md) | `src/ChingSerials.App/**` |
| **Core / Session** | [docs/specs/04-session.md](docs/specs/04-session.md), [docs/adr/0004-raw-first-frame-store-and-smart-framing.md](docs/adr/0004-raw-first-frame-store-and-smart-framing.md) | `src/ChingSerials.App/**` |
| **Core / Automation** | [docs/specs/05-automation.md](docs/specs/05-automation.md) | `src/ChingSerials.App/**` |
| **Core / Storage** | [docs/specs/06-storage.md](docs/specs/06-storage.md) | `src/ChingSerials.App/**` |
| **App / Workbench, Tabs & Panels** | [docs/specs/07-ui-workbench.md](docs/specs/07-ui-workbench.md), [docs/adr/0008-multi-tab-per-session-di-scope.md](docs/adr/0008-multi-tab-per-session-di-scope.md), [docs/standards/winui3-and-ux.md](docs/standards/winui3-and-ux.md), [docs/standards/localization.md](docs/standards/localization.md) | `src/ChingSerials.Core/Discovery/**`, `SerialPortStreamTransport.cs` |
| **App / ReceiveViewport** | [docs/specs/08-ui-receive-viewport.md](docs/specs/08-ui-receive-viewport.md), [docs/adr/0016-win2d-directwrite-virtual-log-viewport.md](docs/adr/0016-win2d-directwrite-virtual-log-viewport.md), [docs/standards/winui3-and-ux.md](docs/standards/winui3-and-ux.md) | `src/ChingSerials.Core/Transport/**` |
| **v2.0 Waveform (`M8`)** | [docs/specs/09-waveform.md](docs/specs/09-waveform.md), [docs/adr/0007-waveform-split-viewport-and-scottplot5.md](docs/adr/0007-waveform-split-viewport-and-scottplot5.md), [docs/tasks/M8-live-waveform.md](docs/tasks/M8-live-waveform.md) | `src/ChingSerials.App/Blocks/ReceiveViewport/**` |
| **v2.0 Bus Monitor (`M9`)** | [docs/specs/10-bus-monitor.md](docs/specs/10-bus-monitor.md), [docs/adr/0008-multi-tab-per-session-di-scope.md](docs/adr/0008-multi-tab-per-session-di-scope.md), [docs/tasks/M9-bus-monitor.md](docs/tasks/M9-bus-monitor.md) | — |
| **v2.0 Sequence Runner (`M10`)** | [docs/specs/11-sequence-runner.md](docs/specs/11-sequence-runner.md), [docs/specs/05-automation.md](docs/specs/05-automation.md), [docs/tasks/M10-sequence-runner.md](docs/tasks/M10-sequence-runner.md) | Adding Expect/sequence-runner UI to `Panels/QuickCommands/**` (only `IsManualTxBlocked` lockout binding is permitted) |
| **v2.1 MCP Integration (`M11`)** | [docs/adr/0009-mcp-dual-transport-and-safety-model.md](docs/adr/0009-mcp-dual-transport-and-safety-model.md), [docs/adr/0010-mcp-isolation-and-zero-side-effect-amendments.md](docs/adr/0010-mcp-isolation-and-zero-side-effect-amendments.md), [docs/adr/0011-mcp-protocol-sdk-authorization-and-testability-corrections.md](docs/adr/0011-mcp-protocol-sdk-authorization-and-testability-corrections.md), [docs/adr/0018-mcp-http-optional-lan-bind.md](docs/adr/0018-mcp-http-optional-lan-bind.md), [docs/specs/12-mcp.md](docs/specs/12-mcp.md), [docs/tasks/M11-mcp-integration.md](docs/tasks/M11-mcp-integration.md), [docs/references/mcp-protocol-reference.md](docs/references/mcp-protocol-reference.md) | Referencing `ModelContextProtocol*` or `Microsoft.AspNetCore.*` from `ChingSerials.Core` / `ChingSerials.Core.Tests`; referencing `Microsoft.AspNetCore.*` outside `src/ChingSerials.App/Mcp/Http/**`; adding MCP properties to `AppSettings`; running MCP operations on the user's `InteractiveSequenceRunner`; enabling writes on `BusMonitor` tabs; using `WithStreamServerTransport` for the multi-client pipe host; skipping the `M11.0` SDK spike |
| **v2.1 Network Forwarding (`M12`)** | [docs/specs/12-network-forwarding.md](docs/specs/12-network-forwarding.md), [docs/specs/04-session.md](docs/specs/04-session.md), [docs/tasks/M12-network-forwarding.md](docs/tasks/M12-network-forwarding.md) | Modifying the `PortSession.cs` RX/TX pipeline or `SerialPortStreamTransport.cs` (forward via `ISessionTap` + `SendRawAsync` only) |
| **v2.2 CLI (`M13`)** | [docs/adr/0013-cli-companion-exe-and-terminal-passthrough.md](docs/adr/0013-cli-companion-exe-and-terminal-passthrough.md), [docs/specs/13-cli.md](docs/specs/13-cli.md), [docs/tasks/M13-cli.md](docs/tasks/M13-cli.md), [docs/specs/04-session.md](docs/specs/04-session.md), [docs/standards/serial-quirks.md](docs/standards/serial-quirks.md) | Referencing `ChingSerials.App`, `ChingSerials.Mcp*`, WinUI, `ModelContextProtocol*`, or `Microsoft.AspNetCore.*` from `ChingSerials.Cli`; adding `InternalsVisibleTo` in `ChingSerials.Core` for the CLI or making `ReconnectCoordinator` public; changing any Core public contract for the CLI; calling `AtomicJsonStore`, writing/renaming `settings.json`/`device-profiles.json`, or inheriting DTR/RTS from a profile; modifying `Directory.Build.props` for CLI warnings; making `Ctrl+C` exit or a non-forwarded key in interactive mode; adding a NuGet package (e.g. `System.CommandLine`) without a superseding ADR; any IPC, network listener, or GUI process launch from the CLI; skipping the `M13.0` spike (Q1–Q16) |
| **v2.3 Updates & Global Menu (`M14`)** | [docs/adr/0014-auto-update-and-global-menu.md](docs/adr/0014-auto-update-and-global-menu.md), [docs/adr/0015-microsoft-store-msix-packaging.md](docs/adr/0015-microsoft-store-msix-packaging.md), [docs/specs/14-updates.md](docs/specs/14-updates.md), [docs/tasks/M14-updates-and-global-menu.md](docs/tasks/M14-updates-and-global-menu.md), [docs/specs/06-storage.md](docs/specs/06-storage.md), [docs/specs/07-ui-workbench.md](docs/specs/07-ui-workbench.md) | Calling `api.github.com` from the client; adding a classic `MenuBar` row; persisting `ETag` to disk without a manifest body; storing runtime update timestamps in `AppSettings` (use `update-state.json`); using UI-captured `Progress<T>` or unthrottled UI-thread progress updates; downloading over HTTP or non-allow-listed hosts/redirects; skipping SHA-256 verification; force-killing sibling `ChingSerials.App`/`Mcp`/`cserial` processes; relaunching elevated or launching GUI under `winget`'s `/SILENT` without `/LAUNCHAFTERUPDATE`; running external GitHub update checks/downloads inside Microsoft Store MSIX (`InstallationFlavor.Store`); adding network/update code to `ChingSerials.Cli`; adding new NuGet packages |
| **Testing & Release** | [docs/testing/test-strategy.md](docs/testing/test-strategy.md), [docs/tasks/M5-polish-i18n-and-release.md](docs/tasks/M5-polish-i18n-and-release.md) | — |
| **Visual design language / tokens** | [DESIGN.md](DESIGN.md) (values), [docs/standards/winui3-and-ux.md](docs/standards/winui3-and-ux.md) (behavior) | — |

### Documentation Maintenance (Anti-Drift Rules)

1. **English only** in `AGENTS.md` and engineering `docs/**` (only `README-ZH.md`, `docs/guide/zh-CN/**`, and `Strings/zh-CN/Resources.resw` contain Chinese).
2. **Contract changes require spec updates**: If you change any public interface, record, or enum signature, update the corresponding `docs/specs/*.md` in the same commit.
3. **Never silently violate an ADR**: Accepted ADRs in [docs/adr/README.md](docs/adr/README.md) are binding. Changing a settled decision requires user approval and a superseding ADR.
4. **Handoff notes**: When finishing a milestone task in `docs/tasks/M*.md`, check off `[x]` and add a concise 1–3 line Handoff Note (key files + caveats).

## Settled tech-stack decisions

| Concern | Decision |
|---|---|
| Language / runtime | C#, .NET 11 (`net11.0-windows10.0.19041.0`, min 10.0.17763.0) |
| UI framework | WinUI 3 (Windows App SDK), unpackaged |
| Serial backend | `RJCP.SerialPortStream` (NuGet `RJCP.SerialPortStream` 3.x, Ms-PL) — NOT `System.IO.Ports` |
| MVVM / DI | `CommunityToolkit.Mvvm` + `Microsoft.Extensions.DependencyInjection` |
| Deployment | Unpackaged, self-contained: `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `EnableMsixTooling=true` (all three required; without `EnableMsixTooling` the `.pri`/`.xbf` files are missing and the app crashes at startup) |
| Platform | `x64` / `win-x64` only for v1 |
| License | MIT; keep a `THIRD-PARTY-NOTICES` file for borrowed code/dependencies |

## Planned solution layout

See [docs/architecture.md](docs/architecture.md) for the full composable building-block architecture, interface contracts, pipeline diagrams, and threading model.

```
ching-serials/                    # repository root (this workspace)
  ChingSerials.sln
  THIRD-PARTY-NOTICES.md
  docs/
    architecture.md               # detailed modular architecture & component design
  src/
    ChingSerials.Core/            # UI-free, unit-testable core library (high-cohesion domain blocks)
      Discovery/                  # CfgMgr32/SetupAPI port enumeration (no WMI), CM_Register_Notification hot-plug, DeviceIdentity (VID/PID/serial)
      Transport/                  # ISerialTransport over SerialPortStream, SerialConfig, PinSignals (DTR/RTS), ReadOnlySerialTransportDecorator (v2.0)
      Processing/                 # IPacketFramer (smart default framing), IByteCodec (Text/Hex/UTF-8/GBK), IChecksumProvider, AnsiSgrParser
      Session/                    # PortSession, RawFrameStore (bounded raw byte frames), ISessionTap fan-out, ReconnectCoordinator, BusMonitorSession (v2.0)
      Automation/                 # PeriodicSender, QuickCommandStore, AutoReplyTap (v1.1), InteractiveSequenceRunner (v2.0)
      Waveform/                   # (v2.0) IWaveformParser (CsvFireWater/KeyValueRegex/JustFloat), WaveformTap, bounded channel ring buffers
      Forwarding/                 # (v2.1 M12) IPortForwarderEngine, TCP/UDP endpoint actors, ForwardRuleStore, LinuxInteropCommandBuilder
      Storage/                    # AtomicJsonStore (multi-instance safe), DeviceProfileStore, Portable mode, Exporters, FileRecorderTap
      Updates/                    # (v2.3 M14) UI-free SemVer 2.0, static manifest parser, host allow-list, streaming SHA-256 download, flavor/sibling inspection
      Mcp/                        # (v2.1 M11) MCP-SDK-free domain: mcp.json store (DPAPI token), policy gate, operation coordinator, audit ring, frame query engine
    ChingSerials.Mcp.Protocol/    # (v2.1) class library: [McpServerTool] wrappers, static McpCatalog, result projection, Named Pipe host + election, relay router
    ChingSerials.Mcp/             # (v2.1) companion exe: persistent lazy stdio relay, Job-Object-detached GUI launcher, --headless host
    ChingSerials.Cli/             # (v2.2 M13) cserial.exe: console-subsystem terminal-passthrough CLI (connect/ls); references Core only
    ChingSerials.App/             # WinUI 3 thin workbench shell + composable UI blocks
      Mcp/                        # (v2.1) GUI agent service, workspace bridge, McpHostManager; Mcp/Http/ = only place allowed to reference ASP.NET Core
      Shell/                      # MainWindow (v2.0 Title-Bar TabView + Per-Tab DI Scope), WorkbenchHost, BusMonitorHost, IToolPanel registry
      Blocks/                     # ConnectionBar, BusMonitorBar (v2.0), ReceiveViewport (33ms batcher), Waveform (v2.0 split ScottPlot 5), SendComposer, StatusStrip
      Panels/                     # Lazy-loaded IToolPanel plugins: QuickCommands, PeriodicSend, LineSignals, AutoReply (v1.1), SequenceRunner (v2.0), NetworkForward (v2.1 M12)
      Services/                   # UI dispatcher, theme, localization, dialogs
      Strings/                    # zh-CN / en-US Resources.resw
  tests/
    ChingSerials.Core.Tests/      # unit tests (framing, hex/encoding codecs, CRC, ANSI, RawFrameStore, settings, device identity)
    ChingSerials.IntegrationTests/  # virtual-port tests (com0com) + high-throughput soak tests + the M11 E2E MCP acceptance suite
    ChingSerials.App.Tests/       # (v2.1) WinUI-facing MCP dispatch/arbitration wiring tests
    ChingSerials.Mcp.Tests/       # (v2.1) MCP protocol, relay, pipe election & headless tests (keeps Core.Tests MCP-SDK-free)
    ChingSerials.Cli.Tests/       # (v2.2 M13) CLI args, key routing, VT filter, transcoders, fake-console session host tests
```

## Architecture rules (must follow)

1. **Core has zero UI dependencies.** No WinUI/WindowsAppSDK references in `ChingSerials.Core`.
   Everything UI-facing goes through interfaces and events; the App layer marshals to the UI thread.
2. **Composable building blocks — extend via slots, not surgery.** New RX consumers implement
   `ISessionTap`, new checksums implement `IChecksumProvider`, new UI tool drawers implement
   `IToolPanel` (lazy-created). UI blocks never reference each other directly.
3. **Never do serial I/O on the UI thread.** One background read loop per open port feeding a
   bounded `Channel`; UI pulls delta frames in batches every ~33 ms (`DispatcherQueueTimer`) into
   a virtualized view (`ItemsRepeater`, NOT `RichEditBox`).
4. **Raw-first bounded frame store + decoupled disk recording.** `RawFrameStore` stores bounded
   immutable raw frames `(SequenceId, Timestamp, Direction, Payload)` so switching Text/HEX/HEX+ASCII
   or UTF-8/GBK re-renders existing history losslessly. Long-running captures use `FileRecorderTap`
   to stream directly to disk without growing UI memory.
5. **Smart default framing.** Auto-adapt to view mode (Text: `\n` delimiter + idle timeout fallback;
   HEX/HEX+ASCII: 20 ms idle timeout), with manual override always available.
6. **Hot-plug is a first-class feature (no WMI).** Use pure Win32 `CfgMgr32` / `SetupAPI` +
   `CM_Register_Notification` (fast, zero WMI dependency). Handle device removal mid-read
   gracefully (no crash), refresh the port list on arrival/removal, and recognize returning
   devices by VID/PID/serial even when the COM number changes.
7. **COM ports are exclusive.** Surface "port busy / access denied" as a clear user-facing message,
   not an unhandled exception. Provide a quick Open/Release hotkey (`F5`) for firmware flashing.
8. **Ports above COM9** need `\\.\COMn` syntax at the Win32 level — the backend library handles this;
   do not hand-roll port paths.
9. **DTR/RTS are user-controlled**, never toggled implicitly on open (devices like ESP32/Arduino reset
   on these lines).
10. **No global singleton session & multi-instance safe.** `PortSession` is instantiable (ready for
    v2 multi-tabs). Do not add a single-instance mutex; use atomic JSON writes so users can open
    multiple windows safely in v1. Support Portable mode (`portable.txt` beside exe).
11. **Do not reinvent the wheel — stand on the shoulders of giants.** Prefer .NET 11 BCL primitives
    (`Channel<T>`, `PeriodicTimer`, `System.Text.Json`), Microsoft source generators (`CsWin32` for
    Win32 P/Invoke, `CommunityToolkit.Mvvm`), WinUI CommunityToolkit controls (`SettingsControls`,
    `Sizers`, `Converters`), and proven permissive-licensed NuGet packages (`SerialPortStream`) over
    hand-rolled equivalents. Register all packages centrally in `Directory.Packages.props` (MIT /
    Apache-2.0 / BSD / Ms-PL only — GPL/AGPL/unlicensed code is strictly forbidden).

## Mandatory Imperative Quality Gates

Never claim a task is complete or check off `[x]` in `docs/tasks/M*.md` until the imperative gate
exits with code `0` (see [docs/standards/acceptance-gates.md](docs/standards/acceptance-gates.md)):

```powershell
pwsh scripts/verify.ps1 -Doctor   # Check .NET 11 SDK, git hooks, com0com env
pwsh scripts/verify.ps1 -Docs     # Doc links, English-only & package guard
pwsh scripts/verify.ps1 -Format   # Auto-fix code style via dotnet format
pwsh scripts/verify.ps1 -Fast     # Mandatory before EVERY commit & agent handoff
pwsh scripts/verify.ps1 -Full     # Mandatory before closing any milestone (M0-M5)
```

Compiler hard locks (`Directory.Build.props`: `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`,
`Nullable=enable`) and Central Package Management (`Directory.Packages.props`) apply to all projects.

## Reference projects ("stand on the shoulders of giants")

| Repo | License | How to use it |
|---|---|---|
| [Comrade](https://github.com/antoniovazquezblanco/Comrade) | MIT | Primary architectural reference (Core/UI split, PortWatcher, DeviceIdentity, csproj deployment settings). Borrow patterns/code with attribution. Do NOT adopt its terminal-control rendering — we need a hex/text debug view, not a terminal emulator. |
| [SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream) | Ms-PL | Our serial backend, consumed as a NuGet package. Its README documents driver-specific quirks — consult before debugging I/O oddities. |
| [COMDBG](https://github.com/wenhuix/COMDBG) | BSD-3 | Feature reference: hex send format, CRC16 append, auto-reply, timed send. |
| [diSerial](https://github.com/dsdtech-official/diSerial) | Apache-2.0 | Feature reference: send history, timed sending, DTR/RTS UI, i18n. |
| [Serial-Lab](https://github.com/ahsayde/Serial-Lab), [SerialScope](https://github.com/ztstc/SerialScope) | **No license** | **Ideas only. Do NOT copy any code** — no license means all rights reserved. |

License hygiene: MIT/BSD/Apache/Ms-PL code may be borrowed with attribution recorded in
`THIRD-PARTY-NOTICES`. Never copy from unlicensed repos.

## Scope

**v1.0**: single port per window (multiple app instances allowed); progressive-disclosure UI
(compact config pill + flyout for baud incl. custom values, data bits, parity, stop bits, flow
control, explicit DTR/RTS, line signals); Text / HEX / HEX+ASCII receive with UTF-8/GBK encoding,
basic ANSI SGR color parse/strip, smart default packet framing, timestamps, search/filter,
pause-scroll; Text/HEX send with configurable line endings and history; Quick Commands panel;
timed/periodic send; CRC16 append; RX/TX counters; streaming direct-to-file recording + log export;
per-device settings persistence + Portable mode; Chinese + English UI.

**v1.1 (Complete)**: Auto-Reply (`AutoReplyTap` + `AutoReplyPanel`), additional checksums, persisted
searchable Send History, Inno Setup installer + `winget` release packaging.

**v2.0 (Complete — `M7` to `M10`)**:
- **M7**: Title-bar `TabView` Multi-Port Tabs with per-tab `AsyncServiceScope` & isolated `IMessenger`, atomic `IPortLeaseRegistry` cross-tab badges, and `.Status`-based close protection.
- **M8**: Center Split-Pane Live Waveform Plotting (`ScottPlot.WinUI` 5.x `SignalXY` + per-channel `IYAxis` + `WaveformTap` supporting `CsvFireWater`, `KeyValueRegex`, and resyncing binary `VOFA+ JustFloat`).
- **M9**: Strictly-Passive Dual-Port Bus Monitor (`ReadOnlySerialTransportDecorator` + `NullFrameStore` + `BusMonitorSession` arrival-order merger in dedicated Bus Monitor tabs).
- **M10**: Interactive `Send + Expect` Command Sequence Runner (`SequenceRunnerPanel`, `IInteractiveSequenceRunner` with `O(1)` channel handoff + Arm-Before-Send background matching, Auto-Reply/TX mutual exclusion, retry/timeout/loop/single-step, Quick Command group import).

**v2.1 (Complete — `M11` & `M12`)**:
- **M11**: Dual-transport MCP Server with zero side effects for users who never enable it — persistent lazy `stdio` relay (`ChingSerials.Mcp.exe`, local discovery answers, survives GUI restarts) over a session-scoped Named Pipe (`CurrentUserOnly` both ends, `FirstPipeInstance` election) + opt-in lazily constructed Streamable HTTP (`127.0.0.1:11228/mcp` default, or confirmed opt-in LAN `0.0.0.0:11228/mcp`), 8 agent tools (incl. `serial_log` notes/capture) + Resources/Prompts, isolated `mcp.json` (DPAPI token, locked read-modify-write, persisted Emergency Pause), per-tab MCP-owned sequence runner, workspace TX/hardware arbitration with user-always-wins, `FrameOrigin` provenance, `ReleasedForFlash` surviving USB re-enumeration, SDK-free Core + `ChingSerials.Mcp.Protocol` library, and fail-closed HTTP auth (`ADR-0009` as amended by `ADR-0010`, `ADR-0011`, and `ADR-0018`, `Spec 12`). Implemented across `M11.0`–`M11.6`; the mandatory acceptance suite lives in `tests/ChingSerials.IntegrationTests/Mcp/**`.
- **M12**: Serial-to-Network Forwarding (`PortForwarderEngine` + `NetworkForwardPanel`) — multi-rule TCP server / TCP client / UDP forwarding for Linux, WSL2, CI runners, and local scripts (`socat`, `ssh -R`, `pyserial` copyable commands), hot-plug & flash survival, LAN-exposure confirmation guardrails, and workspace inbound-TX lockout during active interactive sequences (`docs/specs/12-network-forwarding.md`).

**v2.2 (Complete — `M13`)**: standalone `cserial.exe` (GitHub issue #2) for embedded interactive shells: transparent byte passthrough with `Ctrl+C`/`Tab`/arrows forwarded to the device, unconditional `Ctrl+]` exit (outside bracketed paste), `Ctrl+^` chord prefix (Break/DTR/RTS/reconnect/status), single-flight CLI-owned reconnect controller over `PortSession` (`AutoReconnectEnabled = false`), post-decode `--vt safe` allow-list device-output sanitizing (default on console and pipe), standalone read-only profile reuse (never calling `AtomicJsonStore`), backpressured redirected-stdin stream mode, `ls` discovery, optional `--log`, opt-in Inno Setup `addtopath` task; no Core contract changes, no new packages, no default PATH change (`ADR-0013`, `Spec 13`, invariants `C1`–`C11`, incl. `C7b`).

**v2.3 (Planned — `M14`)**: static-manifest auto-update checks (`https://zuixi.github.io/ching-serials/updates/latest.json` published to `gh-pages` by `release.yml`, zero client-side GitHub API calls, in-memory `UpdateManifest` + `ETag`, isolated `update-state.json`, atomic `IAppSettingsStore.UpdateAsync`), HTTPS + hop-by-hop host/path allow-list, mandatory fail-closed streaming SHA-256 verification, private `%LOCALAPPDATA%\ChingSerials\Updates\` cache, non-capturing `150 ms` throttled + single-slot `IUiDispatcher.TryEnqueueLowPriority` download progress UI (zero interference with 33 ms `ReceiveViewport` logging), accurate `Installed` vs `Portable` flavor detection, per-window `ContentDialog` ownership + UAC-cancel-safe `IUpdateApplyHost` single-shutdown handoff + Inno Setup `runasoriginaluser` / `/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE` (preserving unattended `winget`), Windows Terminal-style title-bar `∨` global menu (`Ctrl+Shift+N` New Window, Settings, Open Data Folder, Shortcuts, dynamic Update item, Help, Report Issue, About), DI-slotted non-blocking `UpdateBanner`, and non-modal `Settings -> About & Updates` (`ADR-0014`, `Spec 14`, invariants `U1`–`U12`).

**Deferred beyond v2.3 (do not implement unprompted)**: sandboxed Lua/JS scripting engine, intra-tab split panes, transparent A-to-B bus bridging.

## Testing

- Unit-test pure logic (hex parsing, CRC, framing, device-identity parsing, settings) in `Core.Tests`.
- Integration tests use [com0com](https://com0com.sourceforge.net/) virtual port pairs — no hardware needed.
- MCP suites: `ChingSerials.Core.Tests/Mcp/**` (SDK-free domain), `ChingSerials.Mcp.Tests/**`
  (protocol/relay/pipe/headless, may reference the MCP SDK), `ChingSerials.App.Tests` (UI dispatch and
  arbitration wiring), and the mandatory end-to-end acceptance suite in
  `ChingSerials.IntegrationTests/Mcp/**` (contention, `ReleasedForFlash`, Emergency Pause, pipe
  failover, wait/scan budgets, DPAPI/ACL, zero side effects, dual-era relay, `--headless`). The
  IntegrationTests project MUST NOT reference `ChingSerials.App`.
- v2.2 CLI suites: `ChingSerials.Cli.Tests/**` (pure logic + fake-console session host, in `verify.ps1 -Fast`) and `ChingSerials.IntegrationTests/Cli/**` (real `cserial.exe` always-run + com0com stream-mode E2E; skips cleanly when com0com env vars are unset). Raw-mode console behavior and Inno installer PATH checks are verified by the Spec 13 §11.4 manual matrix on Windows Terminal and conhost.
- v2.3 Updates suites (`M14`): `ChingSerials.Core.Tests/Updates/**` (UI-free SemVer, host policy, manifest parser, fake-HTTP/TimeProvider `UpdateService`, `UpdateStateStore`, flavor & sibling inspectors, in `verify.ps1 -Fast`) and `ChingSerials.App.Tests/Updates/**` (`UpdateCoordinator` low-priority single-slot coalescing, `IUpdateApplyHost` UAC/sibling/close flows, `AboutSettingsViewModel`, in `-Full` and `-Milestone M14`).
- Manual test matrix before releases: USB unplug mid-read, port occupied by another app, COM number > 9,
  wrong baud rate (garbage data), high-throughput flood (921600 baud).
- v2.1 MCP manual matrix:
  - **Emergency Pause** during a 30 s `serial_read` wait and mid-sequence -> immediate `PAUSED` /
    `CANCELLED`, no later MCP write; pause survives a GUI restart and applies to a second window.
  - **Dual-client contention**: two MCP clients plus manual typing on the same tab -> serialized
    frame-atomic TX, `TAB_BUSY` for conflicting sequences, user input always wins.
  - **SSH reverse tunnel & opt-in LAN bind**: remote agent -> `ssh -N -R 11228:127.0.0.1:11228` -> loopback HTTP with a
    DPAPI-regenerated token; or enable confirmed LAN (`0.0.0.0`) mode -> direct LAN agent connects with Bearer token; missing/wrong token `401`, foreign `Origin` `403`, wrong `Host` port `403`.
  - **`release_for_flash` with renumbering**: ESP32 / RP2040 port disappears and returns on a different
    COM number -> release, flash externally, `reconnect` resolves by fingerprint within
    `wait_for_port_ms`; `restore_pins` stays false (no accidental boot-mode reset).
  - **HTTP port conflict**: occupy `11228` -> HTTP bind fails closed while the Named Pipe stays
    operational (secondary windows stay usable).
  - **Elevated GUI vs non-elevated relay**: relay reports `GUI_UNAVAILABLE` with a clear integrity
    diagnostic instead of silently launching.
  - **IDE start without GUI launch**: opening the workspace in an MCP-aware IDE answers
    `initialize`/`tools/list` from the relay and spawns zero `ChingSerials.App` processes.

## Build & run

```powershell
# Build entire solution (Release x64, WarningsAsErrors + code style enforced)
dotnet build ChingSerials.sln -c Release -p:Platform=x64

# Run fast Core unit & architecture guard tests
dotnet test tests/ChingSerials.Core.Tests/ChingSerials.Core.Tests.csproj -c Release

# Run integration tests (skips cleanly unless CHINGSERIALS_TEST_PORT_A/B are set)
dotnet test tests/ChingSerials.IntegrationTests/ChingSerials.IntegrationTests.csproj -c Release

# Run MCP protocol/relay/headless tests and App-layer MCP tests
dotnet test tests/ChingSerials.Mcp.Tests/ChingSerials.Mcp.Tests.csproj -c Release
dotnet test tests/ChingSerials.App.Tests/ChingSerials.App.Tests.csproj -c Release -p:Platform=x64

# Publish unpackaged self-contained WinUI 3 win-x64 bundle (output: publish/win-x64)
dotnet publish src/ChingSerials.App/ChingSerials.App.csproj -c Release -r win-x64 --self-contained -p:Platform=x64 -o publish/win-x64

# Full milestone verification gate (docs + CPM + format + build + tests + publish smoke)
pwsh scripts/verify.ps1 -Full
```

## Conventions

- `Nullable` enable, `ImplicitUsings` enable.
- MVVM: views in XAML, logic in ViewModels (CommunityToolkit source generators), services in Core.
- UI strings localized (zh-CN + en-US); never hardcode display text in views or ViewModels.
- Match existing code style once code exists; keep comments sparse and purposeful.
