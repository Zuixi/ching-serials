# Architecture Decision Records (ADRs)

ADRs capture **settled** architectural decisions and their rationale. AI agents MUST treat accepted ADRs as authoritative constraints and MUST NOT re-litigate or revert them without explicit user approval.

| ID | Title | Status |
|---|---|---|
| [ADR-0001](0001-winui3-unpackaged.md) | WinUI 3 Unpackaged Self-Contained on .NET 11 (`win-x64`) | Accepted (dual MSIX mode added by ADR-0015) |
| [ADR-0002](0002-serialportstream-over-system-io-ports.md) | Use `SerialPortStream` Instead of `System.IO.Ports` | Accepted |
| [ADR-0003](0003-cfgmgr32-over-wmi.md) | Use Win32 `CfgMgr32` / `SetupAPI` Instead of WMI for Discovery & Hot-Plug | Accepted |
| [ADR-0004](0004-raw-first-frame-store-and-smart-framing.md) | Raw-First Bounded Frame Store, Smart Default Framing & Decoupled Disk Recording | Accepted |
| [ADR-0005](0005-itemsrepeater-over-richeditbox.md) | Virtualized `ItemsRepeater` + 33 ms Batch Pump Over `RichEditBox` | Superseded by [ADR-0016](0016-win2d-directwrite-virtual-log-viewport.md) |
| [ADR-0006](0006-live-localization-via-res-key.md) | Live Localization via `Res.Key` Attached Property Over `x:Uid` | Accepted |
| [ADR-0007](0007-waveform-split-viewport-and-scottplot5.md) | Center Split-Pane Waveform Viewport & ScottPlot 5 Rendering Engine | Accepted (§2 amended by ADR-0012) |
| [ADR-0008](0008-multi-tab-per-session-di-scope.md) | Title-Bar Multi-Tab Shell, Per-Tab DI Scope & Strictly-Passive Bus Monitor Tabs | Accepted |
| [ADR-0009](0009-mcp-dual-transport-and-safety-model.md) | Dual-Transport MCP Server (Named Pipe + Streamable HTTP `:11228`), GUI Single-Host Model & Tiered Hardware Safety | Accepted (amended by ADR-0010, ADR-0011, and ADR-0018) |
| [ADR-0010](0010-mcp-isolation-and-zero-side-effect-amendments.md) | MCP Zero-Side-Effect Amendments (Isolated MCP Runner, `mcp.json` + DPAPI, Commit/Drain Emit, SDK-Free Core, Pipe-Based Election, Persistent Lazy Relay) | Accepted (amended by ADR-0011) |
| [ADR-0011](0011-mcp-protocol-sdk-authorization-and-testability-corrections.md) | MCP Protocol/SDK Corrections, Device-Bound Tab Grants & App-Testable Arbitration | Accepted |
| [ADR-0012](0012-off-thread-scottplot5-waveform-host.md) | Off-Thread ScottPlot 5 Waveform Host & Explicit `ScottPlot`/`SkiaSharp` Dependencies | Accepted |
| [ADR-0013](0013-cli-companion-exe-and-terminal-passthrough.md) | `cserial.exe` CLI Companion: Standalone Exe, Raw Terminal Passthrough, Core Reuse Without Core Changes | Accepted |
| [ADR-0014](0014-auto-update-and-global-menu.md) | Static-Manifest Auto-Update Check, Verified In-App Download & Windows Terminal-Style Global Menu | Accepted (`Store` flavor added by ADR-0015) |
| [ADR-0015](0015-microsoft-store-msix-packaging.md) | Microsoft Store MSIX Packaging, Store-Managed Updates & AppExecutionAlias Companion Exposure | Accepted |
| [ADR-0016](0016-win2d-directwrite-virtual-log-viewport.md) | GPU-Accelerated Direct2D / DirectWrite Virtual Log Viewport (Win2D) | Accepted (supersedes ADR-0005) |
| [ADR-0017](0017-modbus-rtu-raw-byte-tap-and-framer.md) | Pre-Framing `ISessionByteTap` Slot & Dedicated Modbus RTU Framer | Accepted |
| [ADR-0018](0018-mcp-http-optional-lan-bind.md) | Opt-In LAN Bind Mode (`0.0.0.0`) for MCP Streamable HTTP | Accepted (amends ADR-0009) |
