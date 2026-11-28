# Milestone M2: Session Pipeline, RawFrameStore & Core Soak Tests

- **Status**: `[ ] Not Started`
- **Dependencies**: `M1.2`, `M1.3`, `M1.4` complete
- **Required Reading**:
  - [Spec 04: Session](../specs/04-session.md)
  - [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md)
  - [Test Strategy](../testing/test-strategy.md)

---

## Tasks

### [ ] M2.1 `RawFrameStore` & `TrafficCounterTap`
- **Owned Paths**: `src/ChingSerials.Core/Session/RawFrameStore.cs`, `src/ChingSerials.Core/Session/TrafficCounterTap.cs`, `tests/ChingSerials.Core.Tests/Session/RawFrameStoreTests.cs`
- **Deliverables**:
  - Thread-safe O(1) bounded ring buffer honoring both `MaxFrames` and `MaxTotalBytes`, preserving monotonic `LatestSequenceId` across `Clear()`.
  - `CopySince(afterSequenceId, destination, maxCount)` for zero-race 33 ms UI batching.
  - `TrafficCounterTap : ISessionTap` tracking total RX/TX bytes, frame counts, and rolling 1-second rates.
  - Unit tests including concurrent writer/reader stress test.

### [ ] M2.2 `PortSession` & `ReconnectCoordinator`
- **Owned Paths**: `src/ChingSerials.Core/Session/**`, `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`, `tests/ChingSerials.Core.Tests/Session/PortSessionTests.cs`, `src/ChingSerials.App/App.xaml.cs` (shutdown path only)
- **Deliverables**:
  - Full `PortSession : IPortSession` with two-task RX pipeline (Read Loop -> Bounded `Channel` (DropOldest + `endByteOffset` data-loss `Marker` frame) -> Framer + Timeout -> Copy-on-Write `ISessionTap` fan-out).
  - TX pipeline (`SendAsync`: encode -> line ending -> checksum -> write -> emit TX `DataFrame`).
  - `ReconnectCoordinator`: watches `IPortDiscoveryService.PortsChanged`, matches `DeviceIdentity.Fingerprint` even on a changed COM port, applies 300 ms driver settle delay + 3 retries, cancels cleanly on manual `DisconnectAsync`.
  - DI registration extension `AddChingSerialsCore()`.
  - Full unit test suite via `LoopbackSerialTransport` + fake `IPortDiscoveryService` (including unplug -> replug on new COM port, faulty tap isolation, smart framing switch, channel-overflow data-loss `Marker` frame).
  - Shutdown safety: hook WinUI 3 `AppWindow.Closing` (set `args.Cancel = true`, await `DisconnectAsync` + `await _services.DisposeAsync()`, then close cleanly) rather than calling synchronous `_services.Dispose()` inside `Window.Closed` (which throws `InvalidOperationException` on `IAsyncDisposable`-only services or terminates mid-await).

### [ ] M2.3 Core High-Throughput Soak & `com0com` End-to-End Tests
- **Owned Paths**: `tests/ChingSerials.IntegrationTests/Session/**`
- **Deliverables**:
  - Loopback 921600 baud soak test verifying flat memory ceiling once `RawFrameStore` fills and 0 dropped frames on an attached counting tap.
  - Env-guarded `com0com` end-to-end `PortSession` test verifying real serial TX/RX framing, CRC16 round-trip, and `PortBusy` error reporting.

---

## Verification Commands
```powershell
dotnet test tests/ChingSerials.Core.Tests
dotnet test tests/ChingSerials.IntegrationTests
```

## Handoff Notes
*(To be filled by executing agent upon completion.)*
