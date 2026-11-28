# Milestone M2: Session Pipeline, RawFrameStore & Core Soak Tests

- **Status**: `[x] Completed`
- **Dependencies**: `M1.2`, `M1.3`, `M1.4` complete
- **Required Reading**:
  - [Spec 04: Session](../specs/04-session.md)
  - [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md)
  - [Test Strategy](../testing/test-strategy.md)

---

## Tasks

### [x] M2.1 `RawFrameStore` & `TrafficCounterTap`
- **Owned Paths**: `src/ChingSerials.Core/Session/RawFrameStore.cs`, `src/ChingSerials.Core/Session/TrafficCounterTap.cs`, `tests/ChingSerials.Core.Tests/Session/RawFrameStoreTests.cs`
- **Deliverables**:
  - Thread-safe O(1) bounded ring buffer honoring both `MaxFrames` and `MaxTotalBytes`, preserving monotonic `LatestSequenceId` across `Clear()`.
  - `CopySince(afterSequenceId, destination, maxCount)` for zero-race 33 ms UI batching.
  - `TrafficCounterTap : ISessionTap` tracking total RX/TX bytes, frame counts, and rolling 1-second rates.
  - Unit tests including concurrent writer/reader stress test.

### [x] M2.2 `PortSession` & `ReconnectCoordinator`
- **Owned Paths**: `src/ChingSerials.Core/Session/**`, `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`, `tests/ChingSerials.Core.Tests/Session/PortSessionTests.cs`, `src/ChingSerials.App/App.xaml.cs` (shutdown path only)
- **Deliverables**:
  - Full `PortSession : IPortSession` with two-task RX pipeline (Read Loop -> Bounded `Channel` (DropOldest + `endByteOffset` data-loss `Marker` frame) -> Framer + Timeout -> Copy-on-Write `ISessionTap` fan-out).
  - TX pipeline (`SendAsync`: encode -> line ending -> checksum -> write -> emit TX `DataFrame`).
  - `ReconnectCoordinator`: watches `IPortDiscoveryService.PortsChanged`, matches `DeviceIdentity.Fingerprint` even on a changed COM port, applies 300 ms driver settle delay + 3 retries, cancels cleanly on manual `DisconnectAsync`.
  - DI registration extension `AddChingSerialsCore()`.
  - Full unit test suite via `LoopbackSerialTransport` + fake `IPortDiscoveryService` (including unplug -> replug on new COM port, faulty tap isolation, smart framing switch, channel-overflow data-loss `Marker` frame).
  - Shutdown safety: hook WinUI 3 `AppWindow.Closing` (set `args.Cancel = true`, await `DisconnectAsync` + `await _services.DisposeAsync()`, then close cleanly) rather than calling synchronous `_services.Dispose()` inside `Window.Closed` (which throws `InvalidOperationException` on `IAsyncDisposable`-only services or terminates mid-await).

### [x] M2.3 Core High-Throughput Soak & `com0com` End-to-End Tests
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
- **M2.1**: Added `Session/SessionContracts.cs`, `Session/RawFrameStore.cs` (O(1) circular buffer with binary-search `CopySince` and monotonic `LatestSequenceId` across `Clear()`), `Session/TrafficCounterTap.cs` (10 x 100 ms rolling buckets), and `Session/RawFrameStoreTests.cs`.
- **M2.2**: Added `Session/PortSession.cs`, `Session/ReconnectCoordinator.cs`, wired `CoreServiceCollectionExtensions.AddChingSerialsCore()` (`IPortSession` registered as `Transient`), hooked WinUI 3 `AppWindow.Closing` in `App.xaml.cs` with `args.Cancel = true` + `await _services.DisposeAsync()`, and added `Session/PortSessionTests.cs`.
- **M2.3**: Added `tests/ChingSerials.IntegrationTests/Session/PortSessionSoakTests.cs` (921600-baud-plus loopback soak test + env-guarded `com0com` tests).
- **Peer Audit & Deep Best-Practice Hardening**: Fixed unplug-vs-disconnect deadlock (`_lifecycleLock.WaitAsync(readLoopCt)`), write-path `DeviceRemoved` propagation so `ReadAsync` never mistakes remove-triggered close for normal shutdown, instant cancellation of slow `ConnectAsync`/`OpenAsync` on `DisconnectAsync`/`DisposeAsync` (with `State=Disconnected` on dispose), committed `SequenceId` + `RawFrameStore.Append` (with monotonic guard) + `TrafficCounter` (using `TimeProvider.GetTimestamp()` baseline) atomically before serialized trampoline tap delivery, canceled `pipelineCts` before awaiting `pipelineTask` while draining buffered chunks in `finally`, deferred `SerialPortStream` disposal until canceled `Open()` completes (`OpenWithDeferredCleanupAsync`), guarded `Win32PortDiscoveryService` callback GC lifetime & mid-unplug registry reads, eliminated hot-path extra heap allocations in `HexCodec.FormatHex` and `EncodingRegistry.DecodeWithHexEscape`, fixed ANSI colon-subparameter parsing, and added shutdown/reconnect `Trace.TraceError` diagnostics with deterministic regression tests. Full milestone gate `pwsh scripts/verify.ps1 -Full` passed (exit code `0`).
- **Known Test Gap (Carried to M3)**: `SerialPortStreamTransport`'s `ObjectDisposedException`-to-`SerialTransportException` translation catch branches in `WriteAsync` / `SendBreakAsync` (triggered only by real underlying stream handle disposal races, not `LoopbackSerialTransport`) do not yet have a dedicated test hitting them directly; tracked in `M3-workbench-mvp.md` for targeted `com0com` / stream-race coverage.
