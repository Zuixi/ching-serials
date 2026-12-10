# Testing & Verification Strategy

> Quality bar: Core logic is 100% testable without hardware or a WinUI window; hardware I/O paths are verified automatically via `com0com` virtual port pairs and high-throughput soak tests.

---

## 1. Test Pyramid

| Layer | Project | Hardware Needed? | Runs in CI? | Scope |
|---|---|---|---|---|
| **Unit Tests** | `tests/ChingSerials.Core.Tests` | No | Yes (every PR) | Framing, Hex/UTF-8/GBK codecs, CRC16, ANSI SGR parser, `RawFrameStore`, `DeviceIdentity`, `AtomicJsonStore`, `PeriodicSender`, `PortSession` (via `LoopbackSerialTransport`), Architecture/Localization/UI-Style guards, SDK-free MCP domain (`src/ChingSerials.Core/Mcp`), and UI-free Updates domain (`src/ChingSerials.Core/Updates`) |
| **CLI Unit Tests** | `tests/ChingSerials.Cli.Tests` | No | Yes (every PR, `verify.ps1 -Fast`) | CLI args/key routing, `ReadOnlyJsonStore`, target resolution/config merge, `VtStreamFilter`/transcoders, and the fake-console `CliSessionHost`/reconnect/stream-mode behavior (`M13`) |
| **MCP Protocol / Relay Tests** | `tests/ChingSerials.Mcp.Tests` | No | Yes (every PR) | `McpCatalog`/hash parity, tool schemas & result projection, per-connection `McpPipeHost`, election, relay local answers/replay/disconnect, `--headless` agent service & stdio E2E |
| **App-layer Wiring Tests** | `tests/ChingSerials.App.Tests` | No | Yes (every PR) | WinUI dispatch, MCP lockout/user-wins/`ReleasedForFlash` wiring, `UpdateCoordinator` low-priority progress coalescing & safe apply handoff, and `AboutSettingsViewModel` state/error mapping (`M14`) |
| **Integration Tests** | `tests/ChingSerials.IntegrationTests` | `com0com` virtual pair (Trait-filtered) | Optional / self-hosted | Real `SerialPortStream` open/close/read/write across `COMx <-> COMy`, baud/parity config, DTR/RTS signaling, COM>9, port-busy detection, 921600 baud soak, the mandatory M11 MCP acceptance suite (`Mcp/**`), and the v2.2 CLI E2E slice (`Cli/**`) |
| **UI Performance Prototype / Manual Matrix** | `src/ChingSerials.App` | Optional (can use built-in mock/loopback or real USB-UART) | Pre-release gate | 921600 flood UI FPS & memory bound, USB unplug mid-read, DPI/Theme switching, unpackaged clean-VM launch, M11 MCP manual matrix |

---

## 2. Mandatory Architecture Guard Tests

Architecture guards are split across two projects because `ChingSerials.Core.Tests` references only `ChingSerials.Core`: checks 1-6 and the project-file half of 7 live in `ChingSerials.Core.Tests/ArchitectureGuardTests.cs`, while check 8 (and the runtime half of the CLI guard) lives in `ChingSerials.Cli.Tests`:
1. `ChingSerials.Core` assembly MUST NOT reference `Microsoft.WindowsAppSDK`, `Microsoft.UI.*`, `WinRT.Runtime`, or `System.Management` (bans WMI re-introduction!).
2. `ChingSerials.Core` MUST NOT reference `System.IO.Ports` (enforces `SerialPortStream`).
3. `ChingSerials.Core` / `ChingSerials.Core.Tests` MUST NOT reference `ModelContextProtocol*` or `Microsoft.AspNetCore*`, and the Core test runtime MUST NOT load those assemblies (`Z2`).
4. `ChingSerials.Mcp.Protocol` / `ChingSerials.Mcp` MUST NOT declare `Microsoft.AspNetCore*`, `Microsoft.WindowsAppSDK*`, `Microsoft.UI*`, or `WinRT.Runtime`.
5. In `ChingSerials.App`, `Microsoft.AspNetCore` references/usings are confined to `src/ChingSerials.App/Mcp/Http/**`.
6. `AppSettings` MUST expose no MCP properties (`Z1`); MCP settings live only in `mcp.json`.
7. `ChingSerials.Cli.csproj` `PackageReference`, `Reference`, and `ProjectReference` items allow only `ChingSerials.Core` and build-time `Microsoft.Windows.CsWin32` (rejecting `ChingSerials.App`, `ChingSerials.Mcp*`, WinUI/WindowsAppSDK, `ModelContextProtocol*`, and `Microsoft.AspNetCore*`), and `ChingSerials.Core.csproj` MUST NOT declare `<InternalsVisibleTo>` for `cserial` or `ChingSerials.Cli` (Spec 13 §11.1).
8. Runtime guards in `ChingSerials.Cli.Tests`: `typeof(Program).Assembly.GetReferencedAssemblies()` on `cserial` and the `ChingSerials.Cli.Tests.deps.json` transitive closure contain none of the forbidden packages above.
9. Updates isolation guards (`M14`): `AppSettings` exposes no runtime update timestamps or skipped versions (isolated in `update-state.json`); `AddChingSerialsCore` builds cleanly under `ValidateOnBuild = true, ValidateScopes = true`; `src/ChingSerials.Cli/**` contains zero update/network calls (`U10`); `MainWindow.xaml` and `Controls/UpdateBanner.xaml` stay at `0` accent budget while `Blocks/Settings/AboutSettingsView.xaml` allows at most `1` (`U11`).

