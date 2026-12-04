# Testing & Verification Strategy

> Quality bar: Core logic is 100% testable without hardware or a WinUI window; hardware I/O paths are verified automatically via `com0com` virtual port pairs and high-throughput soak tests.

---

## 1. Test Pyramid

| Layer | Project | Hardware Needed? | Runs in CI? | Scope |
|---|---|---|---|---|
| **Unit Tests** | `tests/ChingSerials.Core.Tests` | No | Yes (every PR) | Framing, Hex/UTF-8/GBK codecs, CRC16, ANSI SGR parser, `RawFrameStore`, `DeviceIdentity`, `AtomicJsonStore`, `PeriodicSender`, `PortSession` (via `LoopbackSerialTransport`), Architecture dependency guard, plus the SDK-free MCP domain (`src/ChingSerials.Core/Mcp`) |
| **MCP Protocol / Relay Tests** | `tests/ChingSerials.Mcp.Tests` | No | Yes (every PR) | `McpCatalog`/hash parity, tool schemas & result projection, per-connection `McpPipeHost`, election, relay local answers/replay/disconnect, `--headless` agent service & stdio E2E |
| **App-layer MCP Tests** | `tests/ChingSerials.App.Tests` | No | Yes (every PR) | WinUI dispatch, lockout recompute, user-wins cancellation wiring, `ReleasedForFlash` lease/banner behavior |
| **Integration Tests** | `tests/ChingSerials.IntegrationTests` | `com0com` virtual pair (Trait-filtered) | Optional / self-hosted | Real `SerialPortStream` open/close/read/write across `COMx <-> COMy`, baud/parity config, DTR/RTS signaling, COM>9, port-busy detection, 921600 baud soak, plus the mandatory M11 MCP acceptance suite (`Mcp/**`) |
| **UI Performance Prototype / Manual Matrix** | `src/ChingSerials.App` | Optional (can use built-in mock/loopback or real USB-UART) | Pre-release gate | 921600 flood UI FPS & memory bound, USB unplug mid-read, DPI/Theme switching, unpackaged clean-VM launch, M11 MCP manual matrix |

---

## 2. Mandatory Architecture Guard Tests

Include an automated test in `ChingSerials.Core.Tests/ArchitectureGuardTests.cs`:
1. `ChingSerials.Core` assembly MUST NOT reference `Microsoft.WindowsAppSDK`, `Microsoft.UI.*`, `WinRT.Runtime`, or `System.Management` (bans WMI re-introduction!).
2. `ChingSerials.Core` MUST NOT reference `System.IO.Ports` (enforces `SerialPortStream`).
3. `ChingSerials.Core` / `ChingSerials.Core.Tests` MUST NOT reference `ModelContextProtocol*` or `Microsoft.AspNetCore*`, and the Core test runtime MUST NOT load those assemblies (`Z2`).
4. `ChingSerials.Mcp.Protocol` / `ChingSerials.Mcp` MUST NOT declare `Microsoft.AspNetCore*`, `Microsoft.WindowsAppSDK*`, `Microsoft.UI*`, or `WinRT.Runtime`.
5. In `ChingSerials.App`, `Microsoft.AspNetCore` references/usings are confined to `src/ChingSerials.App/Mcp/Http/**`.
6. `AppSettings` MUST expose no MCP properties (`Z1`); MCP settings live only in `mcp.json`.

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

## 3a. M13 CLI Suites (Planned)

`tests/ChingSerials.Cli.Tests/**` (AnyCPU-only: args, key routing, VT filter, transcoders, resolver, read-only store, fake-console session host) runs in `verify.ps1 -Fast`. `tests/ChingSerials.IntegrationTests/Cli/**` stages `cserial.exe` with `portable.txt` and drives it in redirected-stdin stream mode over com0com (skips cleanly without `CHINGSERIALS_TEST_PORT_A/B`). Raw-mode console behavior and Inno installer PATH tests are covered by the manual matrix in [Spec 13 §11.4](../specs/13-cli.md#114-manual-matrix); a ConPTY harness is a documented follow-up, not a v2.2 gate.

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
- [ ] **`release_for_flash` with renumbering**: ESP32 / RP2040 returns on a different COM number -> release, flash externally, `reconnect` resolves by fingerprint within `wait_for_port_ms`; `restore_pins` stays false.
- [ ] **HTTP port conflict**: Occupy `11228` -> HTTP fails closed while the Named Pipe remains operational.
- [ ] **Elevated GUI vs non-elevated relay**: Relay reports `GUI_UNAVAILABLE` with an integrity diagnostic instead of silently launching.
- [ ] **IDE start without GUI launch**: Opening the workspace in an MCP-aware IDE answers `initialize`/`tools/list` locally and spawns zero `ChingSerials.App` processes.
