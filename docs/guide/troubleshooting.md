# 5. FAQ & Troubleshooting

- **Index:** [User Guide](README.md)
- **Previous:** [4. CLI (`cserial`) & Network Forwarding](cli-and-forwarding.md)
- **Language:** [Chinese (zh-CN)](zh-CN/troubleshooting.md)

Quick answers to the most common hardware, terminal, MCP, and Windows issues.

---

## Serial Connection & Hardware

### "Port is busy / Access denied" when opening a COM port

Windows grants exclusive access to one process at a time per COM port.

- **Check other tabs first**: Ching Serials shows a lease badge in the port dropdown if another tab already owns the port — click it to jump to that tab.
- **Check other tools**: Close Arduino IDE Serial Monitor, PuTTY, Tera Term, `cserial.exe`, or an active flasher (`esptool`, `STM32CubeProgrammer`).
- **Using `cserial.exe` alongside a flasher**: Pass `--wait` (e.g., `cserial connect COM5 --wait`) so the CLI waits automatically until the flasher releases the port instead of exiting with code `4`.

### Connected successfully, but zero bytes appear in the viewport

1. **Native USB CDC boards (ESP32-S3 USB-Serial/JTAG, RP2040, STM32 VCP, Arduino Leonardo/Micro)**: Many USB CDC firmwares discard outgoing `printf` output until the host asserts **DTR**. Ching Serials intentionally keeps DTR OFF by default to avoid unwanted resets.
   - **GUI fix**: Open the config pill (`115200 · 8N1`) and enable **Initial DTR**, or toggle **DTR** live in the **Line Signals** tool panel.
   - **CLI fix**: Pass `--dtr` (`cserial connect COM5 --dtr`) or press `Ctrl+^` then `d` while connected.
2. **Wiring check**: Ensure `TX` connects to `RX` (crossover) and both boards share a common `GND`.
3. **Wrong COM port**: Dual-interface debug probes (J-Link, FT2232, ESP-Prog) expose two COM ports — check the friendly name / serial number in the port dropdown and try the sibling port.

### Received text looks garbled or full of `\xNN` escapes

- **Baud rate mismatch (most common)**: Check `115200` vs `9600` vs `921600` vs `74880` (ESP8266 ROM boot). Ching Serials also detects high invalid-byte ratios and hints at baud mismatch.
- **Wrong text encoding**: Chinese or legacy embedded firmware often outputs **GBK / GB18030** instead of **UTF-8**. Switch the encoding dropdown in the receive toolbar — existing buffered frames re-decode losslessly without reconnecting, outgoing `Text` / `MIX` payloads follow the same encoding, and the choice is remembered per USB device in `device-profiles.json`.
- **Binary protocol in Text mode**: Switch the receive toolbar to **`HEX`** or **`HEX+ASCII`**.

### Shell prints duplicate `#` / `$` prompts after sending a command, or ESP-AT / MCU ignores my command

Serial devices disagree on command line endings:

- **Duplicate prompts (`#` printed twice after `ls`)**: Linux, OpenHarmony, Android, U-Boot, and many RTOS serial shells treat **`\r\n`** as **two Enters** (`\r` runs the command, leftover `\n` submits an empty line at the next prompt). Switch the send bar's line-ending dropdown to **`\r`** (default for new devices) or **`\n`**. When Ching Serials detects a duplicated shell prompt after a `\r\n` send, it also surfaces an inline hint bar with a one-click **Switch to `\r`** button.
- **No response from ESP-AT or bare-metal MCU firmware**: Some firmwares (notably **ESP-AT** and MCU loops checking `'\n'` or `"\r\n"`) ignore a bare `\r`. Switch the send bar's line-ending dropdown to **`\r\n`** (or **`\n`**) — the selection is remembered automatically for that USB device. If most of your boards need `\r\n`, change the global default in **Settings (`Ctrl+,`) → Interaction → Default line ending**.

### My ESP32 / Arduino resets whenever I connect

- Open the `115200 · 8N1` config pill and confirm **Initial DTR** and **Initial RTS** are both **OFF**.
- If you previously enabled DTR/RTS for this device, disable them and reconnect so the updated preference is saved to `device-profiles.json`.
- Note: Some USB-UART bridge drivers pulse lines briefly at the OS driver level on first enumeration; once enumerated, keeping Initial DTR/RTS off prevents software-triggered resets on subsequent opens.

### My board comes back as a different COM number after reset or flashing

