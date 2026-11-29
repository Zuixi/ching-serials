# Milestone Task Board & Multi-Agent Handoff Protocol

> This folder breaks Ching Serials v1.0 into **small, independently verifiable work packages** organized by milestone (`M0` through `M5`). Multiple AI agents can execute independent tasks in parallel without stepping on each other's files.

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
```

- **Parallelizable lanes**:
  - After `M1.1`, **three agents can build `M1.2` (Discovery), `M1.3` (Transport), and `M1.4` (Processing) completely in parallel** (zero overlapping source files!).
  - After `M2`, **`M3` (Workbench MVP), `M4.1` (Storage Core), and `M4.2` (Automation Core) can run in parallel**.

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