---

## 3. M11 MCP Acceptance Suite

`tests/ChingSerials.IntegrationTests/Mcp/**` is mandatory before shipping v2.1. Tests that need hardware use `[Com0ComFact]` and skip cleanly without `CHINGSERIALS_TEST_PORT_A/B`; virtual-transport, pipe, relay, and `--headless` tests always run:

1. **Contention & arbitration** — concurrent user/MCP writes are frame-atomic and wire order equals TX `SequenceId` order; the full `McpTabArbiter` matrix (`TAB_BUSY`, `conflict_source`, user-wins `user_periodic`).
2. **`ReleasedForFlash` & reconnect** — writes/open denied while released; reconnect is the way out; optional com0com release -> external flasher -> reopen round-trip.
3. **Cancellation & Emergency Pause** — an in-flight blocking `serial_read` wait is cancelled immediately, the pause persists across store instances, and the policy gate denies later calls with `PAUSED`.
4. **Pipe election & relay failover** — two hosts elect one primary, the secondary promotes on primary exit, a pending relay call receives `GUI_UNAVAILABLE`, and the next call reconnects and replays `initialize`.
5. **Wait-tap overflow & scan budget** — `marker:data_loss` -> `WAIT_OVERFLOW`; >2,500 scanned frames -> `SCAN_BUDGET_EXCEEDED`, in both tail and forward-scan modes.
6. **Security & DPAPI/ACL** — the Bearer token never appears as plaintext, survives a fresh store load, `mcp.json` has a current-user-only DACL, and concurrent `UpdateAsync` from two stores loses no field.
7. **Zero side effects** — `DataFrame` is exactly 48 bytes on x64, a load on a missing path creates no `mcp.json`/lock/`settings.json`, and no ASP.NET Core assembly is loaded.
8. **Dual-era protocol & relay** — the real `ChingSerials.Mcp.exe` answers legacy `initialize`/`tools/list` and modern `server/discover` (`resultType: "complete"`, cache hints) for all 8 tools without spawning a GUI, exiting 0 promptly after stdin EOF.
9. **`--headless`** — `--allow-write` without `--port` exits 2; stdio `serial_discover` reports `host_role=headless`; a com0com pinned port opens 8N1 with DTR/RTS low, rejects other ports, and shuts down cleanly.

---

## 3a. M13 CLI Suites

The shipped v2.2 CLI slice is covered at three levels:

1. **Unit** — `tests/ChingSerials.Cli.Tests/**` (AnyCPU-only: args, key routing, VT filter, transcoders, resolver, read-only store, fake-console session host) runs in `verify.ps1 -Fast`/`-Full` and must complete in under 5 seconds.
2. **E2E** — `tests/ChingSerials.IntegrationTests/Cli/**` stages `cserial.exe` with a `portable.txt` marker so it targets an isolated temp data directory, then drives it in redirected-stdin stream mode over com0com (skips cleanly without `CHINGSERIALS_TEST_PORT_A/B`). It asserts byte round-trips, `--hex`/`--encoding`/`--log`, `ls --json`, the `2`/`3`/`4`/`6` exit codes, pipe-vs-disk `--vt` defaults, and that no `ChingSerials.App` process is spawned.
3. **Publish staging & smoke** — `verify.ps1 -Full` (after the App publish and MCP staging) publishes `ChingSerials.Cli`, copies `cserial.exe`/`cserial.dll`/`cserial.deps.json`/`cserial.runtimeconfig.json` into `publish/win-x64` without overwriting App/MCP files, asserts `ChingSerials.Core.dll` version and SHA-256 parity, then runs the Spec 13 §11.3 smoke (`--version`, `ls --json`, `connect COM999` -> `3`, `connect COM999 --baud 10` -> `6`, zero `ChingSerials.App` processes). PR CI runs `-Fast` only, so this smoke is local/release-only.

