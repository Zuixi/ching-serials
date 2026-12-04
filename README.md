# Ching Serials

[中文文档](README-ZH.md)

A modern, open-source **serial port debugging tool for Windows** — enumerate COM ports, configure
port settings, send commands, and inspect received data in text or hex. Built with **C# and WinUI 3**.

> **Status: v2.1 release-ready (`M0`–`M12` complete).** Multi-Port Tabs, Split-Pane Live Waveform Plotting (`ScottPlot 5`), Strictly-Passive Dual-Port Bus Monitor, Interactive `Send + Expect` Sequence Runner, zero-side-effect dual-transport **MCP Server for AI agents**, and **Serial-to-Network Forwarding (TCP / UDP)** are all implemented and verified alongside the v1.x foundation, portable `win-x64` ZIP packaging, per-user Inno installer, and opt-in `winget` release workflows. See the [roadmap](#roadmap) below.

## Why another serial tool?

Classic serial assistants are aging (WinForms, .NET Framework 4.0, cluttered panels, ads), and modern
terminals are built for shells, not byte-level device debugging. Ching Serials aims at the middle
ground: a clean, progressive-disclosure Windows 11-style UI on top of a reliable, hot-plug-safe
modular engine, with the practical tools embedded developers actually reach for every day —
lossless Text/HEX/HEX+ASCII views, smart packet framing, quick commands, search/filter, CRC append,
timed send, streaming recording, and per-device memory of your settings.

## Features (v2.0 / v2.1)

- **Multi-Port Tabs (`TabView`)** — open multiple independent serial sessions in title-bar tabs with
  isolated per-tab DI scopes, atomic cross-tab port-lease conflict indicators & jump-to-owner actions,
  live Settings synchronization across tabs, and active-work close protection.
- **Live Waveform Plotting** — center split-pane (`Text` / `Split` / `Plot` modes) powered by
  `ScottPlot 5` (`SignalXY`) with independent per-channel Y-axes, cursor crosshair readout, zoom/pan,
  CSV/PNG export, and three built-in parsers: **CSV / FireWater**, **Key=Value Regex**, and resyncing
  binary **VOFA+ JustFloat** (`00 00 80 7F`).
- **Dual-Port Passive Bus Monitor** — dedicated Bus Monitor tabs (`Ctrl+Shift+T`) with strictly
  read-only `ReadOnlySerialTransportDecorator` (zero TX writes, DTR/RTS/flow-control locked off),
  arrival-order dual-channel merge (`[CH-A]` / `[CH-B]` with custom aliases), channel filtering,
  `NullFrameStore` memory isolation, independent slot auto-reconnect, and `.txt`/`.csv` export.
- **Interactive Command Sequence Runner** — `Send -> Expect RX -> Delay / Retry / Loop / Single-Step`
  panel with `O(1)` background matching, Arm-Before-Send race protection, live per-step `PASS (ms)` /
  `WAIT` / `TIMEOUT` / `RX OVERFLOW` pills, one-click Quick Command group import, and full bidirectional
  TX & Auto-Reply mutual exclusion (safe OFF-by-default).
- **AI agent integration (MCP, v2.1)** — a persistent lazy `stdio` relay (`ChingSerials.Mcp.exe`)
  exposes 8 tools (`serial_discover`, `serial_connection`, `serial_read`, `serial_send`,
  `serial_run_sequence`, `serial_waveform_summary`, `serial_control_pins`, `serial_log`), 2 resources
  with subscriptions, 2 prompts, and untrusted-device guidance to Claude Code, Cursor, VS Code,
  WSL2, or any MCP client. Discovery/list answers come from the shared catalog without launching the
  GUI; GUI-requiring calls use a session-scoped `CurrentUserOnly` Named Pipe with primary/secondary
  election. An opt-in, fail-closed loopback **Streamable HTTP** endpoint (`127.0.0.1:11228/mcp`,
  DPAPI-protected Bearer token, `Origin`/`Host` checks) serves remote SSH/container agents.
  `--headless` runs the same tools with no GUI at all. Safety: MCP is off until enabled, `mcp.json`
  is isolated from `settings.json`, the GUI always wins on TX conflicts, Emergency Pause cancels
  in-flight work, writes require explicit consent, and `release_for_flash` hands a port to an
  external flasher and reconnects by device fingerprint after USB re-enumeration.
- **Serial-to-Network Forwarding (v2.1, `M12`)** — expose any open serial session to Linux, WSL2, CI
  runners, or local scripts as a **TCP server**, **TCP client**, or **UDP** endpoint with bounded
  egress channels, copyable `socat` / `ssh -R` / `pyserial` interop commands, explicit LAN-exposure
  confirmation, live throughput badges, hot-plug/flash client survival, and automatic inbound-write
  suppression while an interactive or MCP sequence owns the wire.
- **Port explorer** — instant COM port enumeration via Win32 `CfgMgr32`/`SetupAPI` (no slow WMI)
  with friendly names, USB VID/PID and driver info; live hot-plug refresh; reconnects to a device
  even if it comes back under a new COM number.
- **Clean, full port configuration** — compact settings pill (`115200 · 8N1`) expanding on demand
  to custom baud rates, data bits, parity, stop bits, flow control, plus manual DTR/RTS control,
  line-status indicators, and quick `F5` connect/release for firmware flashing.
- **Receive view** — raw-first buffer with lossless switching between **Text**, **HEX**, and
  **HEX+ASCII**, UTF-8/GBK/GB18030/ASCII encoding, basic ANSI color support, smart default packet
  framing, `Ctrl+F` search & filter, timestamps, RX/TX coloring, pause-scroll, bounded memory under
  921600 baud floods, and RX/TX byte counters.
- **Send bar & Quick Commands** — text, HEX, or mixed escape input, configurable line endings
  (`\r` / `\n` / `\r\n` / none), searchable persisted send history, Enter-to-send, plus a saved
  **Quick Commands** snippet panel (`Ctrl+1..9`).
- **Debugging helpers** — timed/periodic send, safe-by-default **Auto-Reply** plugin, 10 checksum
  algorithms (CRC-16/32/8, LRC-8, Fletcher-16, Adler-32), and **streaming direct-to-file recording**
  plus `.txt`/`.csv`/`.bin` log export.
- **Quality of life** — per-device settings persistence, Portable mode, multi-instance support,
  Chinese & English UI, survives device unplug without crashing, clear "port busy" messages.
- **Zero install friction** — unpackaged, self-contained portable ZIP (extract and run; no admin
  rights or runtime prerequisites), plus an optional per-user installer and opt-in `winget` release
  automation.

## Tech stack

| Layer | Choice |
|---|---|
| Runtime | .NET 11, C# |
| UI | WinUI 3 (Windows App SDK), unpackaged & self-contained |
| Serial engine | [SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream) — a reliability-focused `SerialPort` replacement |
| MVVM / DI | CommunityToolkit.Mvvm, Microsoft.Extensions.DependencyInjection |
| Plotting | [ScottPlot 5](https://scottplot.net/) (`ScottPlot.WinUI` + SkiaSharp) |
| Agent integration | [ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) 2.4.0 — stdio relay + opt-in loopback Streamable HTTP |
| Tests | xUnit + [com0com](https://com0com.sourceforge.net/) virtual port pairs |

Architecture: a UI-free `ChingSerials.Core` library built from composable domain blocks and
pluggable TX/RX pipelines (`ISessionTap`, `IPacketFramer`, `IChecksumProvider`), with a thin
WinUI 3 workbench (`IToolPanel`) on top. See [docs/architecture.md](docs/architecture.md) for details.

## Standing on the shoulders of giants

This project learns from and borrows (with attribution) proven open-source work:

- **[Comrade](https://github.com/antoniovazquezblanco/Comrade)** (MIT) — WinUI 3 architecture,
  hot-plug/device-identity handling, and self-contained deployment configuration.
- **[SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream)** (Ms-PL) — the serial
  backend, used as a NuGet package.
- **[COMDBG](https://github.com/wenhuix/COMDBG)** (BSD-3) and
  **[diSerial](https://github.com/dsdtech-official/diSerial)** (Apache-2.0) — feature inspiration
  for the debugging-assistant workflow.

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for attribution details.

## Build & Run

```powershell
# Run full quality gate (docs, CPM, format, Release x64 build, Core tests, publish smoke)
pwsh scripts/verify.ps1 -Full

# Build portable win-x64 release ZIP + SHA256SUMS.txt (output: dist/)
pwsh scripts/verify.ps1 -Release -Version 0.0.4

# Launch directly in hardware-free Demo / Loopback mode
.\publish\win-x64\ChingSerials.App.exe --demo

# Serve the same 8 MCP tools without the GUI (stdio for an AI client)
.\publish\win-x64\ChingSerials.Mcp.exe --headless --port COM5
```

## Roadmap

- [x] Solution scaffold (Core / App / Tests) with self-contained WinUI 3 deployment
- [x] Discovery block: Win32 `CfgMgr32`/`SetupAPI` port enumeration + hot-plug + device identity
- [x] Transport & Processing blocks: `SerialPortStream`, smart framing, codecs (UTF-8/GBK/HEX), CRC16, ANSI SGR
- [x] Session pipeline: raw-first bounded frame store, `ISessionTap` fan-out, 33 ms UI batching & high-throughput benchmark
- [x] Workbench UI: connection bar + config flyout, virtualized receive view + `Ctrl+F` search/filter, send composer
- [x] Tool panels & storage: Quick Commands, Periodic Send, Line Signals, streaming recording & export, per-device profiles + Portable mode
- [x] zh-CN / en-US localization, Settings dialog, theme/DPI polish, and GitHub Actions portable ZIP release workflow
- [x] v1.1: Auto-Reply plugin (`AutoReplyTap` + `AutoReplyPanel`, safe OFF-by-default), extra checksums (CRC-32, CRC-8, LRC, Fletcher-16, Adler-32), optional installer + opt-in `winget` release automation
- [x] v2.0 (`M7`–`M10`): title-bar Multi-Port Tabs, split-pane Live Waveform Plotting (`ScottPlot 5` + FireWater/KeyValue/JustFloat), strictly-passive Dual-Port Bus Monitor, and interactive `Send + Expect` Sequence Runner
- [x] v2.1 (`M11`): zero-side-effect dual-transport MCP Server — persistent lazy `stdio` relay, Named Pipe election/failover, opt-in loopback Streamable HTTP, 8 tools + resources/prompts, `--headless`, isolated `mcp.json`, Emergency Pause, and user-always-wins workspace arbitration
- [x] v2.1 (`M12`): Serial-to-Network Forwarding (`TCP` server/client + `UDP`) for Linux/WSL2/CI observers with copyable `socat`/`ssh -R`/`pyserial` commands, LAN-exposure confirmation, hot-plug/flash survival, and sequence write lockout
- [ ] v2.2+ ideas: sandboxed scripting engine, transparent A-to-B bus bridging, auto-update

## Contributing

Agent-assisted development is welcome — read [AGENTS.md](AGENTS.md) first; it records the settled
architecture decisions and rules. Human contributors: open an issue before large changes so we can
keep the scope tight.

## License

[MIT](LICENSE)