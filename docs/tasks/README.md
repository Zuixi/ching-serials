# Milestone Task Board & Multi-Agent Handoff Protocol

> This folder breaks Ching Serials v1.0, v1.1, v2.0, v2.1, v2.2 CLI, and v2.3 Updates & Global Menu into **small, independently verifiable work packages** organized by milestone (`M0` through `M14`). Multiple AI agents can execute independent tasks in parallel without stepping on each other's files.

---

## 1. Milestone Dependency Graph (DAG)

```mermaid
flowchart LR
    M0["M0: Solution Scaffold & CI Gate"] --> M1A["M1.1: Shared Contracts"]
    M1A --> M1B["M1.2: Discovery Block"]
    M1A --> M1C["M1.3: Transport Block"]
    M1A --> M1D["M1.4: Processing Block"]
    M1B & M1C & M1D --> M2["M2: Session Pipeline & Core Soak"]
    M2 --> M3["M3: WinUI 3 Workbench MVP & 921600 Gate"]
    M2 --> M4A["M4.1: Storage & Recorder Core"]
    M2 --> M4B["M4.2: Automation Core"]
    M3 & M4A & M4B --> M4C["M4.3: Tool Panels & Recording UI"]
    M4C --> M5["M5: Polish, i18n, Release & Manual Matrix"]
    M5 --> M6["M6: v1.1 Auto-Reply, Survey & Distribution"]
    M6 --> M70["M7.0: File Splits & v2 Shared Seams"]
    M70 --> M7["M7.1-7.3: Multi-Port Tabs & Scoped DI"]
    M70 --> M8Core["M8.1-8.2: Waveform Core & ScottPlot Probe"]
    M70 --> M9Core["M9.1: Bus Monitor Core & NullFrameStore"]
    M70 --> M10Core["M10.1: InteractiveSequence Core"]
    M7 & M8Core --> M8UI["M8.3: Split Waveform Viewport"]
    M8UI & M9Core --> M9UI["M9.2: Bus Monitor Tab UI"]
    M9UI & M10Core --> M10UI["M10.2: Sequence Runner Panel"]
    M10UI --> M10Rel["M10.3: v2.0 Release Gate"]
    M10Rel --> M11A["M11.1a: Core Contract Extensions"]
    M10Rel --> M11S["M11.0: SDK Compatibility Spike"]
    M11S --> M11A
    M11A --> M11B["M11.1b: SDK-Free Core MCP Domain"]
    M11B --> M11P["M11.2: Mcp.Protocol & Mcp.Tests"]
    M11P --> M11R["M11.3: Relay & Read-Only E2E Slice"]
    M11P --> M11G["M11.4: GUI Host & Arbitration"]
    M11G --> M11U["M11.5: MCP UI & Settings"]
    M11R & M11U --> M11Rel["M11.6: v2.1 Release Gate"]
    M10Rel --> M12Core["M12.1: Forwarding Core"]
    M11Rel & M12Core --> M12UI["M12.2: NetworkForward Panel & Workspace Wiring"]
    M12UI --> M13S["M13.0: CLI Console & Session Spike"]
    M13S --> M13A["M13.1: Scaffold & Pure Logic"]
    M13A --> M13B["M13.2: Console Driver, Host & Commands"]
    M13B --> M13Rel["M13.3: Packaging, E2E & Release Gate"]
    M13Rel --> M14Core["M14.1: Core Updates & AppSettings"]
    M14Core --> M14Shell["M14.2: Coordinator, Global Menu & Banner"]
    M14Shell --> M14About["M14.3: Settings About & Download Progress UI"]
    M14About --> M14Rel["M14.4: Inno/CI Manifest & Release Gate"]
```

