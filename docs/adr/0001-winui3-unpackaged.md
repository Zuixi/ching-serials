# ADR-0001: WinUI 3 Unpackaged Self-Contained on .NET 11 (`win-x64`)

- **Status**: Accepted (updated to .NET 11 with user approval on 2026-11-28)
- **Date**: 2026-11-28

## Context
Ching Serials targets Windows hardware/embedded developers who want native Windows 11 polish, zero runtime prerequisites, and frictionless portable usage (including copying to lab/factory PCs without admin rights).

## Decision
- Build the UI layer with **WinUI 3 (Windows App SDK)** on **.NET 11** (`net11.0-windows10.0.19041.0`, min `10.0.17763.0`), targeting `win-x64` for v1.0.
- Deploy **unpackaged & self-contained** with all three required MSBuild properties:
  - `WindowsPackageType=None`
  - `WindowsAppSDKSelfContained=true`
  - `EnableMsixTooling=true` (omitting this drops `.pri`/`.xbf` assets and crashes on startup)
- Distribute as an **unpackaged portable ZIP** (and later installer + `winget`). Do **not** promise or attempt `PublishSingleFile=true`.

## Consequences
- **Positive**: Native Fluent/Mica UI, zero .NET/WASDK pre-installation required, no admin privileges needed, supports Portable mode (`portable.txt`).
- **Negative / Trade-offs**: Published folder is ~150–250 MB with multiple native DLLs; cold startup requires disciplined lazy loading (`IToolPanel.CreateView()`, async post-activation discovery).
- **Alternatives Rejected**: WinForms/WPF (dated look & feel or manual Fluent styling burden), Electron/WebView2 (high memory footprint and non-native feel), MSIX-only (blocks frictionless portable USB-stick workflow).