- Enable **Auto-reconnect** in the config pill (or let `cserial` use its default `--reconnect` mode).
- Ching Serials tracks returning USB devices by their hardware identity (**VID / PID / USB serial number**), so it reconnects automatically even if `COM5` re-enumerates as `COM6`.

---

## Waveform & Bus Monitor

### Waveform pane stays empty even though log lines are arriving

1. **Check the selected parser**:
   - Lines like `temp=42.5 pwm=60` require **`Key = Value`**.
   - Lines like `1.23,4.56,7.89` require **`CSV / FireWater`**.
   - Binary float frames ending in `00 00 80 7F` require **`JustFloat`**.
2. **Check line endings**: Text parsers (`Key = Value` and `CSV / FireWater`) emit a sample row when a newline (`\n`) arrives. Make sure your firmware terminates telemetry lines with `\n` or `\r\n`.
3. **Check optional filters**: Click the gear icon next to the waveform protocol selector and clear any **CSV Prefix** or **Custom Regex** that no longer matches your data. In a **Bus Monitor** tab, also verify the source channel filter (`All / A / B`).
4. **Check time window**: If data stopped arriving more than 10 seconds ago, switch the time window dropdown (`10 s` → `30 s` / `All`) or click **Auto-scale Y**.

---

## Command-Line (`cserial.exe`)

### `cserial` enters stream mode in Git Bash / mintty

Git Bash's `mintty` terminal connects to native Windows console programs through pipes rather than a Win32 console handle, so `cserial` treats stdin as non-interactive. Use **Windows Terminal**, `conhost` (`cmd.exe` / PowerShell), **VS Code's integrated terminal**, or prefix with `winpty cserial connect COM5`.

### Non-ASCII text piped from Windows PowerShell 5.1 looks corrupted

Windows PowerShell 5.1 defaults pipe encoding to the legacy system code page instead of UTF-8. Set UTF-8 first (or use PowerShell 7+):

```powershell
[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
"hello`r`n" | cserial connect COM5
```

### How do I exit `cserial` if `Ctrl+C` goes to the device?

Press **`Ctrl+]`** (that is `Ctrl` + right square bracket `]`). It exits unconditionally outside bracketed paste. You can also press `Ctrl+^` then `x`, or customize the exit key with `--escape ctrl+x`.

---

## AI Agent (MCP)

### My AI client says MCP is disabled or tools are denied

1. Open **Settings (`Ctrl+,`) → AI & MCP** and confirm **Enable AI / MCP access** is **ON**.
2. Check that the required capability checkbox (**Read**, **Send & run sequences**, **Port & line control**, or **Capture**) is checked.
3. If **Access scope** is **`Per tab`**, click the **`MCP`** button in the target tab's toolbar so its dot turns green.
4. Check the bottom status bar — if **Emergency Pause** is active, resume it.
5. Remember that **Bus Monitor** tabs are strictly read-only: write, pin, and break calls are always rejected on them.

### "Bearer token could not be decrypted" after copying a Portable folder

The Streamable HTTP Bearer token in `mcp.json` is encrypted with Windows **DPAPI** bound to your Windows user account on that machine. If you move a Portable folder to another PC or user account, open **Settings → AI & MCP** and click **Regenerate** to issue a fresh token, then update your HTTP client snippet.

---

## Windows, Security & Crash Diagnostics

### Windows Defender SmartScreen warning on first launch

Open-source releases are currently unsigned. Verify the downloaded archive against `SHA256SUMS.txt` published alongside the GitHub Release, then choose **More info → Run anyway**:

```powershell
Get-FileHash .\ChingSerials-*-win-x64-portable.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

### Where are my settings and crash logs stored?

Open **Settings (`Ctrl+,`) → Storage & Data** and click **Open data folder**, or browse directly to:

- **Standard install**: `%LOCALAPPDATA%\ChingSerials\`
- **Portable mode** (`portable.txt` present): `<AppFolder>\data\`
- **Crash logs** (if an unexpected error ever occurs):
  - Primary: `<DataDirectory>\logs\crash.log`
  - Fallback (if the data folder is unwritable): `%TEMP%\ChingSerials-crash.log`

When opening a [GitHub Issue](https://github.com/Zuixi/ching-serials/issues), include your Ching Serials version (shown at the bottom-left of Settings), Windows version, USB-UART chip/driver (e.g., CP2102, CH340, FT232, ESP32-S3 CDC), and any relevant excerpt from `crash.log`.

---

### Continue Reading

- **Previous:** [4. CLI (`cserial`) & Network Forwarding](cli-and-forwarding.md)
- **Index:** [User Guide](README.md)