- **Parallelizable lanes**:
  - **v1.0**: After `M1.1`, `M1.2` (Discovery), `M1.3` (Transport), and `M1.4` (Processing) run in parallel; after `M2`, `M3`, `M4.1`, and `M4.2` run in parallel.
  - **v2.0**: After the small `M7.0` shared-seam & file-split commit lands, **four lanes (`M7.1–M7.3` in `App/**`, `M8.2` in `Core/Waveform/**`, `M9.1` in `Core/Session/BusMonitor*` + `ReadOnlySerialTransportDecorator`, and `M10.1` in `Core/Automation/InteractiveSequence*`) have 100% disjoint `Owned Paths`** and can run in parallel; after `M7` completes, UI integration executes **strictly sequentially (`M8.3 -> M9.2 -> M10.2 -> M10.3`)** because those three steps share `CoreServiceCollectionExtensions.cs`, `App.xaml.cs`, `SessionWorkspace.cs`, and `Strings/**`.
  - **v2.1**: `M11.0` (SDK spike) must pass before `M11.1a`; `M11.1a -> M11.1b -> M11.2` are sequential; then `M11.3` (`src/ChingSerials.Mcp/**`) and `M11.4` (`App/Mcp/**`, `App/Shell/**`) run in parallel, with write tools enabled end-to-end after `M11.3`. In parallel, `M12.1` (`Core/Forwarding/**` + `Core.Tests/Forwarding/**`) has **100% disjoint `Owned Paths`**, and `M12.2` integrates `CoreServiceCollectionExtensions.cs`, `App.xaml.cs`, `SessionWorkspace*.cs`, `Storage/**`, `NetworkForwardPanel`, and `Strings/**` once `M11` and `M12.1` land.
  - **v2.2 (`M13`)**: strictly sequential `M13.0 -> M13.1 -> M13.2 -> M13.3`; `M13.0` (spike) must pass before any production code. Its `Owned Paths` (`src/ChingSerials.Cli/**`, `tests/ChingSerials.Cli.Tests/**`) touch no shipped GUI, MCP, or Forwarding files.
  - **v2.3 (`M14`)**: sequential `M14.1 -> M14.2 -> M14.3 -> M14.4` (`M14.1` is UI-free Core + tests; `M14.2` wires `IUpdateCoordinator`, title-bar `∨` global menu, and `UpdateBanner`; `M14.3` builds non-modal `Settings -> About & Updates` + progress bar + localization; `M14.4` lands `ChingSerials.iss`, `release.yml` `gh-pages` manifest publication, docs, and the `-Full` gate).

---

## 2. Milestone Index

