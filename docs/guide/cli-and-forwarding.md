# 4. Command-Line Companion (`cserial`) & Network Forwarding

- **Index:** [User Guide](README.md)
- **Previous:** [3. AI Agent Integration (MCP)](ai-mcp-guide.md)
- **Next:** [5. FAQ & Troubleshooting](troubleshooting.md)
- **Language:** [Chinese (zh-CN)](zh-CN/cli-and-forwarding.md)

This guide covers two power-user workflows: talking to embedded shells straight from a Windows terminal with **`cserial.exe`**, and bridging Windows COM ports to **Linux, WSL 2, CI runners, or Python scripts** via **Serial-to-Network Forwarding**.

---

## Part 1 — Command-Line Companion (`cserial.exe`)

`cserial.exe` sits right beside `ChingSerials.App.exe`. It is a standalone console tool built on `ChingSerials.Core`: it never launches the GUI or MCP server and never writes or modifies `settings.json` or `device-profiles.json`.

### Adding `cserial` to `PATH`

- **Installer**: Check **"Add cserial to PATH"** during setup (or for silent installs run `/SILENT /TASKS="addtopath"`, upgrades `/MERGETASKS="addtopath"`). Uninstalling cleanly removes only that entry.
- **Portable ZIP**: Run `.\cserial.exe` by path, or add the extracted folder to your User `Path` environment variable.

### Discovering Ports (`cserial ls`)

```powershell
cserial ls            # Formatted table with COM port, friendly name, VID:PID, serial
cserial ls --json     # JSON array for scripts and tooling
cserial ls --watch    # Live stream of +PORT / -PORT hot-plug events until Ctrl+C
```

### Connecting to a Target (`cserial connect`)

`cserial` supports flexible target selection and automatically reuses your saved baud/data/parity/stop/flow/encoding profile from `device-profiles.json` (read-only) unless you override options or pass `--no-profile`:

```powershell
cserial connect COM5 -b 115200     # Exact COM port (also accepts \\.\COM12)
cserial connect                    # Auto-connect when exactly one port is present
cserial connect last               # Reconnect to the last device used in the GUI
cserial connect 303a:1001          # Match a unique USB device by VID:PID
cserial connect "CP210"            # Match by friendly name / description substring
cserial connect COM5 --wait        # Wait until the port appears or becomes free
```

> **Important DTR/RTS safety rule:** `cserial` **never** inherits DTR/RTS assertions from saved profiles. Both start LOW to prevent accidental board resets. For USB CDC boards that stay silent until DTR is raised, pass `--dtr` (or toggle DTR live with `Ctrl+^ d`).

### Interactive Terminal Keys

In a Windows console (Windows Terminal, `conhost`, VS Code integrated terminal), `cserial` runs in true transparent passthrough mode:

- **`Ctrl+C`, `Tab`, arrow keys, `Esc`, function keys** all go straight to the device — `Ctrl+C` interrupts the remote embedded shell, **not** `cserial`.
- **`Ctrl+]`** exits unconditionally (configurable via `--escape <key>`).
- **`Ctrl+^`** opens a 2-second command chord window (disable with `--command-key none`):

| Chord | Action |
|---|---|
| `Ctrl+^` then `b` | Send a 250 ms line break |
| `Ctrl+^` then `d` | Toggle DTR |
| `Ctrl+^` then `r` | Toggle RTS (ignored under hardware flow control) |
| `Ctrl+^` then `c` | Trigger reconnect |
| `Ctrl+^` then `s` | Print live connection & pin status |
| `Ctrl+^` then `x` | Exit |
| `Ctrl+^` then `?` | Print key help |
| `Ctrl+^` then `Ctrl+^` | Send a literal `0x1E` byte to the device |

### Common Interactive Options

```powershell
# Adjust enter/backspace mapping or turn on local echo for raw MCU prompts
cserial connect COM5 --enter crlf --backspace bs --echo

# Record an interactive session to disk simultaneously (text | hex | raw)
cserial connect COM5 --log session.log --log-format text

# Inspect raw binary bytes as a 16-byte diagnostic hex dump
cserial connect COM5 --hex

# Full-screen TUIs (vi, htop, menuconfig) over serial: allow raw VT escapes
cserial connect COM5 --vt raw

# Exit immediately with code 5 on unplug instead of waiting to reconnect
cserial connect COM5 --no-reconnect
```

By default, stdout uses **`--vt safe`** on consoles and pipes (allowing SGR colors, cursor movement, and line editing while blocking dangerous sequences like OSC 52 clipboard writes, alternate screen, terminal reset, and DA/XTWINOPS) and switches automatically to **`--vt raw`** when redirected to a file.

### Non-Interactive Stream Mode & Scripting

When `stdin` is a pipe or file, `cserial` switches to backpressure-safe stream mode:

