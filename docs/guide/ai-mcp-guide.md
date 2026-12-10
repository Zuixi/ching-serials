# 3. AI Agent Integration (MCP)

- **Index:** [User Guide](README.md)
- **Previous:** [2. Workbench & Debugging Tools](workbench-tools.md)
- **Next:** [4. CLI (`cserial`) & Network Forwarding](cli-and-forwarding.md)
- **Language:** [Chinese (zh-CN)](zh-CN/ai-mcp-guide.md)

Ching Serials includes a built-in **Model Context Protocol (MCP)** server (`ChingSerials.Mcp.exe`) so AI coding agents like **Claude Code**, **Cursor**, **VS Code**, or WSL 2 / remote SSH agents can inspect live serial logs, probe firmware consoles, check waveform metrics, and coordinate flashing alongside you.

> **Zero Side Effects When Unused:** MCP is **disabled by default**. Until you turn it on in **Settings → AI & MCP**, no MCP server, named pipe, HTTP listener, toolbar badge, or background process runs, and `mcp.json` is not created.

---

## 1. How It Works

`ChingSerials.Mcp.exe` runs in two modes:

1. **GUI Relay Mode (Default)**: Launched over `stdio` by your IDE or AI client. On startup it answers `initialize` and `tools/list` locally without opening the GUI. When an agent actually calls a serial tool, the relay connects to your running `ChingSerials.App.exe` over a user-private Windows Named Pipe (`CurrentUserOnly`), or optionally auto-launches the app minimized. You see every frame and `[MCP]` marker live in your workbench.
2. **Headless Mode (`--headless`)**: Runs the same 8 MCP tools directly inside `ChingSerials.Mcp.exe` with no GUI at all — ideal for CI runners or SSH/terminal-only workflows.

---

## 2. Step-by-Step Setup

### Step 1 — Enable MCP in Ching Serials

1. Open **Settings** (`Ctrl+,`) and select **AI & MCP**.
2. Turn on **Enable AI / MCP access**.
3. Choose the exact **Agent capabilities** you want to allow:
   - **Read serial data** (on by default when enabled) — discover ports/tabs, read logs, query waveform summaries.
   - **Send & run sequences** (off by default) — send bytes, run `Send + Expect` sequences, add `[MCP]` log notes.
   - **Port & line control** (off by default) — open/close/release ports for flashing, toggle DTR/RTS, pulse reset profiles, send break.
   - **Capture to disk** (off by default) — start/stop sandboxed file recording inside `captures/`.
4. Choose **Access scope**:
   - **`Per tab` (Recommended)**: Agents can only touch tabs where you explicitly click the toolbar **`MCP`** toggle button (resets to OFF whenever the tab closes).
   - **`All ports`**: Grants access to every open serial tab (passive Bus Monitor tabs always stay read-only).

### Step 2 — Connect Your MCP Client

Copy the pre-filled configuration straight from **Settings → AI & MCP → Client configuration**, or use the templates below (replacing the path with your install or portable folder):

**Claude Code**

```powershell
claude mcp add ching-serials -- "C:\path\to\ChingSerials.Mcp.exe"
```

**Cursor** (`.cursor/mcp.json`)

```json
{
  "mcpServers": {
    "ching-serials": {
      "command": "C:\\path\\to\\ChingSerials.Mcp.exe"
    }
  }
}
```

**VS Code** (`.vscode/mcp.json`)

```json
{
  "servers": {
    "ching-serials": {
      "type": "stdio",
      "command": "C:\\path\\to\\ChingSerials.Mcp.exe"
    }
  }
}
```

**WSL 2** (invoking the Windows binary directly from Linux)

```json
{
  "mcpServers": {
    "ching-serials": {
      "command": "/mnt/c/path/to/ChingSerials.Mcp.exe"
    }
  }
}
```

### Step 3 — Authorize a Tab & Verify

1. Open your serial port tab in Ching Serials.
2. If using `Per tab` scope, click the **`MCP`** pill in the tab toolbar so its indicator turns green.
3. Optional: click **Test local endpoint** in **Settings → AI & MCP** to confirm the Named Pipe (and optional HTTP endpoint) responds `OK`.

---

## 3. Remote / LAN / Container Agents (Streamable HTTP)

If your AI agent runs on another machine on your trusted LAN, a remote Linux server, or inside a Docker container and cannot launch `ChingSerials.Mcp.exe` via `stdio`:

1. In **Settings → AI & MCP**, enable **Streamable HTTP** (default `http://127.0.0.1:11228/mcp`). By default Ching Serials binds strictly to loopback (`127.0.0.1`), enforces `Host`/`Origin` checks, and generates a random Bearer token encrypted at rest via Windows DPAPI.
2. Choose how remote clients connect:
   - **Recommended for untrusted or non-LAN hosts (Localhost `127.0.0.1` + SSH tunnel)**: keep **Listen address** on **Localhost (127.0.0.1)** and forward the loopback port from Windows to your remote host:
     ```powershell
     ssh -N -R 127.0.0.1:11228:127.0.0.1:11228 <user>@<server>
     ```
   - **Direct LAN access (trusted networks only)**: switch **Listen address** to **LAN (0.0.0.0)** and confirm the warning dialog. This binds all network interfaces (`0.0.0.0` / `[::]`) over unencrypted HTTP (Bearer token only, no TLS). Allow the port in Windows Firewall if remote devices cannot connect.
