# Spec 01: Discovery Block (`ChingSerials.Core.Discovery`)

- **Owned Directory**: `src/ChingSerials.Core/Discovery/`
- **Related ADR**: [ADR-0003](../adr/0003-cfgmgr32-over-wmi.md), [Serial Quirks](../standards/serial-quirks.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - Fast COM port enumeration via Win32 `CfgMgr32` / `SetupAPI` (`GUID_DEVINTERFACE_COMPORT`).
  - Extracting rich metadata: port name (`COMn`), friendly name, driver description, manufacturer, USB `VID`/`PID`, USB serial number, USB interface (`MI_xx`), and USB port topology path.
  - Computing a stable `DeviceIdentity` fingerprint for per-device profile matching and COM-number-agnostic auto-reconnect.
  - Real-time hot-plug monitoring via `CM_Register_Notification` with debounced arrival/removal events.
- **Does NOT own**: Opening/closing serial ports, managing auto-reconnect state (owned by `Session`), or WMI queries (explicitly forbidden).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Discovery;

public enum DeviceIdentityConfidence : byte
{
    SerialNumber = 3, // VID + PID + unique USB Serial (+ MI_xx if composite)
    TopologyPath = 2, // VID + PID + USB Hub/Port path (+ MI_xx) — e.g. CH340 without serial
    InstanceId = 1,   // Non-USB PnP DeviceInstanceId (Bluetooth, PCIe, com0com)
    PortNameOnly = 0  // Legacy/fallback COM port with minimal metadata
}

public sealed record DeviceIdentity(
    string Fingerprint,
    DeviceIdentityConfidence Confidence,
    string? VendorId,
    string? ProductId,
    string? SerialNumber,
    string? UsbInterface,
    string? LocationPath);

public sealed record PortDescriptor(
    string PortName,            // Normalized uppercase, e.g. "COM5", "COM12"
    string FriendlyName,        // e.g. "USB-SERIAL CH340 (COM5)"
    string DisplayName,         // Cleaned label without redundant "(COM5)" suffix
    string? Description,
    string? Manufacturer,
    string? DriverName,
    string? DeviceInstanceId,
    bool IsUsb,
    DeviceIdentity Identity);

public sealed class PortsChangedEventArgs : EventArgs
{
    public required IReadOnlyList<PortDescriptor> CurrentPorts { get; init; }
    public required IReadOnlyList<PortDescriptor> Added { get; init; }
    public required IReadOnlyList<PortDescriptor> Removed { get; init; }
}

public interface IPortDiscoveryService : IDisposable
{
    IReadOnlyList<PortDescriptor> GetPorts();
    event EventHandler<PortsChangedEventArgs>? PortsChanged;
    void StartWatching();
    void StopWatching();
}

// DeviceIdentityParser helpers:
// - CleanDisplayName(friendlyName, portName, description) strips the redundant "(COMn)" suffix.
// - DisambiguateDisplayNames(ports) returns presentation labels for a port list; entries whose
//   DisplayName is shared with another port (e.g. multiple Bluetooth serial adapters) get the
//   COM name appended so the UI can tell them apart.

```

---

## 3. Core Flows

### Enumeration Flow (`GetPorts()`)
> **Implementation Standard (Reuse First)**: Generate `CfgMgr32` / `SetupAPI` P/Invoke signatures using **`Microsoft.Windows.CsWin32`** (`NativeMethods.txt`) rather than hand-writing Win32 struct layouts and marshaling code.

1. Call `CM_Get_Device_Interface_List_SizeW` / `CM_Get_Device_Interface_ListW` for `GUID_DEVINTERFACE_COMPORT` (`{86E0D1E0-8089-11D0-9CE4-08003E301F73}`, flag `CM_GET_DEVICE_INTERFACE_LIST_PRESENT`).
2. For each device interface path, resolve `DEVPKEY_Device_InstanceId` -> `CM_Locate_DevNodeW`.
3. Query `DEVPKEY_Device_FriendlyName`, `DEVPKEY_Device_DeviceDesc`, `DEVPKEY_Device_Manufacturer`, `DEVPKEY_Device_LocationPaths`, `DEVPKEY_Device_HardwareIds`, and registry key `PortName` under the device's `CM_Open_DevNode_Key` (`DEVICEDRV` / `Device Parameters`).
4. Parse USB attributes (`VID_xxxx`, `PID_xxxx`, `MI_xx`, serial number from parent/instance ID) using pure helper `DeviceIdentityParser` (unit-testable without Win32!).
5. Sort results naturally by numeric COM index (`COM2` before `COM10`), then lexicographically for non-standard virtual port names (`CNCA0`).

### Hot-Plug Notification Flow
1. `StartWatching()` registers a `CM_NOTIFY_FILTER` (`CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE`, `GUID_DEVINTERFACE_COMPORT`) via `CM_Register_Notification`.
2. Callback receives `CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL` or `CM_NOTIFY_ACTION_DEVICEREMOVECOMPLETE`.
3. Callback **never runs enumeration synchronously inside the Win32 callback thread**; it schedules a **150 ms debounced** refresh on a worker task.
4. Worker diffs new snapshot vs previous snapshot by `PortName` + `Identity.Fingerprint`, updates cached snapshot, and raises `PortsChanged` only when an actual diff occurred.

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **CH340 / generic dongle with NO USB serial number** | Instance ID contains `&` in the third segment (Windows-generated instance prefix like `6&1a2b3c4&0&0000`). Detect `&` -> treat serial as absent -> build `TopologyPath` fingerprint using `VID + PID + LocationPath`. |
| **Generic placeholder serials (`"0001"`, `"0000"`, `"12345678"`)** | Treat as non-unique; fall back to `TopologyPath` so two CP2102 boards don't collide. |
| **Composite USB device (FT2232H, ESP32-S3 JTAG+UART)** | Instance ID includes `MI_00` / `MI_01`; include `MI_xx` in `Fingerprint` and `UsbInterface` so each interface gets its own profile. |
| **USB parent holds the real serial number (CDC composite)** | When child instance ID is `USB\VID_303A&PID_1001&MI_00\7&...`, walk one level up via `CM_Get_Parent` to read parent `USB\VID_303A&PID_1001\<REAL_SERIAL>`. |
| **COM port disappears mid-enumeration** | `CM_Locate_DevNodeW` returns `CR_NO_SUCH_DEVNODE`; skip entry gracefully without throwing. |
| **Rapid USB bounce (plug/unplug 3 times in 100 ms)** | 150 ms debounce coalesces bursts into one clean diff event. |
| **Bluetooth SPP / com0com / PCIe COM ports** | `IsUsb = false`; build `InstanceId` fingerprint (or `PortNameOnly` fallback). |
| **Duplicate `StartWatching()` or `Dispose()`** | Idempotent; `Dispose()` unregisters `HCMNOTIFICATION` cleanly before disposing debounce timer. |

---

## 5. Threading & Performance Budget

- **Enumeration latency**: `< 15 ms` (target `< 5 ms` on typical 1–10 COM ports).
- **Thread safety**: `GetPorts()` is safe to call from any thread. `PortsChanged` fires on a background thread pool thread (UI marshals via `IUiDispatcher`).
- **Unmanaged safety**: Wrap `HCMNOTIFICATION` and `HKEY` in `SafeHandle` subclasses; zero leaked handles across repeated start/stop cycles.

---

## 6. Acceptance Criteria & Unit Tests

- `DeviceIdentityParserTests`:
  - Parses standard USB device (`USB\VID_10C4&PID_EA60\A1B2C3D4`) -> `SerialNumber` confidence.
  - Detects Windows-generated `&` instance IDs -> downgrades to `TopologyPath` confidence.
  - Detects placeholder serial `"0001"` -> downgrades to `TopologyPath`.
  - Parses composite `MI_00` / `MI_01` with parent serial -> distinct fingerprints.
  - Parses Bluetooth (`BTHENUM\...`) and `com0com` (`COM0COM\...`) -> `InstanceId` confidence.
  - Strips redundant `(COM5)` from `FriendlyName` into clean `DisplayName`.
  - `DisambiguateDisplayNames` appends `(COMn)` only for duplicate display names (Bluetooth / virtual ports).
  - Natural sorting places `COM2` before `COM10`.
- `DiscoveryIntegrationTests` (manual/local): `GetPorts()` returns active ports in `< 15 ms` with zero WMI calls.
