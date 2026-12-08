# 1. Getting Started

- **Index:** [User Guide](README.md)
- **Next:** [2. Workbench & Debugging Tools](workbench-tools.md)
- **Language:** [Chinese (zh-CN)](zh-CN/getting-started.md)

Get from download to inspecting live serial traffic in under five minutes.

---

## 1. Install or Run Portable

> **Requirements:** Windows 10 (version 1809 / build 17763 or newer) or Windows 11 on **x64**. The `.NET` runtime and Windows App SDK are bundled — no separate runtime installation is needed.

Download either artifact from [GitHub Releases](https://github.com/Zuixi/ching-serials/releases/latest):

- **Portable ZIP (`ChingSerials-*-win-x64-portable.zip`)**: Extract anywhere and run `ChingSerials.App.exe`. Ideal for USB drives, lab benches, or keeping multiple isolated copies.
- **Per-User Installer (`ChingSerials-*-win-x64-setup.exe`)**: Standard Windows install under your user profile with Start Menu shortcuts and a clean uninstaller — no administrator privileges required. During installation you can also opt in to **Add cserial to PATH** to use the CLI globally.

### Enable Portable Mode (Optional)

By default, Ching Serials stores settings under `%LOCALAPPDATA%\ChingSerials\`. To keep everything inside the app folder instead:

1. Create an empty file named `portable.txt` next to `ChingSerials.App.exe`.
2. Restart the app. A `Portable` pill appears in the bottom-right status bar, and all data moves into a sibling `data/` directory:

```text
<AppFolder>/
  ChingSerials.App.exe
  cserial.exe
  ChingSerials.Mcp.exe
  portable.txt
  data/
    settings.json          # Theme, language, font size, layout preferences
    device-profiles.json   # Remembered baud/framing/view settings per USB device
    quick-commands.json    # Saved Quick Commands & groups
    auto-reply-rules.json  # Auto-Reply rules (master switch always starts OFF)
    sequences.json         # Interactive Send + Expect sequences
    forward-rules.json     # Serial-to-Network forwarding rules
    send-history.json      # Searchable send history
    mcp.json               # Created ONLY if you enable AI / MCP in Settings
    captures/              # Created lazily for sandboxed MCP captures
    logs/                  # Diagnostic crash logs (created only if needed)
```

---

## 2. Try Without Hardware (Demo Mode)

Want to explore the interface before plugging in a board?

- On the welcome screen, click **Try Demo** (or launch `ChingSerials.App.exe --demo`). Ching Serials opens a virtual `DEMO-LOOPBACK` port that echoes anything you send back as RX.
- For a live two-way stream, press `Ctrl+Shift+T` to open a **Bus Monitor** tab and click **Demo Bus** in the toolbar to watch simulated `HOST ↔ MCU` frames stream in real time.
- You can also toggle a high-rate simulated telemetry flood under **Settings (`Ctrl+,`) → Developer Tools**.

---

## 3. Connect Your First Board

![Ching Serials main workbench showing tabs, receive viewport, live waveform, and quick commands](../assets/workbench-hero.png)

1. **Plug in your USB-UART adapter or dev board.** The port list refreshes automatically via Win32 hot-plug notifications — no restart or manual rescan required.
2. **Select the port (`Ctrl+K`).** Each entry shows the COM number alongside its friendly name, USB `VID:PID`, and serial number so you can tell multiple boards apart easily.
3. **Verify port settings.** Click the compact pill next to the port picker (for example `115200 · 8N1`) to adjust:
   - **Baud rate** — choose a standard preset or type any custom rate (`110` to `4,000,000`).
   - **Data bits, Parity, Stop bits, Flow control** — standard `8N1 / None` by default.
   - **Initial DTR / RTS** — **both default to OFF** so boards like ESP32 or Arduino do not reset unexpectedly when you connect. If your board uses native USB CDC (e.g., ESP32-S3 USB-Serial/JTAG, RP2040, STM32 VCP, Arduino Leonardo) and stays silent until a terminal signals presence, turn **Initial DTR** on or toggle it in the **Line Signals** tool panel.
   - **Auto-reconnect** — keeps your session alive across cable unplugs and bootloader resets, even if Windows assigns a different COM number on re-enumeration.
4. **Open the port (`F5`).** The status pill turns green (`Connected`).

> **Tip for firmware flashing:** Press **`F5`** to release the COM port before running `esptool`, `idf.py flash`, `STM32CubeProgrammer`, or Arduino upload, then press **`F5`** again right after flashing finishes. Your scrollback and settings stay intact.

Every device's port configuration, receive view mode, encoding, framing, and explicit send line ending preference are automatically remembered by USB device fingerprint in `device-profiles.json`.

---

## 4. Inspect Received Data

Ching Serials stores **raw bytes first** in a bounded ring buffer and renders them on demand. That means you can change display settings retroactively without losing a single byte of history:

- **View Modes (`Text` / `HEX` / `HEX+ASCII`)**: Switch back and forth at any time to re-render existing frames as readable text, pure hex bytes, or side-by-side hex + ASCII.
- **Encoding (`UTF-8` / `GBK` / `GB18030` / `ASCII`)**: Pick the text encoding in the receive toolbar dropdown. Because raw bytes are stored losslessly, switching encoding re-decodes existing buffered logs immediately and also controls how outgoing `Text` / `MIX` commands are encoded. Invalid byte sequences render cleanly as `\xNN` escapes (never garbled `U+FFFD`) and embedded `NUL` (`0x00`) bytes never truncate lines. Your encoding choice is remembered per device in `device-profiles.json`.
- **Smart Packet Framing (`Auto`)**:
  - In **Text** mode, `Auto` splits frames on `\n` with an idle-timeout fallback so prompts without newlines still appear promptly.
  - In **HEX** / **HEX+ASCII** mode, `Auto` groups bursts by a 20 ms idle gap.
  - Click `Auto` to override manually (`Delimiter`, custom `Idle Timeout`, or `Immediate`).
- **ANSI Colors, Timestamps & TX Visibility**: Toggle toolbar icons to render/strip ANSI SGR colors, show millisecond timestamps, or hide your own TX echoes.
- **Search & Filter (`Ctrl+F`)**: Search or filter frames live; press `Ctrl+P` to pause auto-scrolling while inspecting logs (new frames keep buffering, and a **Jump to latest** button brings you back).
- **Zoom**: Hold `Ctrl` + scroll the mouse wheel over the viewport (or adjust the slider in **Settings → Appearance**).

---

## 5. Send Commands

Focus the bottom send bar with `Ctrl+E`:

- **Input Modes**:
  - **`Text`** — plain text encoded using the active encoding.
  - **`HEX`** — space-separated hex bytes such as `01 03 00 00 00 04`.
  - **`MIX`** — text combined with C-style byte escapes:
    - `\r` (`0x0D`), `\n` (`0x0A`), `\t` (`0x09`), `\0` (`0x00`), `\\` (literal backslash), and `\xNN` / `\XNN` (arbitrary hex byte).
    - Example: `AT+RAW=\xAA\x55\x01\r\n`
- **Line Ending (`None` / `\n` / `\r` / `\r\n`)**: Always visible beside the input box in `Text` / `MIX` modes (disabled in pure `HEX` mode so binary frames are never corrupted).
  - New devices default to **`\r`** (matching `cserial.exe` and standard terminals), which works out of the box on Linux / OpenHarmony / Android / U-Boot / RTOS shells and ITU-T V.250 AT modems without triggering duplicate prompts.
  - If your firmware strictly requires `\r\n` (such as **ESP-AT** or `\r\n`-delimited MCU firmware) or `\n`, switch the dropdown once — Ching Serials remembers it per USB device fingerprint. You can also change the global default for new devices in **Settings (`Ctrl+,`) → Interaction → Default line ending**.
  - Recalling Send History (`Up` / `Down`) or loading a Quick Command into the composer preserves the connected device's active line ending.
- **Automatic Checksum Append**: Pick any of the 9 built-in checksums (`CRC-16/MODBUS`, `CRC-16/CCITT`, `CRC-32/ISO-HDLC`, `CRC-8/SMBUS`, `XOR-8`, `SUM-8`, `LRC-8`, `Fletcher-16`, `Adler-32`) — Ching Serials computes and appends the bytes automatically on send.
- **Send Keys & History**: Press `Enter` to send (`Shift+Enter` inserts a newline; customizable in **Settings → Interaction**). Press `Up` / `Down` or click the History icon to browse and search persisted send history. Click the star icon to save the current command into **Quick Commands**.

---

## 6. Record, Export & Multi-Port Tabs

- **Streaming Capture (`Record`)**: For multi-hour soak tests or 921600+ baud captures, click **Record** in the bottom status bar. Frames stream straight to disk (Raw Binary, Timestamped Text, or Timestamped HEX) even while the on-screen viewport stays bounded to your configured history cap (default 10,000 frames).
- **Export (`Export`)**: Save the currently buffered frames as Plain Text, Timestamped Log (`.txt`), `.csv`, or Raw Binary (`.bin`).
- **Multi-Port Tabs**: Press `Ctrl+T` to open additional independent serial tabs in the title bar (`Ctrl+Tab` / `Ctrl+Shift+Tab` to switch, `Ctrl+W` to close). If a COM port is already open in another tab, the port picker marks it with a lease badge so you never hit surprise "access denied" errors.

---

### Continue Reading

- **Index:** [User Guide](README.md)
- **Next:** [2. Workbench & Debugging Tools](workbench-tools.md)