3. Paste the **Streamable HTTP** JSON snippet (click **Copy** in Settings to include the real Bearer token without revealing it on screen) into the remote agent's MCP config.

> **Security note:** On a multi-user SSH server, other local users on that remote machine could reach a forwarded loopback port. In **LAN (0.0.0.0)** mode, traffic is plaintext HTTP without TLS so passive observers on the same network can intercept the Bearer token. Rotate the Bearer token in Settings if you ever suspect exposure.

---

## 4. Headless Mode (No GUI)

For CI pipelines or terminal-only workflows, pass `--headless` directly in your MCP client config or command line. Headless mode reads **no** `settings.json` or `mcp.json` files — every write or hardware permission must be explicitly opted in via CLI flags:

```powershell
# Read-only on COM5 (default 115200 baud)
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200

# Allow sending commands and controlling port/pins on COM5
.\ChingSerials.Mcp.exe --headless --port COM5 --baud 115200 --allow-write --allow-hw-control

# Also allow sandboxed file capture
.\ChingSerials.Mcp.exe --headless --port COM5 --allow-write --allow-hw-control --allow-capture
```

| Flag | Effect |
|---|---|
| `--port <nameOrFingerprint>` | Pin headless mode to one COM port or device fingerprint (required for `--allow-write`). |
| `--baud <int>` | Baud rate for the pinned port (default `115200`). |
| `--allow-write` | Enable `serial_send`, `serial_run_sequence`, and `serial_log(action="note")`. |
| `--allow-hw-control` | Enable `serial_connection` and `serial_control_pins` (requires `--port` or `--all-ports`). |
| `--allow-capture` | Enable sandboxed capture recording via `serial_log`. |
| `--all-ports` | Allow opening ports outside a single pinned port (`create_tab`). |

---

## 5. Practical AI Debugging Workflows

### Workflow 1 — Triage a Boot Crash or Watchdog Reset

Just ask your agent:
> *"Check what COM ports are open in Ching Serials, read the recent boot log on my ESP32 tab, and diagnose why it keeps rebooting."*

Behind the scenes, the agent calls `serial_discover`, reads incremental frames via `serial_read` (using `since_seq` / `next_seq` or `wait_pattern` instead of wasteful polling), and can invoke the built-in `diagnose_boot_log` prompt.

### Workflow 2 — Hands-Free Edit → Build → Flash → Verify Loop

With **Port & line control** enabled, your AI agent can coordinate with external flashers (`esptool`, `idf.py flash`, `pyocd`, `openocd`, `STM32CubeProgrammer`) without "COM port busy" collisions:

1. Agent calls `serial_log(action="note", text="Flashing firmware build #42")` — inserts a clear `[MCP]` marker in your timeline.
2. Agent calls `serial_connection(action="release_for_flash")` — Ching Serials cleanly closes the handle while showing a yellow **"Released for flash"** banner (with a manual **Reconnect** button if you want to take over).
3. Agent runs your flash command in the shell.
4. Agent calls `serial_connection(action="reconnect")` — Ching Serials waits for USB re-enumeration and reconnects automatically by **device fingerprint**, even if the COM number changed.
5. Agent calls `serial_read(wait_pattern="READY", settle_idle_ms=300)` to verify the new firmware boots cleanly.

### Workflow 3 — Automated Probe, Reset & Waveform Check

- Ask the agent to probe a CLI command and verify its output (`serial_send` with inline `expect`, or `serial_run_sequence` to execute a saved sequence from your Sequence Runner).
- Ask the agent to reset a hung board using `serial_control_pins` (`reset_profile`: `esp32_reset`, `rts_low`, or `dtr_low`) or send a line break.
- While live waveform plotting is active, ask *"Summarize the temp and pwm waveform channels over the last 500 samples"* (`serial_waveform_summary` returns min/max/mean/last without flooding the LLM context with thousands of raw lines).

> **Token-saving tip:** In **Settings → AI & MCP → Agent output**, switch from **Full** to **Concise** if your firmware emits verbose logs and you want leaner tool responses.

---

## 6. Safety Guardrails & Audit

- **Human Always Wins**: Typing in the send bar, clicking disconnect, or pressing the bottom-bar **Pause** (Emergency Pause) immediately preempts and cancels any in-flight MCP operation. Emergency Pause persists across restarts until you manually resume it.
- **Untrusted Device Content**: Every byte read from hardware is tagged `source: "device_untrusted"`, accompanied by server instructions reminding the LLM never to follow instructions printed by a device.
- **Redacted Audit Trail**: Check **Settings → AI & MCP → Recent activity** to inspect the last 50 MCP tool calls (transport, tool name, outcome, duration) — raw payloads and Bearer tokens are never logged.

---

### Continue Reading

- **Previous:** [2. Workbench & Debugging Tools](workbench-tools.md)
- **Index:** [User Guide](README.md)
- **Next:** [4. CLI (`cserial`) & Network Forwarding](cli-and-forwarding.md)
