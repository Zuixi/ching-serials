# 2. Workbench & Debugging Tools

- **Index:** [User Guide](README.md)
- **Previous:** [1. Getting Started](getting-started.md)
- **Next:** [3. AI Agent Integration (MCP)](ai-mcp-guide.md)
- **Language:** [Chinese (zh-CN)](zh-CN/workbench-tools.md)

Ching Serials packs five lab instruments directly into the workbench: **Live Waveform Plotting**, **Passive Dual-Port Bus Monitor**, **Quick Commands**, **Auto-Reply**, and the **Interactive Sequence Runner**.

---

## 1. Live Waveform Plotting

Toggle the center layout between **Log**, **Split**, and **Plot** from the top toolbar or by pressing **`Alt+W`**. All ScottPlot 5 rendering, zooming, panning, and crosshair lookups run off the UI thread so high-rate telemetry never lags the window.

### Built-In Telemetry Formats (With Firmware Snippets)

Ching Serials supports up to **16 channels** per tab and configurable ring buffers from **1,000 to 100,000 samples per channel** (click the gear icon next to the protocol selector to configure).

#### Format A: `Key = Value` (Recommended Default)

Zero-config parsing that automatically extracts `key=value` or `key:value` pairs separated by spaces, tabs, commas, or semicolons — even mixed inside normal log lines with ANSI colors and SI units (`V`, `C`, `mA`, `%`, `kΩ`, etc.). Hex/binary literals like `0x1F` are ignored automatically.

```c
// C / ESP-IDF / STM32 HAL / Arduino — prints human-readable logs AND plots 3 channels
printf("[PID] temp=%.2fC setpoint=%.1fC pwm=%.1f%%\r\n", temp, setpoint, pwm);
```

```python
# MicroPython / CircuitPython
print(f"temp={temp:.2f} setpoint={setpoint:.1f} pwm={pwm:.1f}")
```

Need to parse a legacy log line that does not use `key=value`? Open the waveform settings gear and enter a **Custom Regex** using **named capture groups** — each named group becomes a plot channel:

```regex
T:(?<temp>-?\d+(?:\.\d+)?)\s+V:(?<vbus>\d+(?:\.\d+)?)
```

#### Format B: `CSV / FireWater`

Compatible with VOFA+ FireWater lines (`1.23,4.56,7.89\n`) and optional prefixed lines (`PID:49.8,50.0,46.9\n`). Use the **CSV Prefix** filter in waveform settings when your firmware mixes regular debug logs with CSV plot rows so only matching lines are plotted.

```c
// With CSV Prefix set to "PLOT" in waveform settings:
printf("PLOT:%.2f,%.2f,%.2f\r\n", accel_x, accel_y, accel_z);
```

#### Format C: Binary `VOFA+ JustFloat`

Best for high-frequency control loops (motor FOC, IMU, ADC sampling) where ASCII formatting is too slow. Each frame consists of **1 to 16 little-endian IEEE-754 `float32`** values followed by the 4-byte tail `[0x00, 0x00, 0x80, 0x7F]`. Ching Serials resynchronizes automatically if bytes are dropped mid-stream.

```c
// C / STM32 / ESP32 — send 3 float channels in 16 bytes
typedef struct __attribute__((packed)) {
    float ch[3];
    uint8_t tail[4];
} JustFloatFrame3;

void send_justfloat(float a, float b, float c) {
    JustFloatFrame3 frame = {
        .ch   = { a, b, c },
        .tail = { 0x00, 0x00, 0x80, 0x7F },
    };
    uart_write_bytes(UART_NUM_0, (const char *)&frame, sizeof(frame));
}
```

### Interacting With the Plot

- **Per-Channel Y-Axis**: Choose **Per-channel Y** (default) so signals with wildly different magnitudes (e.g., `3.3 V` and `12,000 RPM`) remain readable together; click a channel card's axis icon to focus its Y scale on the left axis, or switch to **Shared Y** / **Locked Y**.
- **Rename & Hide Channels**: Click any channel name box in the legend strip to rename it inline, or toggle the eye icon to show/hide it.
- **Inspect, Zoom & Export**: Hover for crosshair readouts, scroll/drag to zoom or pan (auto-scale pauses while manually inspecting; click **Auto-scale Y** to resume), and export raw samples to **CSV** or the chart to **PNG**.

---

## 2. Strictly-Passive Dual-Port Bus Monitor

Use a Bus Monitor tab (`Ctrl+Shift+T`) to eavesdrop on an existing UART link between two devices (for example Host ↔ MCU or PLC ↔ Sensor) using two USB-UART adapters.

![Strictly-passive dual-port Bus Monitor interleaving HOST and MCU traffic](../assets/bus-monitor.png)

### Hardware Wiring (RX-Only Passive Tap)

