# Architecture Decision Records (ADRs)

ADRs capture **settled** architectural decisions and their rationale. AI agents MUST treat accepted ADRs as authoritative constraints and MUST NOT re-litigate or revert them without explicit user approval.

| ID | Title | Status |
|---|---|---|
| [ADR-0001](0001-winui3-unpackaged.md) | WinUI 3 Unpackaged Self-Contained on .NET 11 (`win-x64`) | Accepted |
| [ADR-0002](0002-serialportstream-over-system-io-ports.md) | Use `SerialPortStream` Instead of `System.IO.Ports` | Accepted |
| [ADR-0003](0003-cfgmgr32-over-wmi.md) | Use Win32 `CfgMgr32` / `SetupAPI` Instead of WMI for Discovery & Hot-Plug | Accepted |
| [ADR-0004](0004-raw-first-frame-store-and-smart-framing.md) | Raw-First Bounded Frame Store, Smart Default Framing & Decoupled Disk Recording | Accepted |
| [ADR-0005](0005-itemsrepeater-over-richeditbox.md) | Virtualized `ItemsRepeater` + 33 ms Batch Pump Over `RichEditBox` | Accepted |
| [ADR-0006](0006-live-localization-via-res-key.md) | Live Localization via `Res.Key` Attached Property Over `x:Uid` | Accepted |
| [ADR-0007](0007-waveform-split-viewport-and-scottplot5.md) | Center Split-Pane Waveform Viewport & ScottPlot 5 Rendering Engine | Accepted |
| [ADR-0008](0008-multi-tab-per-session-di-scope.md) | Title-Bar Multi-Tab Shell, Per-Tab DI Scope & Strictly-Passive Bus Monitor Tabs | Accepted |