```powershell
# Send commands from a file, print RX to stdout, exit after 1 s of RX idle
type cmds.txt | cserial connect COM5 --idle-exit 1000

# Capture exactly 5 seconds of raw binary traffic to a file
cserial connect COM5 --duration 5000 > capture.bin

# Windows PowerShell 5.1 only: enable UTF-8 before piping non-ASCII text
# (PowerShell 7+ already defaults to UTF-8)
[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
"version`r`n" | cserial connect COM5
```

> **Git Bash / mintty note:** mintty provides pipes instead of a native Windows console handle, so `cserial` automatically runs in stream mode there. Use **Windows Terminal**, `conhost`, VS Code's integrated terminal, or `winpty cserial ...` when you need interactive mode.

### Exit Codes

| Code | Meaning |
|---|---|
| `0` | Normal exit (exit key, stream completed, `--duration` elapsed, `ls`, `--help`/`--version`) |
| `1` | Unexpected failure |
| `2` | Invalid arguments or conflicting flags |
| `3` | Target not found, ambiguous, empty, or `--wait-timeout` expired |
| `4` | Port busy / access denied |
| `5` | Device removed, reconnect timeout expired, or unsent stdin bytes remained |
| `6` | Invalid serial configuration (e.g., out-of-range baud rate) |
| `130` | Interrupted (`Ctrl+Break`, console closed, or stream-mode `Ctrl+C`) |

---

## Part 2 — Serial-to-Network Forwarding

Open the **Network Forwarding** panel in the desktop app's right-hand tool shelf to expose an open Windows serial session over TCP or UDP while keeping full visibility in the Ching Serials log and waveform view.

![Serial-to-Network Forwarding panel with live TCP bridge and waveform](../assets/network-forwarding.png)

### Choosing a Forwarding Mode

| Mode | Direction Options | Typical Use Case |
|---|---|---|
| **TCP Server** | `RX →` (read-only, default) or `⇄` (bidirectional) | Expose a Windows COM port so WSL 2, Linux (`socat`), SSH tunnels, or Python scripts (`pyserial`) can dial in (up to 32 concurrent clients; default max 8). |
| **TCP Client** | `RX →` or `⇄` | Push serial traffic outbound to an external collector or test server with automatic reconnect backoff (`250 ms`–`10 s`). |
| **UDP** | `RX →` or `⇄` | Low-overhead datagram streaming to a unicast target and/or passive reply-to peers. |

Up to **8 rules** can run per serial tab. Active rules display a live `⇄ N` badge in the bottom status bar.

### Recipe 1 — Mount a Windows COM Port as `/tmp/vcom0` in WSL 2 or Linux

1. Connect your serial port in Ching Serials.
2. Open **Network Forwarding → Add Rule**:
   - Mode: **TCP Server**, Direction: **Bidirectional (`⇄`)** (or **Serial → Network** for read-only), Bind Host: `127.0.0.1`, Listen Port: `41234` (or `0` to pick an ephemeral port).
3. Click **Start**, then click the **Copy Linux command** icon on the rule card.
4. Run the copied `socat` command inside WSL 2 (mirrored networking) or on a tunneled Linux machine:
   ```bash
   socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:41234
   ```
5. Point any Linux serial tool (`minicom`, `screen`, `picocom`, `pyserial`, or custom C code) at `/tmp/vcom0`.

> **WSL 2 NAT-mode tip:** If your WSL 2 uses default NAT networking instead of mirrored mode and `127.0.0.1` does not reach Windows, either use **SSH reverse forwarding** below or bind the Windows WSL vEthernet adapter IP (Ching Serials will ask for explicit confirmation whenever binding a non-loopback address).

### Recipe 2 — Bridge to a Remote Linux Build Server Over SSH

1. Start a loopback **TCP Server** rule on Windows (`127.0.0.1:41234`).
2. Click **Copy Linux command → SSH Reverse** and run on Windows:
   ```powershell
   ssh -R 41234:127.0.0.1:41234 user@linux-host
   ```
3. On the remote Linux host, run `socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:41234` or connect directly with `pyserial`.

### Recipe 3 — Quick Python Script (`pyserial`)

```python
import serial

with serial.serial_for_url("socket://127.0.0.1:41234", timeout=2) as ser:
    ser.write(b"AT+GMR\r\n")
    print(ser.read(128).decode("utf-8", errors="replace"))
```

### Flash & Sequence Safety

- **Survives Unplug & Flashing**: Network clients stay connected while the physical USB device resets or reflashes (`F5` release or MCP `release_for_flash`). Inbound writes are safely suppressed while the serial port is offline and resume automatically once reconnected.
- **Sequence Lockout**: Whenever an interactive or MCP `Send + Expect` sequence is running on the tab, inbound network writes are temporarily suppressed so remote clients cannot corrupt the sequence exchange.
- **LAN Confirmation Guard**: Binding `0.0.0.0`, `::`, or a LAN interface requires explicit user confirmation so you never accidentally expose raw hardware ports to an untrusted network.

---

### Continue Reading

- **Previous:** [3. AI Agent Integration (MCP)](ai-mcp-guide.md)
- **Index:** [User Guide](README.md)
- **Next:** [5. FAQ & Troubleshooting](troubleshooting.md)