Raw-mode console behavior and Inno installer PATH tests are covered by the manual matrix in [Spec 13 §11.4](../specs/13-cli.md#114-manual-matrix); a ConPTY harness is a documented follow-up, not a v2.2 gate.

---

## 4. Running Tests

```powershell
# Fast unit tests (no hardware, runs everywhere)
dotnet test tests/ChingSerials.Core.Tests

# Full solution build
dotnet build ChingSerials.sln -c Release

# Virtual-port integration tests (requires com0com pair configured via env vars)
$env:CHINGSERIALS_TEST_PORT_A = "COM20"
$env:CHINGSERIALS_TEST_PORT_B = "COM21"
dotnet test tests/ChingSerials.IntegrationTests

# MCP protocol/relay/headless tests (no hardware)
dotnet test tests/ChingSerials.Mcp.Tests

# CLI unit tests (M13)
dotnet test tests/ChingSerials.Cli.Tests

# App-layer MCP tests (WinUI dispatch/arbitration wiring)
dotnet test tests/ChingSerials.App.Tests -p:Platform=x64
```

- Integration tests MUST check for `CHINGSERIALS_TEST_PORT_A` / `CHINGSERIALS_TEST_PORT_B` and **skip cleanly** (not fail) when absent, so `dotnet test` at solution root succeeds on developer machines without `com0com`.
- Note: `com0com` does **not** emulate hardware parity errors; test parity config plumbing only, not parity error interrupts, on virtual pairs.

---

## 5. Quantitative Performance & Reliability Gates (v1.0)

| Metric | Target | How Verified |
|---|---|---|
| Port enumeration latency (`CfgMgr32`) | `< 15 ms` (typical `< 5 ms`) | Benchmark/unit timer on dev machine |
| 921600 baud RX throughput (Loopback & com0com) | `>= 90 KB/s` sustained for 60s with 0 dropped frames in `FileRecorderTap` | Integration soak test |
| Memory ceiling under continuous RX flood | Working set stabilizes after `RawFrameStore` hits capacity (flat plateau, no unbounded growth) | Soak test checking managed heap before/after 100k frames |
| UI responsiveness under 921600 flood | `ReceiveViewport` stays interactive (`>= 30 FPS`, scrolling/pause/search responsive) | Manual benchmark with Loopback flood mode |
| Multi-instance JSON concurrency | 4 parallel writers x 100 saves = 0 corrupt files, 0 unhandled exceptions | Unit stress test on `AtomicJsonStore` |

---

## 6. Pre-Release Manual Test Matrix

Must be executed and checked off before tagging any v1.x release:

- [ ] **USB unplug mid-read**: Pull USB cable during active 115200/921600 stream -> no crash, state moves to `Reconnecting`.
- [ ] **USB replug on different COM port**: Plug same device into another USB port -> auto-detected by `DeviceIdentity`, settings restored, auto-reconnected.
- [ ] **Port occupied by another app**: Open COM port in another tool, click Open in Ching Serials -> clear localized "Port busy" message, no crash.
- [ ] **Firmware flash workflow (`F5`)**: Disconnect with `F5`, flash MCU via external flasher, reconnect with `F5`.
- [ ] **COM > 9**: Connect and transfer data on `COM10` or higher.
- [ ] **CH340 (2024-11+ Windows driver)**: Open/close/DTR/RX/TX without spontaneous disconnect (`SerialPortStream #152`).
- [ ] **Garbage / wrong baud rate**: Mismatched baud producing invalid UTF-8/GBK/GB18030 bytes -> renders escaped `\xHH` cleanly (zero `U+FFFD`, zero crashes), displays dismissible baud-mismatch hint, switching to HEX+ASCII shows exact raw bytes.
- [ ] **1 Mbps / 921600 flood (1000–3000 lines/s) + streaming record**: Run 2 minutes -> UI stays smooth, memory flat, "display trimmed / recording lossless" badge shows if capped, Pause freezes UI only while recorded `.bin` matches 100% of RX bytes.
- [ ] **Portable mode & clean machine launch**: Unzip Release package + add `portable.txt` on a clean Windows 10/11 x64 VM without .NET installed -> launches, saves config inside `./data/`.
- [ ] **Two simultaneous instances**: Open two Ching Serials windows on two COM ports -> independent sessions, no settings corruption.
- [ ] **zh-CN & en-US**: Switch UI language -> zero missing resource keys, zero clipped buttons.

### v2.1 MCP Manual Matrix

Execute before tagging a v2.1 release (Spec 12 §9):

- [ ] **Emergency Pause**: During a 30 s `serial_read` wait and mid-sequence -> immediate `PAUSED` / `CANCELLED`, no later MCP write. Pause survives a GUI restart and applies to a second window.
- [ ] **Dual-client contention**: Two MCP clients plus manual typing on one tab -> frame-atomic TX, `TAB_BUSY` for conflicting sequences, user input always wins.
- [ ] **SSH reverse tunnel**: Remote agent -> `ssh -N -R 11228:127.0.0.1:11228` -> loopback HTTP with a regenerated token; missing/wrong token `401`, foreign `Origin` `403`.
- [ ] **Opt-in LAN bind (ADR-0018)**: Switching to `LAN (0.0.0.0)` or re-enabling HTTP while `Lan` is persisted requires explicit `ContentDialog` confirmation (default Cancel) routed through `IDialogService`; closing the Settings window from its title bar while the confirmation dialog is open does not crash or wedge subsequent dialogs; LAN mode serves a remote peer with a valid Bearer token, rejects wrong token `401` / foreign `Origin` `403` / wrong-port `Host` `403`; a failed `0.0.0.0` bind fails closed without taking the Named Pipe down; StatusStrip/Settings show `(LAN)` only while LAN-bound.
- [ ] **`release_for_flash` with renumbering**: ESP32 / RP2040 returns on a different COM number -> release, flash externally, `reconnect` resolves by fingerprint within `wait_for_port_ms`; `restore_pins` stays false.
- [ ] **HTTP port conflict**: Occupy `11228` -> HTTP fails closed while the Named Pipe remains operational.
- [ ] **Elevated GUI vs non-elevated relay**: Relay reports `GUI_UNAVAILABLE` with an integrity diagnostic instead of silently launching.
- [ ] **IDE start without GUI launch**: Opening the workspace in an MCP-aware IDE answers `initialize`/`tools/list` locally and spawns zero `ChingSerials.App` processes.

### v2.2 CLI Manual Matrix

Execute before tagging a v2.2 release (the full normative checklist is [Spec 13 §11.4](../specs/13-cli.md#114-manual-matrix)):

- [ ] **1. Interactive keys**: Tab completion, Up/Down history, Left/Right/Home/End/Delete/Insert/Backspace (both `--backspace` modes), bare `Esc` (clean within ~30 ms), `F5`-`F12`, `Ctrl+Left`/`Right`, `Shift+Home`/`End`, and `Ctrl+A/E/U/K` behave as a terminal on Windows Terminal and conhost.
- [ ] **2. `Ctrl+C` and clean exit**: `Ctrl+C` interrupts a device command while the CLI keeps running; `Ctrl+]` exits even after `F5`, `Ctrl+Left`, or an `ESC[6n` redraw, with no lost/duplicated parent-shell keystrokes, bracketed paste disabled again (`CSI ?2004l`), QuickEdit restored, and unchanged code pages.
- [ ] **3. Output rendering and reset**: SGR colors, `clear`, bare `LF` (no staircasing), `CSI 6n` probes answered; exiting after `?25l`, `CSI 1;3 r`, and color output restores a clean prompt under both `--vt safe` and `--vt raw`; `htop`/`vi` work only under `--vt raw` while `--vt safe` blocks OSC, scrollback clear, mouse, and alternate-screen sequences.
- [ ] **4. Reconnect across re-enumeration**: Unplug/replug (including rapid `< 150 ms` and ESP32-S3 USB COM renumbering) reconnects through the single-flight controller with zero double-open in `--log`; `s` confirms DTR/RTS start low and explicit pin state survives reconnect.
- [ ] **5. Port busy**: Opening a port held by the GUI exits `4` with the contract message; closing the GUI tab and rerunning succeeds.
- [ ] **6. Interrupt and close**: `Ctrl+Break` and closing the terminal restore the parent console and release the port without hanging; click-dragging in conhost during a 921600 flood causes no stall or drop notice.
- [ ] **7. Paste and flood**: Bracketed paste containing `0x1D` does not exit on Windows Terminal/VS Code and the documented conhost raw-paste limitation is visible; large pastes neither corrupt output nor arm chords; a 921600 baud flood keeps the process responsive with a drop notice and filter recovery.
- [ ] **8. Non-ASCII and IME**: UTF-8 (including 4-byte emoji/CJK), a GBK device with `--encoding gbk`, and an active Microsoft Pinyin IME do not break `Ctrl+]`/`Ctrl+^`/`Ctrl+C`/plain typing.
- [ ] **9. Host terminals**: PowerShell, `cmd.exe`, Windows Terminal, VS Code, `| tee`, `> rx.bin`, `--hex > boot.hex`, and `type cmds.txt | cserial connect COM5` (stream mode with console stdout) render cleanly; Git Bash/mintty shows the stream-mode fallback notice; legacy conhost stderr notices contain no raw `^[2m`.
- [ ] **10. Inno installer PATH**: With `addtopath` ticked, a new shell resolves `cserial` and `WM_SETTINGCHANGE` was broadcast; all-users mode updates `HKLM` (not an admin's `HKCU`); unticked installs leave `Path` byte-identical with no broadcast; upgrades preserve state; `/SILENT /TASKS="addtopath"` applies it; uninstall removes only `{app}` and preserves all other entries.

### v2.3 Auto-Update & Global Menu Manual Matrix

Execute before tagging a v2.3 release (the full normative checklist is [Spec 14 §7.3](../specs/14-updates.md#73-pre-release-manual-matrix-recorded-in-m14-handoff-notes)):

- [ ] **1. GitHub Pages manifest check**: Enable GitHub Pages (`gh-pages` branch, deploy from root) on `Zuixi/ching-serials`, publish a test tag, verify `https://zuixi.github.io/ching-serials/updates/latest.json` returns HTTP `200` (UTF-8 without BOM, valid `installer`/`portable` SHA-256 digests, real changelog notes), and verify `304 Not Modified` on an in-session manual re-check.
- [ ] **2. Global menu, shortcuts & responsive UI**: Verify every item in the title-bar `∨` dropdown (`New Serial Tab`, `New Bus Monitor Tab`, `New Window` + `Ctrl+Shift+N`, `Settings`, `Open Data Folder`, `Keyboard Shortcuts`, dynamic Update item, `Help & Documentation`, `Report an Issue`, `About`), live `en-US` / `zh-CN` switching (including dynamic menu and banner text), Light & Dark themes, `720 x 480` minimum window width, and `SettingsWindow` at `460 DIP` height with 200% text scaling.
- [ ] **3. Non-blocking progress under 921600 flood**: Run Demo 921600 loopback flood in a serial tab while downloading an update in `Settings -> About & Updates`; verify smooth viewport scrolling/logging, responsive `Cancel`, and uninterrupted download across closing/reopening `SettingsWindow`.
- [ ] **4. Installed Inno Setup upgrade (per-user & per-machine)**: Install version `N` via `setup.exe`, trigger in-app upgrade to `N+1` from `SettingsWindow` (including while `MainWindow` is minimized), verify open `cserial.exe` / `ChingSerials.Mcp.exe` triggers the non-destructive sibling dialog, verify silent upgrade relaunches `ChingSerials.App.exe` on `N+1` at medium integrity (`runasoriginaluser`), and verify clicking **No** on a per-machine UAC prompt leaves `ChingSerials.App.exe` alive with retry guidance.
- [ ] **5. Unattended `winget` parity check**: Run `setup.exe /SILENT` (without `/LAUNCHAFTERUPDATE`) and confirm `ChingSerials.App.exe` is NOT auto-launched.
- [ ] **6. Portable ZIP workflow**: Run from an extracted ZIP (with `portable.txt`, without `portable.txt`, and from a copied installed folder), verify flavor badge shows `Portable`, download verifies SHA-256 into `Downloads`, and **Show in Folder** selects the ZIP in Explorer.