| Milestone | File | Status | Summary |
|---|---|---|---|
| **M0** | [M0-scaffold.md](M0-scaffold.md) | `[x] Completed` | Solution, 4 projects, `Directory.Build.props`, Architecture Guard test, WinUI 3 self-contained publish smoke test |
| **M1** | [M1-core-foundation.md](M1-core-foundation.md) | `[x] Completed` | Shared contracts + `Discovery` (`CfgMgr32`) + `Transport` (`SerialPortStream` + Loopback) + `Processing` (Framer/Hex/GBK/CRC/ANSI) |
| **M2** | [M2-session-pipeline.md](M2-session-pipeline.md) | `[x] Completed` | `RawFrameStore`, `PortSession`, `ISessionTap` fan-out, `ReconnectCoordinator`, high-throughput core soak & `com0com` tests |
| **M3** | [M3-workbench-mvp.md](M3-workbench-mvp.md) | `[x] Completed` | WinUI 3 Shell, `ConnectionBar`, `ReceiveViewport` (33 ms batcher + `ItemsRepeater` + Search), `SendComposer`, `StatusStrip`, 921600 UI benchmark |
| **M4** | [M4-debug-tools-and-storage.md](M4-debug-tools-and-storage.md) | `[x] Completed` | `AtomicJsonStore`, Portable mode, Per-Device profiles, `FileRecorderTap`, Exporters, `QuickCommandsPanel`, `PeriodicSendPanel`, `LineSignalsPanel` |
| **M5** | [M5-polish-i18n-and-release.md](M5-polish-i18n-and-release.md) | `[x] Completed` | Full `zh-CN`/`en-US` audit, themes/DPI/shortcuts polish, `THIRD-PARTY-NOTICES.md`, GitHub Actions CI/release, portable ZIP packaging & pre-release matrix |
| **M6** | [M6-v1.1-auto-reply-and-release.md](M6-v1.1-auto-reply-and-release.md) | `[x] Complete` | v1.1: `AutoReplyTap` engine + `AutoReplyPanel` (OFF-by-default safety), extra checksums, competitive survey, Inno installer + opt-in winget automation |
| **M7** | [M7-multi-port-tabs.md](M7-multi-port-tabs.md) | `[x] Completed` | v2.0 P0: File splits, Title-bar `TabView`, per-tab `AsyncServiceScope` & `IMessenger`, `IPortLeaseRegistry`, `.Status` close guard |
| **M8** | [M8-live-waveform.md](M8-live-waveform.md) | `[x] Completed` | v2.0 P0: `ScottPlot.WinUI` publish probe, `WaveformTap` (`CsvFireWater` / `KeyValueRegex` / resyncing `JustFloat`), split `WaveformViewport` (`SignalXY` + per-channel `IYAxis`) |
| **M9** | [M9-bus-monitor.md](M9-bus-monitor.md) | `[x] Completed` | v2.0 P1: Strictly-passive Dual-Port Bus Monitor (`ReadOnlySerialTransportDecorator`, `NullFrameStore`, `BusMonitorSession` arrival-order merger, Bus Monitor Tab) |
| **M10** | [M10-sequence-runner.md](M10-sequence-runner.md) | `[x] Completed` | v2.0 P1: Interactive `Send + Expect` `SequenceRunnerPanel` (`IInteractiveSequenceRunner` async matcher, AutoReply/TX mutual exclusion, single-step) & v2.0 release gate |
| **M11** | [M11-mcp-integration.md](M11-mcp-integration.md) | `[x] Completed` | v2.1: Zero-side-effect dual-transport MCP Server (persistent lazy Named Pipe `stdio` relay + opt-in Streamable HTTP `:11228`), 8 tools, isolated `mcp.json`, MCP-owned runner, `--headless`, tiered safety & Settings UI (`M11.0`-`M11.6`) |
| **M12** | [M12-network-forwarding.md](M12-network-forwarding.md) | `[x] Completed` | v2.1 P1: Serial-to-Network Forwarding (`ChingSerials.Core.Forwarding` TCP server/client + UDP, `NetworkForwardPanel`) for Linux/WSL2/CI observers with hot-plug survival |
| **M13** | [M13-cli.md](M13-cli.md) | `[x] Completed` | v2.2: standalone `cserial.exe` terminal-passthrough CLI for embedded interactive shells (`connect` with `Ctrl+C`/`Tab`/arrows forwarded, `Ctrl+]` exit, auto-reconnect, `--vt safe`, stream mode, `ls`), GitHub issue #2; no Core contract changes (`M13.0`-`M13.3`) |
| **M14** | [M14-updates-and-global-menu.md](M14-updates-and-global-menu.md) | `[x] Completed` | v2.3: static-manifest (`gh-pages` `updates/latest.json`) auto-update check, streaming SHA-256 verified download with non-blocking progress UI, Inno Setup `/SILENT /LAUNCHAFTERUPDATE` & Portable ZIP flows, Windows Terminal-style title-bar `∨` global menu, and `Settings -> About & Updates` (`M14.1`-`M14.4`) |

---

## 3. Multi-Agent Execution & Handoff Protocol

Every agent picking up a task card MUST follow these 5 steps:

1. **Read ONLY what's listed**: Read `AGENTS.md`, the task card's **Required Reading**, and inspect existing code in its **Owned Paths**.
2. **Respect Owned Paths**: Do not modify files owned by another concurrent task. If a shared contract in `M1.1` needs a change, finish or coordinate that contract update first and document it in `docs/specs/00-shared-contracts.md`.
3. **Write tests alongside code**: Every Core task ships with its unit tests in `tests/ChingSerials.Core.Tests/` in the same commit.
4. **Run the Imperative Quality Gate** before marking `[x]`: run `pwsh scripts/verify.ps1 -Fast` for every task (and `pwsh scripts/verify.ps1 -Full` when closing a milestone) and confirm exit code `0`.
5. **Leave a Handoff Note**: Update the task checkbox to `[x]` and add a 1–3 line **Handoff Note** under the task recording:
   - Exact files created/modified (or key entry points)
   - Any deviations, driver quirks encountered, or follow-ups for downstream tasks.
