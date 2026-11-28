# ADR-0003: Use Win32 `CfgMgr32` / `SetupAPI` Instead of WMI for Discovery & Hot-Plug

- **Status**: Accepted
- **Date**: 2026-11-28

## Context
Serial port assistants need friendly device names, USB `VID`/`PID`, serial numbers, driver descriptions, and instant plug/unplug detection. The common .NET shortcut—querying WMI (`Win32_PnPEntity`) via `System.Management`—takes 200–1000 ms per query, allocates heavily, and fails completely on stripped Windows images or industrial PCs where the WMI repository is disabled or corrupted.

## Decision
Implement `ChingSerials.Core.Discovery` using direct Win32 **`CfgMgr32` / `SetupAPI`** P/Invoke:
- Enumerate `GUID_DEVINTERFACE_COMPORT` via `CM_Get_Device_Interface_List` / `SetupDiGetClassDevs`.
- Read `DEVPKEY_Device_FriendlyName`, `DEVPKEY_Device_InstanceId`, `DEVPKEY_Device_HardwareIds`, `DEVPKEY_Device_LocationInfo`, `DEVPKEY_Device_DriverDesc`, and parent USB device properties directly.
- Subscribe to hot-plug arrival/removal via **`CM_Register_Notification`** (`CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE`) with ~150 ms debouncing.
- Ban `System.Management` in `ChingSerials.Core` via an architecture guard test.

## Consequences
- **Positive**: `< 5 ms` enumeration latency, zero WMI service dependency, works without a WinUI `HWND` (so `Core` stays 100% UI-free!), and exposes USB topology paths needed to distinguish identical CH340/FT2232H adapters.
- **Negative / Trade-offs**: Requires careful P/Invoke struct marshaling and handle cleanup in `Discovery/Native/`, fully unit-tested on pure parsing helpers (`DeviceIdentityParser`).
