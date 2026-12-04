# Milestone M12: Serial-to-Network Forwarding (v2.1 P1)

- **Status**: `[x] Completed`
- **Dependencies**:
  - `M12.1` (Forwarding Core) requires only the shipped v2.0 Core seams (`IPortSession.SendRawAsync`, `ISessionTap`); it has **no** `ISessionWorkspace`/App dependency (those belong to `M12.2`) and is **100% file-isolated** so it can run **in parallel with the `M11` (MCP / AI assistant) lane** with zero overlapping files.
  - `M12.2` (App Integration) requires **`M12.1` complete** and MUST run **after `M11`'s App integration commits**, because both touch `CoreServiceCollectionExtensions.cs`, `App.xaml.cs`, `Shell/SessionWorkspace*.cs`, and `Strings/**`.
- **Required Reading**:
  - [Spec 12: Serial-to-Network Forwarding](../specs/12-network-forwarding.md)
  - [Spec 00: Shared Contracts (Invariant #5 `O(1)` `OnFrame`)](../specs/00-shared-contracts.md)
  - [Spec 04: Session (`SendRawAsync`, `ISessionTap`)](../specs/04-session.md)
  - [Spec 05: Automation (safety-first OFF-by-default model)](../specs/05-automation.md)
  - [Spec 06: Storage (`IStoragePaths`, `IAtomicJsonStore`)](../specs/06-storage.md)
  - [Spec 07: Workbench Shell (`IToolPanel`, `IsManualTxBlocked`, shared stores)](../specs/07-ui-workbench.md)
  - [Spec 11: Sequence Runner (rigor/format reference)](../specs/11-sequence-runner.md)
  - [Localization Standards](../standards/localization.md)

---

## Scope

Expose a physical serial port attached to Windows to Linux servers, WSL2, CI runners, and local `socat`/Python scripts over TCP or UDP, while Ching Serials keeps full `ReceiveViewport`, `WaveformViewport`, counters, and `FileRecorderTap` visibility. Forwarding is added as a **pure consumer/producer over existing seams** (`ISessionTap` + `IPortSession.SendRawAsync`); `PortSession`'s RX/TX pipeline and `SerialPortStreamTransport` are not modified.

---

## Tasks

### [x] M12.1 Core `ChingSerials.Core.Forwarding` (Engine, Endpoint Actors, Store, Interop Builder)

- **Owned Paths**:
  - `src/ChingSerials.Core/Forwarding/**`
  - `tests/ChingSerials.Core.Tests/Forwarding/**`
  *(100% isolated file prefix. Exposes `ForwardingServiceCollectionExtensions.AddForwardingCore()`, which is wired into `CoreServiceCollectionExtensions.cs` only in `M12.2`. Does not touch `Session/**`, `Transport/**`, `Storage/**`, `App/**`, or `docs/**`.)*
- **Deliverables**:
  - **Contracts** (`ForwardContracts.cs` + `ForwardRuleValidator.cs`): `ForwardMode`, `ForwardDirection`, `ForwardRuleState`, `ForwardingLimits`, `ForwardRule`, `ForwardRuleSnapshot`, `ForwardValidationResult`, `ForwardEngineStatus` (including `TotalIngressDropped`), `IPortForwarderEngine`, `IForwardRuleStore`, and the pure `ForwardRuleValidator` (including `MirrorLocalTx` rejection when `Direction == Bidirectional` and the three valid UDP combinations).
  - **Attach lifecycle** (`IPortForwarderEngine`): `Attach(IPortSession)` / `AttachReadOnly(IPortSession)` / `Detach()` symmetric with `IAutoReplyEngine`; attach is idempotent for the same session and detaches a prior session first (unsubscribes `StateChanged`, detaches the tap). `StartRuleAsync(ForwardRule)` / `StartAllAsync(IReadOnlyList<ForwardRule>)` take no session and throw `InvalidOperationException` when not attached. `Detach()` does not stop endpoints.
  - **`PortForwarderEngine`** (`ISessionTap`, `IAsyncDisposable`):
    - Single bounded ingress `Channel<ForwardPacket>` (`Capacity = 512`, `DropOldest`, `SingleReader = true`) created with the `Channel.CreateBounded(options, itemDropped)` overload; `itemDropped` increments `TotalIngressDropped` (`TryWrite` always returns `true` under `DropOldest`). `OnFrame` is `O(1)`, never blocks, never throws, never copies the immutable `DataFrame.Payload`, skips `Marker` frames, and skips `Tx` frames unless a running rule mirrors local TX.
    - One fan-out pump task that only calls `EnqueueOutbound` (`TryWrite`); it filters per endpoint (`packet.Direction == Tx && !endpoint.MirrorLocalTx` is skipped) and each egress channel's own `itemDropped` increments that endpoint's `DroppedOutbound`.
    - One shared inbound write gate (`SemaphoreSlim(1, 1)`) with lifetime/read-only/direction/state checks; network reads are capped at 4096 bytes and copied exactly `n` bytes into an owned buffer for `SendRawAsync`.
    - `_lifecycleLock` (`SemaphoreSlim(1, 1)`) serializes `Attach`/`Detach`/`Start*`/`Stop*`/`DisposeAsync`; `_disposed` is checked inside the lock before binding so a start can never insert a socket after disposal. Status throttling uses an on-demand `TimeProvider.CreateTimer` (infinite when idle) disposed with `await DisposeAsync`.
    - `Detach()` unsubscribes `IPortSession.StateChanged` and detaches the tap without stopping endpoints (hot-plug survival). `DisposeAsync()` detaches first, stops all endpoints, and awaits every live loop/teardown task with the bounded `TeardownGraceMs`.
  - **`IForwardEndpoint`** (internal, with `bool MirrorLocalTx { get; }`) plus three actors:
    - `TcpServerForwardEndpoint`: exact-family listener, ephemeral-port support, accept loop with `MaxClients` (default 8, hard 32) + immediate dispose/`ClientsRejected++` for excess sockets. Per-client state is a bounded `Dictionary<long, TcpClientConnection>` (at most 32) plus a self-reaping `HashSet<Task>` of in-flight teardown tasks; `TcpClientConnection.DisposeConnectionAsync()` is one memoized task that removes itself from the dictionary, cancels the client CTS first, completes the writer, closes the socket, awaits both loops from outside them, disposes the CTS last, and removes itself from the task set in `finally`. No completed task is ever retained.
    - `TcpClientForwardEndpoint`: re-resolving dialer, deterministic exponential backoff (`250 -> 10_000 ms` via injected `TimeProvider`), single 128-slot egress channel, reset after a successful dial.
    - `UdpForwardEndpoint`: one socket always bound to `BindHost:ListenPort` (loopback default, never implicit `IPAddress.Any`), passive reply-to peers and/or unicast target, one reusable 4096-byte receive buffer, `MaxUdpPeers = 64` LRU/TTL registry (`UdpPeerRegistry`), datagram splitting above `MaxOutboundDatagramBytes`; disables `SIO_UDP_CONNRESET` on Windows and tolerates `ConnectionReset` (10054) in receive and transient send failures; catches `MessageSize` (10040) and adds `ReceiveBufferBytes` to `SuppressedInbound`.
    - Mandatory TCP options on every accepted/dialed socket: `NoDelay = true`, keep-alive `15 s` / `3 s` / `3` retries.
  - **`ForwardRuleStore`**: atomic-JSON persistence of rule configuration only (`forward-rules.json`), merge/replace import, export, `.corrupt` backup fallback, `Changed` event. It never serializes `ForwardRuleState`, counters, peers, or runtime ports.
    - *Staging note*: because `IStoragePaths.ForwardRulesFilePath` is introduced in `M12.2`, this task derives the path from the existing `IStoragePaths.DataDirectory` + `ForwardingLimits.RuleFileName`; `M12.2` promotes it to the first-class property.
  - **`LinuxInteropCommandBuilder`**: pure `socat` / `ssh -R` / `pyserial` generation from `(ForwardRule, boundPort, sshTarget?, advertisedHost)` with shell-safety validation; `sshTarget` defaults to `user@linux-host`; IPv6 literals are bracketed (`[::1]:port`) and `socat` uses `tcp6:` for IPv6.
  - **`ForwardingServiceCollectionExtensions.AddForwardingCore()`**: registers `IPortForwarderEngine` (Transient, per-tab) and `IForwardRuleStore` (Singleton). Not called from `CoreServiceCollectionExtensions.cs` in this task.
  - **Tests** (`Core.Tests/Forwarding/`, hardware-free): `ForwardRuleValidatorTests`, `PortForwarderEngineTests` (attach/detach semantics, per-endpoint TX mirror filter, ingress `itemDropped`, lifecycle race with `DisposeAsync`), `TcpServerForwardEndpointTests`, `TcpClientForwardEndpointTests`, `UdpForwardEndpointTests` (10054/10040, loopback binding), `ForwardRuleStoreTests`, `LinuxInteropCommandBuilderTests` (optional sshTarget, IPv6), `ForwardingLeakTests` (**500 rapid connect/disconnect churn cycles** leave active clients == 0 and teardown tasks == 0; 100 start/stop cycles; port rebind; zero unobserved task exceptions; no status callback after dispose). Uses loopback ephemeral ports, a fake `IPortSession`, and `FakeTimeProvider`.

### [x] M12.2 `NetworkForwardPanel`, Workspace Wiring, StatusStrip & Storage Path

- **Owned Paths**:
  - `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`
  - `src/ChingSerials.Core/Storage/StorageContracts.cs` (`IStoragePaths.ForwardRulesFilePath`)
  - `src/ChingSerials.Core/Storage/StoragePaths.cs`
  - `docs/specs/06-storage.md`
  - `docs/specs/07-ui-workbench.md`
  - `src/ChingSerials.App/Panels/NetworkForward/**`
  - `src/ChingSerials.App/Shell/ISessionWorkspace.cs`
  - `src/ChingSerials.App/Shell/SessionWorkspace.cs`
  - `src/ChingSerials.App/Shell/SessionWorkspace.Forwarding.cs` *(new partial)*
  - `src/ChingSerials.App/Blocks/StatusStrip/**`
  - `src/ChingSerials.App/App.xaml.cs`
  - `src/ChingSerials.App/Strings/**`
  - `scripts/verify.ps1` (extend the `Milestone` `ValidateSet` with `M12`)
- **Deliverables**:
  - Add `IStoragePaths.ForwardRulesFilePath` (`forward-rules.json`) to `StorageContracts.cs` + `StoragePaths.cs`, update [Spec 06](../specs/06-storage.md), and switch `ForwardRuleStore` to the new property in the same commit.
  - Call `services.AddForwardingCore()` from `AddChingSerialsCore()`; register `services.AddScoped<IToolPanel, NetworkForwardPanel>()` in `App.xaml.cs` so the panel appears **only** in `SerialSession` tabs (`ToolShelf`); Spec 10's omission of `ToolShelf` in `BusMonitorTab` is preserved.
  - Extend `ISessionWorkspace` with `IPortForwarderEngine Forwarder { get; }` plus `StartForwardingAsync(ForwardRule)`, `StartAllForwardingAsync(IReadOnlyList<ForwardRule>)`, and `StopForwardingAsync(string? ruleId = null)`, and record the addition in [Spec 07](../specs/07-ui-workbench.md) §2.2 (M12.2 row).
  - `SessionWorkspace.Forwarding.cs`: `SessionWorkspace` owns the tab's **single** `IPortForwarderEngine` and attaches it exactly once in the `SessionWorkspace` constructor with `Session.AttachTap(Forwarder); Forwarder.Attach(Session);` (same pattern as `AutoReply`). Bind `Forwarder.IsInboundWriteBlocked = IsManualTxBlocked` on every `ManualTxBlockedChanged` (initial sync included), dispose the engine before the session in `DisposeAsync`, and add `Forwarder.IsRunning` to `HasActiveWorkForCloseConfirmation`.
  - `NetworkForwardViewModel` MUST consume the engine through `ISessionWorkspace.Forwarder` only. It MUST NOT inject `IPortForwarderEngine` from DI (that would construct a second Transient engine with independent sockets, counters, and event handlers). The panel/view-model subscribes to `Forwarder.StatusChanged`, `IForwardRuleStore.Changed`, and `ISessionWorkspace.ManualTxBlockedChanged`, and unsubscribes in `Dispose()`.
  - `NetworkForwardPanel` (`IToolPanel`, `Id = "network-forward"`, `Order = 60`) + `NetworkForwardView` + `NetworkForwardViewModel` (split into partials to stay under 700 lines) + `ForwardRuleEditDialog`: rule cards with mode/direction/state/counter/LAN-exposure badges, Start/Stop, Copy `socat`/`ssh -R`/`pyserial` flyout, live validation, empty state, and a `Start all` / `Stop all` master toggle. Everything starts **OFF** on launch and on new tabs; nothing about running state is persisted.
  - `StatusStrip` forwarding indicator (`⇄ N`) that posts `OpenToolPanelMessage("network-forward")`.
  - Full `en-US` / `zh-CN` parity for every new key (`Panel_NetworkForward`, `Forward_State_*`, `Forward_Mode_*`, `Forward_Error_*`, `Forward_Interop_*`, `Forward_LanExposureWarning`) with `LocalizationGuardTests` / `LocalizationParityTests` passing.
  - Verification gate: `pwsh scripts/verify.ps1 -Fast` and `pwsh scripts/verify.ps1 -Full` exit `0`; extend the `verify.ps1` milestone filter with `M12`.

---

## Verification Commands

```powershell
pwsh scripts/verify.ps1 -Docs
pwsh scripts/verify.ps1 -Fast
pwsh scripts/verify.ps1 -Full
pwsh scripts/verify.ps1 -Milestone M12   # available after M12.2 extends the ValidateSet
```

## Manual Smoke Matrix (M12.2)

1. `socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:<port>` on WSL2 reads live RX for 2 minutes with flat memory and zero UI stall at 921600 baud.
2. Two simultaneous clients: one stalls (`Ctrl+Z`), the other keeps receiving; `DroppedOutbound` rises only for the stalled client.
3. Unplug the USB device mid-stream: clients stay connected, `SuppressedInbound` rises; replug (possibly a new COM number) and traffic resumes without client reconnects.
4. `F5` release/flash cycle with a connected `pyserial` client: no reconnect required.
5. Bidirectional rule + `Send + Expect` sequence: remote writes are suppressed while the sequence is active, then resume automatically.
6. Non-loopback bind shows the LAN-exposure badge and the confirmation on save.
7. Close a tab with running rules: close confirmation appears, and closing releases every port (immediate rebind succeeds).
8. UDP unicast target unreachable for 30 s: the write loop survives transient send errors and the receive loop survives ICMP `ConnectionReset` (10054); serial traffic still streams to any passive peers.
9. 500 rapid connect/disconnect cycles against one running TCP server: active-client and in-flight-teardown counts return to zero and memory stays flat while the listener remains open.
10. Bidirectional rule plus a `SerialToNetworkOnly + MirrorLocalTx` rule: local TX reaches only the mirroring rule's observer and is never echoed back to the bidirectional rule's clients.

## Handoff Notes

- `M12.1` core landed in `src/ChingSerials.Core/Forwarding/**` (`PortForwarderEngine` + partials, `TcpServerForwardEndpoint` + `.Client.cs`, `TcpClientForwardEndpoint`, `UdpForwardEndpoint`, `UdpPeerRegistry`, `ForwardRuleValidator`, `ForwardRuleStore`, `ForwardEndpointFactory`, `LinuxInteropCommandBuilder`) with zero edits to `PortSession.cs` or `SerialPortStreamTransport.cs`; hardware-free tests in `tests/ChingSerials.Core.Tests/Forwarding/**` (including 500-cycle TCP churn and 100-cycle UDP rebind leak tests) pass.
- `M12.2` landed `Panels/NetworkForward/**` (`Order = 60`, in-place observable card updates with 1 s rate decay, LAN confirmation gate on Add/Edit/Duplicate/Import, `MaxRulesPerSession` import/duplicate enforcement, and XAML `LinuxInteropDialog`), `Shell/SessionWorkspace.Forwarding.cs` (`ISessionWorkspace.Forwarder` single-engine ownership + `IsManualTxBlocked` arbitration + teardown inbound block), `Blocks/StatusStrip/**` forwarding indicator, `IStoragePaths.ForwardRulesFilePath`, and full `en-US`/`zh-CN` localization parity.
- Hardening pass addressed multi-agent review findings across IPv6 `%scope` zone sanitization, `localhost` multi-address fallback + pre-connect stale egress flush in `TcpClientForwardEndpoint`, canonical + wildcard endpoint conflict checks in `StartRuleAsync`/`StartAllAsync`, `DualMode = false` enforcement, UI transition/store error handling, and disabled interop tooltip hit-testing (`pwsh scripts/verify.ps1 -Milestone M12` and `-Full` exit `0`).
- Interactive GUI / WSL2 `socat` / hardware unplug manual smoke checks (matrix items 1–6 above) remain operator-side verification; temporary dev/review worktrees are removed.