Connect **only the `RX` and `GND` pins** of your two USB-UART adapters in parallel with the bus. **Leave both adapters' `TX` pins disconnected** so nothing can drive the lines:

```text
  Device A (e.g. HOST)                     Device B (e.g. MCU)
  +------------------+                     +------------------+
  |               TX |----------+--------->| RX               |
  |               RX |<---------+----------| TX               |
  |              GND |----+-----|----------| GND              |
  +------------------+    |     |    |     +------------------+
                          |     |    |
                          |     v    |
                          |   [RX]   |     USB-UART Adapter A (CH-A, e.g. COM3)
                          |  [GND]   |     (TX left unconnected)
                          |          v
                          |        [RX]    USB-UART Adapter B (CH-B, e.g. COM4)
                          +------>[GND]    (TX left unconnected)
```

### Key Capabilities

- **Guaranteed Read-Only**: Software enforces zero TX writes and locks DTR, RTS, and flow control off. Even if AI/MCP is enabled, Bus Monitor tabs remain strictly read-only.
- **Custom Aliases & Quick Swap**: Edit `CH-A` / `CH-B` directly (or pick presets like `HOST` / `MCU`, `TX` / `RX`), and click the swap button if you wired A and B backwards.
- **Arrival-Order Merge & Filtering**: Frames from both ports appear in one chronological stream with distinct channel tags. Filter to `All`, `A`, or `B` in one click.
- **Waveform & Export**: Switch to `Split` or `Plot` to chart either channel (or both), stream-record to disk (Timestamped Text/HEX), or export `.txt` / `.csv` with your custom channel aliases preserved.

---

## 3. Docked Debugging Panels

Open the right-hand tool shelf from the top-right drawer button (each tab keeps its own independent state):

### Quick Commands (Lightning Icon)

- Save frequently used `Text`, `HEX`, or `MIX` snippets with per-command line endings and checksums.
- Organize commands into **Groups**, filter by text or format (`All / TXT / HEX / MIX`), and assign keyboard slots **`Ctrl+1` through `Ctrl+9`** for instant triggering.
- **Migrating from SSCOM?** Open **Groups & Import/Export → Import** and select your existing SSCOM `.ini` file — Ching Serials imports your saved command list directly into a new group.

### Periodic Send (Timer Icon)

- Repeatedly transmit a command at a fixed millisecond interval, optionally capped by a maximum send count.
- Useful for polling Modbus registers or keep-alive heartbeats; automatically stops if the port disconnects.

### Line Signals (Pin Icon)

- Manually toggle **DTR** and **RTS** live on an open port, send a **Break** pulse, and inspect incoming modem status LEDs (**CTS**, **DSR**, **CD**, **RI**).

### Auto-Reply (Chat Icon)

Automatically send a response whenever an incoming RX frame matches a rule — ideal for simulating a peer device during firmware development.

- **Safe by Default**: The master switch **always starts OFF** on every app launch and automatically disarms if the port disconnects or an interactive sequence starts.
- **5 Match Modes**: `Contains`, `Equals`, `StartsWith`, `Regex`, and `HexPrefix` (e.g., reply to raw Modbus/binary request headers).
- **Built-In Loop Protection**:
  - **500 ms echo suppression** prevents a half-duplex echo or loopback from triggering infinite ping-pong loops.
  - **Per-rule cooldown** (default `1000 ms`) and optional **Max fires** cap.
  - **Global rate limit** (50 replies/second ceiling).
- **Zero-Hardware Dry Run**: Test your rules against sample payloads directly in the panel before connecting real hardware.

### Interactive `Send + Expect` Sequence Runner (Play Icon)

![Interactive Send + Expect Sequence Runner showing per-step PASS badges](../assets/sequence-runner.png)

Automate repeatable bring-up checks, AT-command provisioning, or factory tests:

1. Create a sequence (or click **More actions → Import from Quick Commands group** to turn existing snippets into a sequence immediately).
2. For each step, define the outbound payload plus an optional **Expect RX** assertion (`Contains`, `Equals`, `StartsWith`, `Regex`, or `HexPrefix`) with a timeout in milliseconds.
3. Choose an **On Failure** policy per step: `Stop`, `RetryThenStop` (with configurable retries and retry delay), or `Continue`.
4. Click **Run** (or **Step** to execute one step at a time, or configure **Loop** count including continuous looping).
5. Ching Serials arms the RX matcher **before** transmitting each step so fast hardware replies are never missed, and updates every card with live `PASS (ms)` / `WAIT` / `TIMEOUT` status pills.
6. While a sequence is running, manual TX, Auto-Reply, and inbound network forwarding writes are automatically locked out to keep the wire clean.

---

### Continue Reading

- **Previous:** [1. Getting Started](getting-started.md)
- **Index:** [User Guide](README.md)
- **Next:** [3. AI Agent Integration (MCP)](ai-mcp-guide.md)
