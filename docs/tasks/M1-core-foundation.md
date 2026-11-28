# Milestone M1: Core Foundation Blocks (`Discovery`, `Transport`, `Processing`)

- **Status**: `[x] Completed`
- **Dependencies**: `M0` complete
- **Parallelism**: Execute `M1.1` first; then **`M1.2`, `M1.3`, and `M1.4` can run completely in parallel across 3 agents**.

---

## Tasks

### [x] M1.1 Shared Contracts & Primitives
- **Dependencies**: `M0`
- **Required Reading**: [Spec 00: Shared Contracts](../specs/00-shared-contracts.md), [Coding Standards](../standards/coding-and-mvvm.md)
- **Owned Paths**: `src/ChingSerials.Core/*.cs` (root contract files only), `tests/ChingSerials.Core.Tests/ContractsTests.cs`
- **Deliverables**:
  - Implement all types in `Spec 00`: `FrameDirection`, `DataFrame`, `SerialParity`, `SerialStopBits`, `SerialFlowControl`, `SerialConfig`, `PinSignals`, `SerialErrorKind`, `SessionState`, `PayloadFormat`, `ReceiveViewMode`, `TextEncodingKind`, `LineEndingKind`, `FramingMode`, `FramingOptions`, `SendRequest`, `TrafficSnapshot`.
  - Unit tests verifying record equality and defaults (`InitialDtr == false`, `InitialRts == false`).

### [x] M1.2 Discovery Block (`CfgMgr32` / `SetupAPI`) — *Parallel Lane A*
- **Dependencies**: `M1.1`
- **Required Reading**: [Spec 01: Discovery](../specs/01-discovery.md), [ADR-0003](../adr/0003-cfgmgr32-over-wmi.md), [Serial Quirks](../standards/serial-quirks.md)
- **Owned Paths**: `src/ChingSerials.Core/Discovery/**`, `tests/ChingSerials.Core.Tests/Discovery/**`
- **Deliverables**:
  - Pure `DeviceIdentityParser` handling USB VID/PID/Serial, Windows `&` generated instance IDs, placeholder serials (`"0001"`), composite `MI_xx`, Bluetooth/com0com, natural COM sorting, and friendly name cleanup.
  - Win32 P/Invoke wrapper (`Discovery/Native/`) using `CfgMgr32` (`CM_Get_Device_Interface_ListW`, `CM_Locate_DevNodeW`, `CM_Get_DevNode_PropertyW`, `CM_Get_Parent`, `CM_Register_Notification`, `SafeHandle` wrappers).
  - `Win32PortDiscoveryService : IPortDiscoveryService` with 150 ms debounced hot-plug diffing.
  - Full unit test suite in `DeviceIdentityParserTests.cs`.

### [x] M1.3 Transport Block (`SerialPortStream` + Loopback) — *Parallel Lane B*
- **Dependencies**: `M1.1`
- **Required Reading**: [Spec 02: Transport](../specs/02-transport.md), [ADR-0002](../adr/0002-serialportstream-over-system-io-ports.md), [Serial Quirks](../standards/serial-quirks.md)
- **Owned Paths**: `src/ChingSerials.Core/Transport/**`, `tests/ChingSerials.Core.Tests/Transport/**`, `tests/ChingSerials.IntegrationTests/Transport/**`
- **Deliverables**:
  - `ISerialTransport`, `ISerialTransportFactory`, `SerialTransportException`, `SerialErrorClassifier`.
  - `SerialPortStreamTransport` with serialized async writes, explicit DTR/RTS (never implicit), immediate handle cleanup on unplug/read errors.
  - `LoopbackSerialTransport` (pure in-memory pipe supporting programmatic RX injection, high-speed flood, and simulated `DeviceRemoved`).
  - Unit tests (`SerialErrorClassifierTests`, `LoopbackSerialTransportTests`) + env-guarded `com0com` integration tests.

### [x] M1.4 Processing Block (Framing, Codecs, Checksums, ANSI SGR) — *Parallel Lane C*
- **Dependencies**: `M1.1`
- **Required Reading**: [Spec 03: Processing](../specs/03-processing.md), [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md)
- **Owned Paths**: `src/ChingSerials.Core/Processing/**`, `tests/ChingSerials.Core.Tests/Processing/**`
- **Deliverables**:
  - `IPacketFramer`, `DelimiterPacketFramer`, `IdleTimeoutPacketFramer`, `ImmediatePacketFramer`, `PacketFramerFactory` (implementing Smart Default `Auto` resolution).
  - `HexCodec` (forgiving parser + `FormatHex` + `FormatHexAscii`), `LineEndingHelper`, `EncodingRegistry` (UTF-8, GBK via `CodePagesEncodingProvider`, ASCII).
  - `IChecksumProvider`, `ChecksumRegistry`, `Crc16ModbusChecksum`, `Crc16CcittChecksum`, `Sum8Checksum`.
  - `AnsiSgrParser` (`Parse` + `Strip`, zero regex backtracking).
  - Comprehensive unit tests covering all edge cases and standard CRC vectors in `Spec 03`.

---

## Verification Commands
```powershell
dotnet test tests/ChingSerials.Core.Tests
dotnet build ChingSerials.sln -c Release -p:Platform=x64
```

## Handoff Notes
- **M1.1**: Added `DataFrame.cs`, `SerialContracts.cs`, `PipelineContracts.cs`, and `tests/ChingSerials.Core.Tests/ContractsTests.cs`.
- **M1.2**: Added `Discovery/DiscoveryContracts.cs`, `DeviceIdentityParser.cs`, `NativeMethods.txt` (CsWin32), `Discovery/Native/CfgMgr32PortEnumerator.cs`, `Win32PortDiscoveryService.cs`, and `DeviceIdentityParserTests.cs`. CsWin32 auto-generates `CM_Unregister_NotificationSafeHandle` and `SafeRegistryHandle` for leak-free unmanaged cleanup.
- **M1.3**: Added `Transport/TransportContracts.cs`, `SerialErrorClassifier.cs`, `SerialPortStreamTransport.cs`, `LoopbackSerialTransport.cs`, unit tests, and `com0com` integration tests. Note: `RJCP.SerialPortStream` v3.x does not expose a static `GetPortNames()`, so `SerialPortStreamTransport` checks port existence via `CfgMgr32PortEnumerator`.
- **M1.4**: Added `Processing/` framers, `HexCodec`, `LineEndingHelper`, `EncodingRegistry` (two-pass decoder count reset for exact escaped-byte tracking + NUL escaping), `GarbledDataDetector`, `ChecksumProviders` (`none`, `crc16-modbus`, `crc16-ccitt`, `xor8`, `sum8`), `AnsiSgrParser`, and full unit tests. Added a PascalCase `const` rule in `.editorconfig` aligned with `coding-and-mvvm.md`. Verified via `pwsh scripts/verify.ps1 -Fast` (exit code `0`).
