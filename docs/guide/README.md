# Ching Serials User Guide

- **Home:** [Back to README](../../README.md)
- **Language:** [Chinese (zh-CN)](zh-CN/README.md)

Welcome to the **Ching Serials** documentation. Whether you are plugging in your first microcontroller, plotting live PID telemetry, debugging from the terminal, or pairing an AI coding agent with real hardware, pick the guide that matches what you want to do.

---

## Guides by Scenario

| Guide | What You Will Learn | Best For |
|---|---|---|
| **[1. Getting Started](getting-started.md)** | Install or run portable, try Demo mode without hardware, open your first COM port safely, switch Text/HEX/encoding losslessly, record logs, and manage multi-port tabs. | First-time users & daily serial debugging |
| **[2. Workbench & Debugging Tools](workbench-tools.md)** | Plot live waveforms (with copy-paste C / Arduino / Python firmware snippets), wire a passive dual-port Bus Monitor, import SSCOM quick commands, and automate tests with Auto-Reply and `Send + Expect` sequences. | Embedded bring-up, sensor tuning & protocol analysis |
| **[3. AI Agent Integration (MCP)](ai-mcp-guide.md)** | Connect Claude Code, Cursor, VS Code, WSL 2, or remote SSH agents; configure safe per-tab permissions; run automated build-flash-reconnect loops; and use `--headless` mode. | AI-assisted hardware debugging & CI workflows |
| **[4. CLI (`cserial`) & Network Forwarding](cli-and-forwarding.md)** | Use `cserial.exe` as a raw passthrough serial terminal or pipeable script tool, and bridge Windows COM ports to Linux / WSL 2 / Python via TCP or UDP (`socat`, `ssh -R`, `pyserial`). | Terminal-first workflows & cross-OS development |
| **[5. FAQ & Troubleshooting](troubleshooting.md)** | Fast fixes for busy ports, blank USB-CDC output, garbled text, board resets, blank waveforms, Git Bash / PowerShell quirks, MCP permission errors, and locating crash logs. | Quick problem solving |

---

## Quick Orientation: Which Tool Should I Use?

Ching Serials ships three executables in the same folder:

| Executable | Role | When to Reach for It |
|---|---|---|
| **`ChingSerials.App.exe`** | Native WinUI 3 desktop workbench | Interactive multi-port sessions, HEX inspection, live waveform plots, passive dual-port bus sniffing, sequences, and network forwarding. |
| **`cserial.exe`** | Standalone console terminal & stream CLI | Embedded Linux / Zephyr / NuttX / RTOS shells (`Ctrl+C`, `Tab`, arrows forwarded directly), shell scripts, and piped captures without opening a window. |
| **`ChingSerials.Mcp.exe`** | Companion MCP server (`stdio` relay & `--headless`) | Configured inside Claude Code, Cursor, VS Code, or other MCP clients so AI agents can inspect or coordinate with your serial hardware. |

---

## Looking for Developer Docs?

Engineering architecture, specs, and decision records live alongside this guide:

- [System Architecture](../architecture.md)
- [Architecture Decision Records (ADRs)](../adr/README.md)
- [Packaging & Release Notes](../../packaging/README.md)
- [Contributing & Agent Rules](../../AGENTS.md)
