# Ching Serials

[中文文档](README-ZH.md)

A modern, open-source **serial port debugging tool for Windows** — enumerate COM ports, configure
port settings, send commands, and inspect received data in text or hex. Built with **C# and WinUI 3**.

> **Status: early development.** The design is settled and documented; the solution is being
> scaffolded. See the [roadmap](#roadmap) below.

## Why another serial tool?

Classic serial assistants are aging (WinForms, .NET Framework 4.0, cluttered panels, ads), and modern
terminals are built for shells, not byte-level device debugging. Ching Serials aims at the middle
ground: a clean, progressive-disclosure Windows 11-style UI on top of a reliable, hot-plug-safe
modular engine, with the practical tools embedded developers actually reach for every day —
lossless Text/HEX/HEX+ASCII views, smart packet framing, quick commands, search/filter, CRC append,
timed send, streaming recording, and per-device memory of your settings.

## Planned features (v1.0)

- **Port explorer** — instant COM port enumeration via Win32 `CfgMgr32`/`SetupAPI` (no slow WMI)
  with friendly names, USB VID/PID and driver info; live hot-plug refresh; reconnects to a device
  even if it comes back under a new COM number.
- **Clean, full port configuration** — compact settings pill (`115200 · 8N1`) expanding on demand
  to custom baud rates, data bits, parity, stop bits, flow control, plus manual DTR/RTS control,
  line-status indicators, and quick `F5` connect/release for firmware flashing.
- **Receive view** — raw-first buffer with lossless switching between **Text**, **HEX**, and
  **HEX+ASCII**, UTF-8/GBK encoding, basic ANSI color support, smart default packet framing,
  `Ctrl+F` search & filter, timestamps, RX/TX coloring, pause-scroll, bounded memory under
  921600 baud floods, and RX/TX byte counters.
- **Send bar & Quick Commands** — text or hex input, configurable line endings (`\r` / `\n` / `\r\n` / none),
  send history, Enter-to-send, plus a saved **Quick Commands** snippet panel.
- **Debugging helpers** — timed/periodic send, CRC16 append, and **streaming direct-to-file recording**
  plus `.txt`/`.csv`/`.bin` log export. *(Auto-reply ships as a modular plugin in v1.1.)*
- **Quality of life** — per-device settings persistence, Portable mode, multi-instance support
  (debug two ports side-by-side), Chinese & English UI, survives device unplug without crashing,
  clear "port busy" messages.
- **Zero install friction** — unpackaged, self-contained portable ZIP (extract and run; no admin
  rights or runtime prerequisites), with installer & `winget` distribution planned.

## Tech stack

| Layer | Choice |
|---|---|
| Runtime | .NET 10, C# |
| UI | WinUI 3 (Windows App SDK), unpackaged & self-contained |
| Serial engine | [SerialPortStream](https://github.com/jcurl/RJCP.DLL.SerialPortStream) — a reliability-focused `SerialPort` replacement |
| MVVM / DI | CommunityToolkit.Mvvm, Microsoft.Extensions.DependencyInjection |
| Tests | xUnit + [com0com](https://com0com.sourceforge.net/) virtual port pairs |

Architecture: a UI-free `ChingSerials.Core` library built from six composable domain blocks and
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

See `THIRD-PARTY-NOTICES` (added with the first code) for attribution details.

## Roadmap

- [ ] Solution scaffold (Core / App / Tests) with self-contained WinUI 3 deployment
- [ ] Discovery block: Win32 `CfgMgr32`/`SetupAPI` port enumeration + hot-plug + device identity
- [ ] Transport & Processing blocks: `SerialPortStream`, smart framing, codecs (UTF-8/GBK/HEX), CRC16, ANSI SGR
- [ ] Session pipeline: raw-first bounded frame store, `ISessionTap` fan-out, 33 ms UI batching & high-throughput benchmark
- [ ] Workbench UI: connection bar + config flyout, virtualized receive view + `Ctrl+F` search/filter, send composer
- [ ] Tool panels & storage: Quick Commands, Periodic Send, Line Signals, streaming recording & export, per-device profiles + Portable mode
- [ ] zh-CN / en-US localization
- [ ] v1.1: Auto-Reply plugin (`AutoReplyTap` + `AutoReplyPanel`), `winget` packaging
- [ ] v2 ideas: multi-port tabs, waveform plotting, scripting, dual-port bus monitoring

## Contributing

Agent-assisted development is welcome — read [AGENTS.md](AGENTS.md) first; it records the settled
architecture decisions and rules. Human contributors: open an issue before large changes so we can
keep the scope tight.

## License

MIT (license file lands with the first code commit).