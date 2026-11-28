# Testing & Verification Strategy

> Quality bar: Core logic is 100% testable without hardware or a WinUI window; hardware I/O paths are verified automatically via `com0com` virtual port pairs and high-throughput soak tests.

---

## 1. Test Pyramid

| Layer | Project | Hardware Needed? | Runs in CI? | Scope |
|---|---|---|---|---|
| **Unit Tests** | `tests/ChingSerials.Core.Tests` | No | Yes (every PR) | Framing, Hex/UTF-8/GBK codecs, CRC16, ANSI SGR parser, `RawFrameStore`, `DeviceIdentity`, `AtomicJsonStore`, `PeriodicSender`, `PortSession` (via `LoopbackSerialTransport`), Architecture dependency guard |
| **Integration Tests** | `tests/ChingSerials.IntegrationTests` | `com0com` virtual pair (Trait-filtered) | Optional / self-hosted | Real `SerialPortStream` open/close/read/write across `COMx <-> COMy`, baud/parity config, DTR/RTS signaling, COM>9, port-busy detection, 921600 baud soak |
| **UI Performance Prototype / Manual Matrix** | `src/ChingSerials.App` | Optional (can use built-in mock/loopback or real USB-UART) | Pre-release gate | 921600 flood UI FPS & memory bound, USB unplug mid-read, DPI/Theme switching, unpackaged clean-VM launch |

---

## 2. Mandatory Architecture Guard Tests

Include an automated test in `ChingSerials.Core.Tests/ArchitectureGuardTests.cs`:
1. `ChingSerials.Core` assembly MUST NOT reference `Microsoft.WindowsAppSDK`, `Microsoft.UI.*`, `WinRT.Runtime`, or `System.Management` (bans WMI re-introduction!).
2. `ChingSerials.Core` MUST NOT reference `System.IO.Ports` (enforces `SerialPortStream`).

---

## 3. Running Tests

```powershell
# Fast unit tests (no hardware, runs everywhere)
dotnet test tests/ChingSerials.Core.Tests

# Full solution build
dotnet build ChingSerials.sln -c Release

# Virtual-port integration tests (requires com0com pair configured via env vars)
$env:CHINGSERIALS_TEST_PORT_A = "COM20"
$env:CHINGSERIALS_TEST_PORT_B = "COM21"
dotnet test tests/ChingSerials.IntegrationTests
```

- Integration tests MUST check for `CHINGSERIALS_TEST_PORT_A` / `CHINGSERIALS_TEST_PORT_B` and **skip cleanly** (not fail) when absent, so `dotnet test` at solution root succeeds on developer machines without `com0com`.
- Note: `com0com` does **not** emulate hardware parity errors; test parity config plumbing only, not parity error interrupts, on virtual pairs.

---

## 4. Quantitative Performance & Reliability Gates (v1.0)

| Metric | Target | How Verified |
|---|---|---|
| Port enumeration latency (`CfgMgr32`) | `< 15 ms` (typical `< 5 ms`) | Benchmark/unit timer on dev machine |
| 921600 baud RX throughput (Loopback & com0com) | `>= 90 KB/s` sustained for 60s with 0 dropped frames in `FileRecorderTap` | Integration soak test |
| Memory ceiling under continuous RX flood | Working set stabilizes after `RawFrameStore` hits capacity (flat plateau, no unbounded growth) | Soak test checking managed heap before/after 100k frames |
| UI responsiveness under 921600 flood | `ReceiveViewport` stays interactive (`>= 30 FPS`, scrolling/pause/search responsive) | Manual benchmark with Loopback flood mode |
| Multi-instance JSON concurrency | 4 parallel writers x 100 saves = 0 corrupt files, 0 unhandled exceptions | Unit stress test on `AtomicJsonStore` |

---

## 5. Pre-Release Manual Test Matrix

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
