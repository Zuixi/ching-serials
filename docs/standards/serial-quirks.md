# Serial Driver & Hardware Quirks Knowledge Base

> Living engineering reference of real-world Windows serial driver oddities. Consult before debugging I/O, hot-plug, or enumeration issues.

---

## 1. DTR / RTS Implicit Reset Hazard (ESP32, Arduino, STM32 Bootloaders)

- **Behavior**: Many USB-UART bridge boards wire `DTR` and `RTS` to the MCU's `RESET` and `BOOT0`/`IO0` pins. Toggling either line implicitly on `Open()` resets the board or traps it in bootloader mode.
- **Rule**: Never silently set `DtrEnable = true` or `RtsEnable = true` during `OpenAsync` unless the user's explicit `SerialConfig` requests it. Default both `Dtr` and `Rts` to `false` for fresh configs, and expose explicit toggle controls in the `ConnectionBar` flyout and `LineSignals` panel.

---

## 2. Common USB-UART Bridge Quirks

| Chip / Driver | Known Quirks | Ching Serials Mitigation |
|---|---|---|
| **WCH CH340 / CH341** | Usually has **NO unique USB serial number** (`iSerialNumber` empty or identical across chips). The **Nov 2024 Microsoft/WCH driver update** caused immediate disconnect-on-open in some tools tied to DTR handling (`SerialPortStream #152`); older drivers can throw `IOException`/`UnauthorizedAccessException` or stall on unplug. | Fallback `DeviceIdentity` uses `VID + PID + USB Hub/Port Topology Path` when serial number is absent. Never assume `DeviceIdentity.SerialNumber` is non-null. Keep DTR explicit (never implicitly toggled), verify CH340 open/DTR/throughput early on real hardware, and map read errors to `DeviceRemoved`. |
| **Silicon Labs CP210x** | Supports high non-standard baud rates (e.g., `74880` for ESP8266 boot ROM, `921600`, `1500000`). Sometimes reports generic `"0001"` as USB serial number across multiple dongles. **`BytesToWrite` reports inflated/jumping values.** | Treat known generic placeholder serials (`"0001"`, `"0000"`, `"12345678"`) as non-unique and include topology path in fingerprint disambiguation. **Never use `BytesToWrite` for TX progress or flush detection.** |
| **FTDI FT232R / FT2232H** | Multi-channel chips expose 2–4 COM ports sharing the **exact same VID, PID, and USB serial number**, differing only by USB interface (`MI_00`, `MI_01`). Default latency timer is 16 ms. Win10 driver `2.12.16.0` has a known RTS/CTS quirk (still sends `<= 1024 B` when CTS is de-asserted). | Include USB interface index (`MI_xx`) in `DeviceIdentity` so Port A and Port B of an FT2232H get distinct profiles. Document hardware flow-control driver caveats rather than assuming instant zero-byte CTS halt. |
| **Prolific PL2303 (RA/GC)** | `BytesToWrite` frequently reports `0` even when data is queued. Flush hangs unless `WriteTotalTimeoutConstant = 0` (fixed in `SerialPortStream >= 3.0.2`, `#154`). | Target `SerialPortStream >= 3.0.5`. Never rely on `BytesToWrite` for progress or completion. |
| **USB CDC ACM (`usbser.sys`)** (STM32, RP2040, ESP32-S3/C3 native USB) | `usbser.sys` often **requires `DTR = true`** before firmware transmits data (e.g., Arduino Leonardo, RP2040 TinyUSB, ESP32-S3 USB-Serial/JTAG). Unplugging while open can leave a zombie handle if the app holds the port open. Embedded STM32 CDC firmware can also drop exact 64-byte full-speed USB packets if ZLP isn't sent on MCU side. | Do NOT auto-force DTR globally; instead provide an inline hint in `LineSignals` / empty-RX tip if a CDC device has `DTR=false`, and immediately close/dispose the `SerialPortStream` handle upon `CM_NOTIFY_ACTION_DEVICEREMOVECOMPLETE` or read error so Windows can reclaim the port name when replugged. |
| **Bluetooth SPP Virtual COM** | Appears in `GUID_DEVINTERFACE_COMPORT` without USB `VID`/`PID`; opening an unpaired/offline BT COM port can block for 5–15 seconds before timing out. | Handle missing USB VID/PID gracefully (use Bluetooth device instance ID). Always run `OpenAsync` on a background task with cancellation/timeout awareness so the UI never freezes. |
| **com0com Virtual Ports** | Uses `CNCA0`/`CNCB0` or `COM10+` names; no USB parent device. **Cannot emulate parity errors.** | Support non-USB `DeviceIdentity` keyed by device instance ID or port name. Do not write `com0com` integration tests expecting parity-error detection. |

---

## 3. Windows COM Port Numbering (`COM10+`)

- At the Win32 `CreateFile` layer, ports `COM10` and above require the `\\.\COM10` device namespace prefix.
- `SerialPortStream` handles this internally when given `"COM10"`. **Do NOT manually prepend `\\.\`** in `Core` or display `\\.\COM10` in the UI. Normalize stored port names to uppercase `"COMn"`.

---

## 4. Unplug Mid-Read & Re-Plug Race Condition

- When a USB-UART adapter is unplugged while `ReadAsync` is pending:
  1. `SerialPortStream` may return `0` bytes, throw `IOException`, `ObjectDisposedException`, or `UnauthorizedAccessException`, depending on the driver.
  2. Immediately close and dispose the underlying `SerialPortStream` instance! Holding a dead handle causes Windows to assign a **different COM number** (or return `AccessDenied`) when the device is plugged back in.
  3. On re-arrival (`CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL`), wait a brief settle delay (~250–400 ms) before attempting `OpenAsync`, because `usbser.sys` / `CH341SER` may report interface arrival milliseconds before the driver finishes initializing `CreateFile`.

---

## 5. Strict Shutdown Order & `SerialPortStream` Rules

- **Strict Close/Teardown Order** (prevents kernel USB-serial driver hangs/BSODs observed in legacy tools like SSCOM on hot-unplug):
  1. Cancel and **await** the background `ReadAsync` loop until it exits cleanly.
  2. Close and dispose the `SerialPortStream` handle.
  3. Flush and close any active `FileRecorderTap` stream.
  4. Unregister `CM_Register_Notification` hot-plug handles last (on app shutdown).
- **Use byte-oriented `Stream` APIs only** (`ReadAsync(Memory<byte>)` / `WriteAsync(ReadOnlyMemory<byte>)`) — never character-oriented `ReadLine`/`ReadChar` APIs (slow and corrupts binary/multi-byte encodings).
- **Never use `BytesToWrite`** for progress bars or flush checks (unreliable across CP210x and PL2303).
- **Minimum `SerialPortStream` version**: `>= 3.0.5` (includes PL2303 flush fix `#154`).
- Configure adequate driver RX/TX buffer sizes (`ReadBufferSize = 65536`, `WriteBufferSize = 16384`) so bursts at `921600`–`3000000` baud do not overflow kernel buffers during GC pauses.
- Consult the upstream [SerialPortStream README](https://github.com/jcurl/RJCP.DLL.SerialPortStream) before altering `ReadTimeout`, `DiscardInBuffer`, or flow-control flags.
