<div align="center">

<img src="docs/assets/logo.png" width="96" height="96" alt="Ching Serials Logo" />

# Ching Serials

**A modern Windows serial port workbench built for embedded engineers and AI-assisted hardware debugging.**

[![Latest Release](https://img.shields.io/github/v/release/Zuixi/ching-serials?include_prereleases&style=flat-square&color=15803d&label=Release)](https://github.com/Zuixi/ching-serials/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?style=flat-square&logo=windows&logoColor=white)](https://github.com/Zuixi/ching-serials/releases/latest)
[![CI](https://img.shields.io/github/actions/workflow/status/Zuixi/ching-serials/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/Zuixi/ching-serials/actions/workflows/ci.yml)
[![MCP Ready](https://img.shields.io/badge/MCP-8%20Tools%20%C2%B7%20stdio%20%2F%20HTTP-7c3aed?style=flat-square)](#ai-agent-integration-mcp)
[![License: MIT](https://img.shields.io/badge/License-MIT-3b82f6?style=flat-square)](LICENSE)

[简体中文](README-ZH.md) · [Download](#download-and-quick-start) · [User Guide](docs/guide/README.md) · [Features](#features) · [Modbus RTU](#modbus-rtu-master--frame-decoder) · [CLI (`cserial`)](#command-line-companion) · [AI / MCP](#ai-agent-integration-mcp) · [Network Forwarding](#serial-to-network-forwarding) · [Shortcuts](#keyboard-shortcuts) · [Build](#build-from-source)

<br />

<img src="docs/assets/workbench-hero.gif" alt="Ching Serials — Live workbench demo: multi-port tabs, Win2D DirectWrite ANSI log, ScottPlot 5 live waveforms, lossless HEX+ASCII view, Modbus RTU decoder, Send+Expect sequence runner, and passive dual-port bus monitor" width="100%" />

*Live walkthrough on built-in virtual serial ports (`DEMO-LOOPBACK` & `DEMO-BUS`) — multi-port tabs, GPU-accelerated Win2D DirectWrite log, off-thread ScottPlot 5 waveforms, lossless Text / HEX+ASCII switching, Modbus RTU decoder, `Send + Expect` sequences, and passive dual-port bus monitoring.*

</div>

---

## Why Ching Serials?

Legacy serial assistants are stuck in WinForms with cluttered dialogs, freezing logs, and ads; modern terminal emulators are built for shells rather than byte-level hardware debugging. **Ching Serials** bridges the gap as a focused, instrument-grade Windows 11 desktop workbench:

- **Fast & Crash-Safe Engine** — Millisecond Win32 `CfgMgr32`/`SetupAPI` port discovery (no WMI lag), live hot-plug refresh, automatic reconnection even when a USB-UART re-enumerates to a new COM number, and a GPU-accelerated **Win2D DirectWrite** log viewport (`< 1 ms` frame draws) with bounded memory under 921600+ baud floods.
- **Lossless Raw-First Inspection** — Switch between **Text**, **HEX**, and **HEX+ASCII** or **UTF-8 / GBK / GB18030 / ASCII** at any time without losing history; arbitrary cross-row and `Alt+Drag` column block selection; DTR/RTS stay strictly user-controlled so ESP32/Arduino boards never reset unexpectedly on connect.
- **Built-In Lab Instruments** — Live multi-channel waveform plotting, **Modbus RTU Master & live `t3.5` frame decoder**, strictly-passive dual-port bus sniffing, interactive `Send + Expect` test sequences, an always-visible **Activity Rail** with live status dots, and a global **Command Palette** (`Ctrl+Shift+P`) in one clean window.
- **AI, CLI & Cross-OS Ready** — Native **MCP Server** (`ChingSerials.Mcp.exe`) for Claude Code, Cursor, VS Code, and WSL 2; standalone **`cserial.exe`** raw terminal CLI for shells and pipes; and **TCP / UDP serial forwarding** with one-click `socat`, `ssh -R`, and `pyserial` commands.
- **Zero Install Friction** — Self-contained `win-x64` portable ZIP or per-user installer. No `.NET` runtime installation, no admin rights, and optional `portable.txt` self-contained storage.

---

## Download and Quick Start

> **System Requirements:** Windows 10 (1809 / build 17763+) or Windows 11, **x64**. All runtimes are bundled.

| Package | Best For | How to Use |
|---|---|---|
| **Portable ZIP**<br>`ChingSerials-*-win-x64-portable.zip` | Zero-install, USB drives, isolated setups | [Download from GitHub Releases](https://github.com/Zuixi/ching-serials/releases/latest), extract, and run `ChingSerials.App.exe`. |
| **Per-User Installer**<br>`ChingSerials-*-win-x64-setup.exe` | Standard desktop install with Start Menu, optional `cserial` on `PATH` & clean uninstall | [Download from GitHub Releases](https://github.com/Zuixi/ching-serials/releases/latest) and run — no administrator privileges required. |

### Try Without Hardware

Don't have a board plugged in? Click **Try Demo** on the welcome screen (or launch with `--demo`) to open a virtual loopback port, or press `Ctrl+Shift+T` and toggle **Demo Bus** to inspect live dual-channel Host ↔ MCU bus traffic.

```powershell
.\ChingSerials.App.exe --demo
```

### Portable Mode

Create an empty file named `portable.txt` next to `ChingSerials.App.exe`. All settings, device profiles, quick commands, sequences, forwarding rules, and captures are then stored locally in a sibling `data/` directory instead of `%LOCALAPPDATA%\ChingSerials`.

<details>
<summary><strong>Windows SmartScreen & SHA-256 Verification</strong></summary>

Release binaries are currently unsigned open-source builds. If Windows Defender SmartScreen shows a warning on first run, verify the file hash against `SHA256SUMS.txt` from the GitHub Release, then select **More info → Run anyway**:

```powershell
Get-FileHash .\ChingSerials-*-win-x64-portable.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

</details>

### User Guides

New to Ching Serials or looking for step-by-step recipes? Browse the full **[User Guide](docs/guide/README.md)**:

- **[1. Getting Started](docs/guide/getting-started.md)** — Install/portable layout, connecting your first board, DTR/RTS safety, lossless Text/HEX views, and recording.
- **[2. Workbench & Debugging Tools](docs/guide/workbench-tools.md)** — Live waveform firmware snippets (C / Arduino / Python / JustFloat), passive dual-port Bus Monitor wiring, SSCOM `.ini` import, Auto-Reply, and `Send + Expect` sequences.
- **[3. AI Agent Guide (MCP)](docs/guide/ai-mcp-guide.md)** — Setup for Claude Code, Cursor, VS Code, WSL 2, and SSH, plus automated flash-and-reconnect workflows and `--headless` mode.
- **[4. CLI (`cserial`) & Network Forwarding](docs/guide/cli-and-forwarding.md)** — Interactive terminal keys, stream scripting, and Linux / WSL 2 `socat` & `ssh -R` recipes.
- **[5. FAQ & Troubleshooting](docs/guide/troubleshooting.md)** — Busy ports, silent USB-CDC boards, garbled text, blank waveforms, SmartScreen, and crash logs.

---

## Features

### Core Serial Workbench

| Area | Capabilities |
|---|---|
| **Port Discovery & Config** | Instant Win32 `CfgMgr32`/`SetupAPI` enumeration with USB VID/PID, serial number, and driver details; hot-plug auto-refresh; per-device remembered settings; compact `115200 · 8N1` pill expanding to custom baud rates, data/parity/stop bits, flow control, manual DTR/RTS, line-signal LEDs, and `F5` flash-friendly open/release. |
| **Receive Viewport** | GPU-accelerated **Win2D DirectWrite** virtual log canvas (`< 1 ms` draws); lossless **Text / HEX / HEX+ASCII** switching with zero-reprojection toggles & `O(1)` HEX geometry; **UTF-8 / GBK / GB18030 / ASCII** encodings; ANSI SGR colors; arbitrary cross-row & `Alt+Drag` column block selection; smart auto packet framing; `Ctrl+F` floating search & inline highlight; timestamps, RX/TX badges & counters; clear live/paused scroll state; bounded buffer at high baud rates. |
| **Send & Automation** | Text, HEX, or mixed-escape payloads; per-device remembered line endings (`\r`, `\n`, `\r\n`, none); searchable persisted send history; always-visible **Activity Rail** with live task dots & `Ctrl+Shift+P` **Command Palette**; grouped **Quick Commands** (`Ctrl+1..9` + SSCOM `.ini` import); **Periodic Send**; safe-by-default **Auto-Reply** with cooldown/rate guards; **9 checksums** (`CRC-16/MODBUS`, `CRC-16/CCITT`, `CRC-32/ISO-HDLC`, `CRC-8/SMBUS`, `XOR-8`, `SUM-8`, `LRC-8`, `Fletcher-16`, `Adler-32`). |
| **Recording, Menu & Updates** | Direct-to-disk **streaming capture** for long soak tests; `.txt`, `.csv`, and raw `.bin` export; unified Windows Terminal-style title-bar global menu (`∨`); automatic static-manifest update checks (`Settings → About & Updates`) with non-blocking SHA-256 verified downloads (one-click silent upgrade for installed builds or Downloads-folder ZIP reveal for portable builds); Windows 11 Dark & Light themes; **English & 简体中文** live language switching; multi-instance safe atomic storage. |

---

### Multi-Port Tabs & Live Waveform Plotting

Open multiple independent serial sessions side by side in native Windows 11 title-bar tabs (`Ctrl+T`). Cross-tab port-lease badges immediately flag occupied ports with jump-to-owner navigation, settings stay synchronized across tabs, and active sessions prompt before closing.

Press `Alt+W` (or toggle **Log / Split / Plot**) to inspect live numeric telemetry without leaving your log:

- **Off-Thread ScottPlot 5 Engine** — Rasterization, zoom/pan, and crosshair lookups run off the UI thread so dense telemetry never stalls window dragging or scrolling.
- **Independent Per-Channel Y-Axes** — Focus any channel's scale, toggle visibility, rename channels inline, read exact values via crosshair cursor, and export **CSV** or **PNG**.
- **3 Built-In Parsers** — **CSV / FireWater** (with optional prefix filter), **Key=Value / Custom Regex**, and binary **VOFA+ JustFloat** (`00 00 80 7F` tail with automatic frame resync).

---

### Strictly-Passive Dual-Port Bus Monitor

Tap TX and RX lines simultaneously with two USB-UART adapters using a dedicated Bus Monitor tab (`Ctrl+Shift+T`):

<img src="docs/assets/bus-monitor.png" alt="Ching Serials — Strictly-Passive Dual-Port Bus Monitor" width="100%" />

- **Zero Bus Interference** — Hardware-safe read-only mode guarantees zero TX writes and locks DTR/RTS and flow control off so probed lines are never disturbed.
- **Arrival-Order Dual Merge** — Interleaves both channels chronologically with customizable aliases (e.g., `HOST` / `MCU`), one-click `All / A / B` channel filters, independent slot auto-reconnect, live waveform plotting, a built-in strictly-passive **Modbus RTU Decoder** drawer, and `.txt` / `.csv` export.

---

### Modbus RTU Master & Frame Decoder

Debug industrial sensors, PLCs, and RS-485 slaves without switching tools via the docked **Modbus RTU** panel on the Activity Rail:

<img src="docs/assets/modbus-rtu.png" alt="Ching Serials — Modbus RTU Master and Live t3.5 Frame Decoder with HEX log and waveform" width="100%" />

- **Active Master Read, Write & Polling** — Issue one-shot or periodic reads and writes across standard public function codes (`FC01`–`FC06`, `FC0F`, `FC10`) including broadcast writes (`Slave ID = 0`), with live register decoding in `UInt16`, `Int16`, `Hex16`, `Binary16`, `UInt32`, `Int32`, and IEEE-754 `Float32` across `ABCD` / `CDAB` / `BADC` / `DCBA` byte orders.
- **Viewport-Independent `t3.5` Framer & Live Decoder** — Consumes raw wire bytes prior to display framing with baud-rate-aware `t3.5` silence detection and CRC-16 early PDU boundary splitting, so live decoding stays rock-solid even in Text mode or when payloads contain `0x0A`.
- **Safe Cross-Module Arbitration & Passive Bus Decoding** — Coordinates TX ownership cleanly with Sequence Runner, Network Forwarding, and MCP (user always wins), and ships as a strictly-passive decoder drawer inside Dual-Port Bus Monitor tabs (`CH-A` / `CH-B`).

---

### Interactive `Send + Expect` Sequence Runner

Automate board bring-up, AT-command handshakes, and regression checks directly from the docked **Sequence Runner** panel:

<img src="docs/assets/sequence-runner.png" alt="Ching Serials — Interactive Send + Expect Sequence Runner" width="100%" />

- **Declarative Verification** — Chain `Send → Expect RX → Delay` steps with substring, regex, or HEX matching, configurable retries, loop counts, and single-step execution.
- **Race-Free Matching & Live Pills** — Arms the RX matcher before transmitting each frame and displays live `PASS (ms)` / `WAIT` / `TIMEOUT` badges per step.
- **Safe Mutual Exclusion** — Automatically locks manual TX, Auto-Reply, and inbound network forwarding while a sequence owns the wire, and imports existing Quick Command groups in one click.

---

## Command-Line Companion

`cserial.exe` is a standalone console companion staged right beside `ChingSerials.App.exe` and `ChingSerials.Mcp.exe`. It attaches to any serial port as a transparent terminal for embedded shells — forwarding `Ctrl+C`, `Tab`, and arrow keys byte-for-byte, sanitizing untrusted terminal escapes, and reconnecting across USB re-enumeration without launching the GUI or modifying settings.

```powershell
# Discover ports
cserial ls                         # human-readable table
cserial ls --json                  # machine-readable JSON
cserial ls --watch                 # live hot-plug arrival/removal stream

# Connect interactively (reuses saved per-device profile read-only when present)
cserial connect COM5 -b 115200     # explicit COM port
cserial connect                    # auto-select when only one port exists
cserial connect last               # last device recorded in settings.json
cserial connect 303a:1001          # match a unique USB device by VID:PID

# Script, pipe, and record
type cmds.txt | cserial connect COM5                       # stream mode (exits on RX idle)
cserial connect COM5 > rx.bin                              # byte-exact binary capture
cserial connect COM5 --log session.txt --log-format text   # log while working interactively
```

- **True Terminal Passthrough** — `Ctrl+C`, `Tab`, arrow keys, and every regular keystroke go directly to the device (`Ctrl+C` never kills the CLI). Exit unconditionally with `Ctrl+]`, or press `Ctrl+^` for a 2 s command chord (`b` 250 ms break, `d` toggle DTR, `r` toggle RTS, `c` reconnect, `s` status, `x` exit, `?` help, `Ctrl+^ Ctrl+^` literal `0x1E`; pass `--command-key none` to disable chords).
- **Output Sanitizing (`--vt`)** — Defaults to `--vt safe` on consoles and pipes (passes SGR colors, cursor moves, and line editing while blocking OSC 52 clipboard/title writes, alternate screen, RIS reset, DA/XTWINOPS, mouse/focus reporting, and C1 controls). Switches to `--vt raw` automatically when stdout is redirected to a file (or pass `--vt raw` explicitly for `htop`/`vi`), and `--hex` prints a 16-byte diagnostic hex dump.

<details>
<summary><strong>Stream Mode, Git Bash / PowerShell Notes, Exit Codes &amp; Adding <code>cserial</code> to PATH</strong></summary>

**Stream Mode & Shells** — Whenever stdin is not a Windows console (pipes, files, or Git Bash/mintty), `cserial` runs in backpressure-safe stream mode (`--idle-exit <ms>`, default `1000`; `--duration <ms>` bounds capture). If unsent stdin bytes remain on timeout or unplug, `cserial` prints `error: <n> bytes could not be sent.` and exits `5`. For interactive mode use Windows Terminal, `conhost`, VS Code's integrated terminal, or `winpty`. In Windows PowerShell 5.1, set UTF-8 output before piping non-ASCII text (PowerShell 7+ defaults to UTF-8):

```powershell
[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
"version`r`n" | cserial connect COM5
```

**Exit Codes**

| Code | Meaning |
|---|---|
| `0` | Normal exit (exit key, stream complete, `--duration` elapsed, `ls`, `--help`/`--version`) |
| `1` | Unexpected failure |
| `2` | Usage / syntax error or conflicting flags |
| `3` | No such, ambiguous, or empty target, or `--wait-timeout` expired |
| `4` | Port busy or access denied |
| `5` | Device removed, reconnect timeout, or unsent stdin bytes |
| `6` | Invalid serial configuration |
| `130` | Interrupted (`Ctrl+Break`, console close, or stream-mode `Ctrl+C`) |

**Adding `cserial` to PATH** — Portable ZIP users can invoke `cserial.exe` by path or add its folder manually. The installer provides an opt-in **"Add cserial to PATH"** task (silent install: `/SILENT /TASKS="addtopath"`, upgrade: `/MERGETASKS="addtopath"`), and uninstall removes only its own PATH entry.

</details>

---

## AI Agent Integration (MCP)

Ching Serials ships with `ChingSerials.Mcp.exe` — a companion **Model Context Protocol (MCP)** server that lets AI coding agents inspect boot logs, probe AT/CLI consoles, run bring-up sequences, read waveform statistics, and coordinate firmware flashing alongside you.

> **Zero Side Effects by Default:** MCP is **completely off** until you enable it in **Settings → AI & MCP**. While disabled, no MCP background server, pipe, HTTP port, badge, or UI indicator is active. Settings live in an isolated `mcp.json` file.

### Quick Setup

1. Open **Settings → AI & MCP** (`Ctrl+,`) and enable **AI / MCP access** (plus the specific capabilities you want to allow).
2. Add `ChingSerials.Mcp.exe` (located beside `ChingSerials.App.exe`) to your MCP client — or copy the pre-filled snippet directly from Settings:

<table>
<tr>
<td width="50%" valign="top">

**Claude Code**
```powershell
claude mcp add ching-serials -- "C:\path\to\ChingSerials.Mcp.exe"
```

**Cursor** (`.cursor/mcp.json`)
```json
{
  "mcpServers": {
    "ching-serials": {
      "command": "C:\\path\\to\\ChingSerials.Mcp.exe"
    }
  }
}
```

</td>
<td width="50%" valign="top">

**VS Code** (`.vscode/mcp.json`)
```json
{
  "servers": {
    "ching-serials": {
      "type": "stdio",
      "command": "C:\\path\\to\\ChingSerials.Mcp.exe"
    }
  }
}
```

**WSL 2**
```json
{
  "mcpServers": {
    "ching-serials": {
      "command": "/mnt/c/path/to/ChingSerials.Mcp.exe"
    }
  }
}
```

</td>
</tr>
</table>

<details>
<summary><strong>Headless CLI Mode (No GUI) & Remote SSH / Streamable HTTP</strong></summary>

**Headless Mode** — Run the same 8 MCP tools directly over `stdio` in CI or terminal-only workflows without launching the desktop window (capabilities are strictly opt-in):

```powershell
# Read-only on a pinned port
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200

# Explicitly allow sending commands and pin/connection control on COM5
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200 --allow-write --allow-hw-control
```

**Remote / LAN / Container Agents (Streamable HTTP)** — Enable **Streamable HTTP** in **Settings → AI & MCP** (defaults to loopback `http://127.0.0.1:11228/mcp` with optional confirmed LAN `0.0.0.0` access, protected by a Windows DPAPI-encrypted Bearer token and strict `Origin`/`Host` validation). For untrusted or non-LAN servers, keep Localhost (`127.0.0.1`) and forward it over SSH:

```powershell
ssh -N -R 127.0.0.1:11228:127.0.0.1:11228 <user>@<server>
```

</details>

### Tools, Resources & Prompts

| Tool | Access | Description |
|---|---|---|
| `serial_discover` | Read-only | List COM ports, device identities, open tabs, pin states, and active MCP permissions. |
| `serial_read` | Read-only | Page received frames (`since_seq` / `next_seq`) or wait cleanly on patterns / idle settle instead of polling. |
| `serial_waveform_summary` | Read-only | Return per-channel min, max, mean, and latest values from the active waveform parser. |
| `serial_send` | Write | Send text, HEX, or mixed payloads with optional inline response expectation. |
| `serial_run_sequence` | Write | Run a saved or inline `Send + Expect` sequence with retries and live progress notifications. |
| `serial_connection` | Hardware | Open, close, `release_for_flash` (hand port to `esptool` / `pyocd` / `STM32CubeProgrammer`), and `reconnect` by device fingerprint after USB re-enumeration. |
| `serial_control_pins` | Hardware | Control DTR/RTS lines, pulse reset profiles, or send a line break. |
| `serial_log` | Write / Capture | Insert `[MCP]` timeline markers or start/stop sandboxed file captures under `captures/`. |

Also exposes live MCP **Resources** (`serial://ports`, `serial://sessions`, `serial://sessions/{tabId}/recent`) and diagnostic **Prompts** (`diagnose_boot_log`, `analyze_hex_protocol`).

### Safety Guarantees

- **Per-Tab Consent & Granular Capabilities** — Read, Write, Hardware Control, and Capture are toggled independently; per-tab mode requires clicking the toolbar `MCP` badge on each tab (never persisted across restarts).
- **Human Always Wins** — Manual typing, disconnects, or one-click **Emergency Pause** immediately preempt and cancel in-flight agent operations; passive Bus Monitor tabs stay strictly read-only.
- **Lazy Relay & Untrusted Data Labeling** — IDE startup answers `initialize` and `tools/list` locally without launching the GUI; all device bytes are tagged `device_untrusted` to guard against prompt injection from firmware output.

---

## Serial-to-Network Forwarding

Bridge any open Windows COM port to **Linux**, **WSL 2**, **CI runners**, or local Python scripts via the docked **Network Forwarding** panel:

<img src="docs/assets/network-forwarding.png" alt="Ching Serials — Serial-to-Network Forwarding with live TCP bridge and waveform" width="100%" />

- **TCP Server, TCP Client & UDP Rules** — Run multiple forwarding rules per tab with read-only (`RX →`) or bidirectional (`⇄`) modes, bounded egress queues, and live status-bar throughput indicators (`⇄ 1`).
- **One-Click Linux Interop Commands** — Copy ready-to-run commands straight from any active TCP rule:
  ```bash
  # Expose the Windows COM port as a virtual /tmp/vcom0 PTY in Linux / WSL 2
  socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:41234

  # Forward across SSH to a remote Linux build box
  ssh -R 41234:127.0.0.1:41234 user@linux-host

  # Read directly from Python via pyserial
  python3 -c "import serial; s = serial.serial_for_url('socket://127.0.0.1:41234'); print(s.read(64))"
  ```
- **Flash & Sequence Safe** — Remote clients stay connected while the physical USB device unplugs or reflashes; binding non-loopback LAN addresses requires explicit confirmation; inbound remote writes pause automatically while an interactive or MCP sequence owns the wire.

---

## Keyboard Shortcuts

| Category | Shortcut | Action |
|---|---|---|
| **Tabs & Windows** | `Ctrl+T` / `Ctrl+Shift+T` | New Serial tab / New Passive Bus Monitor tab |
| | `Ctrl+Shift+N` | Open a new Ching Serials window |
| | `Ctrl+W` | Close current tab |
| | `Ctrl+Tab` / `Ctrl+Shift+Tab` | Next / Previous tab |
| **Connection & View** | `F5` | Open / Close (Release) port |
| | `Ctrl+K` | Focus port picker |
| | `Ctrl+Shift+P` | Open Command Palette (search commands, panels, or quick commands) |
| | `Alt+W` | Cycle center layout (`Log` → `Split` → `Plot`) |
| | `Ctrl+F` | Search & filter receive log |
| | `Ctrl+P` | Pause / Resume auto-scroll |
| | `Ctrl+L` | Clear receive viewport |
| | `Alt+Drag` | Rectangular column block selection in Receive Viewport (`HEX` / `HEX+ASCII`) |
| **Sending & Settings** | `Ctrl+E` | Focus send input (`Enter` sends, `Shift+Enter` newline) |
| | `Alt+C` | Send `Ctrl+C` (`0x03`) interrupt byte to device |
| | `Ctrl+1` … `Ctrl+9` | Trigger Quick Command slot 1–9 |
| | `Ctrl+,` / `F1` | Open Settings / Keyboard Shortcuts help |

---

## Tech Stack and Architecture

| Layer | Technology |
|---|---|
| **Runtime & Language** | .NET 11, C# (nullable & strict analyzers enabled) |
| **Desktop UI** | WinUI 3 (Windows App SDK), unpackaged & self-contained |
| **Log Viewport** | [Win2D](https://github.com/microsoft/Win2D) (`Microsoft.Graphics.Win2D`, GPU-accelerated Direct2D / DirectWrite) |
| **Serial Engine** | [RJCP.SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream) + Win32 `CfgMgr32`/`SetupAPI` via `CsWin32` |
| **Live Plotting** | [ScottPlot 5](https://scottplot.net/) + SkiaSharp (off-thread render worker) |
| **MVVM & DI** | CommunityToolkit.Mvvm, Microsoft.Extensions.DependencyInjection |
| **MCP Protocol** | [ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) (stdio relay + opt-in Streamable HTTP) |
| **Testing** | xUnit + [com0com](https://com0com.sourceforge.net/) virtual serial pairs |

Ching Serials separates a UI-free domain library (`ChingSerials.Core`) from a thin WinUI 3 workbench (`ChingSerials.App`), standalone terminal CLI (`cserial.exe`), and companion MCP server (`ChingSerials.Mcp.exe`). See [docs/architecture.md](docs/architecture.md) for the full design and [docs/adr/README.md](docs/adr/README.md) for architecture decision records.

---

## Build from Source

<details>
<summary><strong>Prerequisites & Build / Verification Commands (.NET 11 SDK on Windows x64)</strong></summary>

1. Install the [.NET 11 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/11.0) on Windows 10/11.
2. Run the unified verification script:

```powershell
# Preflight environment check (.NET 11 SDK, git hooks, optional com0com ports)
pwsh scripts/verify.ps1 -Doctor

# Fast verification gate (docs, CPM, formatting, Release x64 build, Core & zero-side-effect tests)
pwsh scripts/verify.ps1 -Fast

# Full verification gate (+ Integration, MCP, App tests, and self-contained publish smoke check)
pwsh scripts/verify.ps1 -Full

# Build portable win-x64 release ZIP + SHA256SUMS.txt (output: dist/)
pwsh scripts/verify.ps1 -Release -Version 1.0.0
```

See [packaging/README.md](packaging/README.md) for Inno Setup installer packaging details.

</details>

---

## Roadmap

- [x] Core serial engine (Win32 `CfgMgr32` hot-plug, `SerialPortStream`, raw-first buffer, smart framing, Text/HEX/HEX+ASCII, UTF-8/GBK/GB18030, ANSI SGR)
- [x] Daily debugging workbench (Quick Commands, Periodic Send, Auto-Reply, 9 checksums, streaming capture & export, Portable mode, EN/ZH UI)
- [x] Multi-port title-bar tabs, off-thread ScottPlot 5 live waveform plotting, strictly-passive Dual-Port Bus Monitor, and interactive `Send + Expect` Sequence Runner
- [x] Dual-transport MCP Server (`stdio` relay, `--headless`, opt-in Streamable HTTP with loopback default + confirmed LAN mode) and Serial-to-Network Forwarding (`TCP` / `UDP`)
- [x] Standalone `cserial.exe` command-line companion (raw terminal passthrough, `Ctrl+]` exit, `Ctrl+^` chords, `--vt safe` sanitizing, `ls` discovery, stream mode, opt-in PATH installer task)
- [x] Static-manifest auto-update checks (`Settings → About & Updates` with non-blocking SHA-256 verified download progress, Inno Setup `/LAUNCHAFTERUPDATE` & Portable ZIP workflows) and unified title-bar global menu (`∨`, `Ctrl+Shift+N`)
- [x] GPU-accelerated Win2D DirectWrite virtual log viewport, modernized Activity Rail & Command Palette (`Ctrl+Shift+P`), cold-start optimization, and **Modbus RTU Master + `t3.5` Frame Decoder** (with passive Bus Monitor integration)
- [ ] Upcoming ideas: sandboxed scripting engine, transparent A-to-B bus bridging

---

## Contributing and Credits

Contributions are welcome — open an issue before major changes to align on scope. AI-assisted contributors should read [AGENTS.md](AGENTS.md) first for project conventions and verification gates.

Ching Serials builds on proven open-source work (see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)):

- **[Comrade](https://github.com/antoniovazquezblanco/Comrade)** (MIT) — WinUI 3 architecture, hot-plug device identity, and self-contained deployment patterns.
- **[SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream)** (Ms-PL) — Reliable cross-driver serial port backend.
- **[COMDBG](https://github.com/wenhuix/COMDBG)** (BSD-3) & **[diSerial](https://github.com/dsdtech-official/diSerial)** (Apache-2.0) — Workflow inspiration for debugging assistant ergonomics.

## License

Released under the [MIT License](LICENSE).
