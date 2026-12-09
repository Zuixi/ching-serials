# ADR-0017: Pre-Framing `ISessionByteTap` Slot & Dedicated Modbus RTU Framer

- **Status**: Accepted
- **Date**: 2026-12-09
- **Related Specs**: [Spec 04 (Session)](../specs/04-session.md), [Spec 10 (Bus Monitor)](../specs/10-bus-monitor.md), [Spec 15 (Modbus RTU)](../specs/15-modbus-rtu.md)

---

## 1. Context

`PortSession` runs a single display-oriented `IPacketFramer` (`FramingMode.Auto` defaults to `\n` delimiter in Text view and `20 ms` idle timeout in HEX/HEX+ASCII view) before fanning out `DataFrame` records to `ISessionTap` consumers.

Attaching a binary protocol like Modbus RTU to `ISessionTap` couples protocol correctness to viewport display settings:

1. In Text view (the default initial mode), any Modbus RTU response containing byte `0x0A` (`\n` — e.g. register value `10` or CRC byte `0x0A`) is split into two invalid fragments, breaking both active Master transactions and passive decoding.
2. Switching the viewport from HEX to Text silently breaks an active Modbus polling loop.
3. In HEX view, a fixed `20 ms` idle timeout can coalesce back-to-back Modbus frames on high-baud or multi-drop buses (especially in dual-port Bus Monitor tabs).

## 2. Decision

1. **Add a pre-framing raw-byte tap slot (`ISessionByteTap` + `RawByteChunk`)** on `IPortSession` and `IBusMonitorSession` (`AttachByteTap` / `DetachByteTap`, with default interface implementations for source compatibility).
   - `PortSession` delivers RX `RawByteChunk`s in `RunSessionPipelineAsync` immediately before `framer.Feed(...)`, and delivers TX `RawByteChunk`s in `SendRawWithResultAsync` after `_writeLock` is released (preserving the ADR-0010 Z4 lock-free fan-out invariant).
   - `BusMonitorSession` attaches lightweight internal channel byte forwarders on Channel A and Channel B that are disabled (`IsEnabled == false`) whenever no external `ISessionByteTap` is registered.
   - When no byte tap is attached or enabled, the hot path executes a single volatile length/flag check with zero allocations.
2. **Implement a dedicated `ModbusRtuFramer`** inside `ChingSerials.Core.Modbus`:
   - Maintains per-`(Direction, ChannelId)` 256-byte ADU buffers (Modbus Serial Line V1.02 maximum).
   - Computes baud-rate-aware `t3.5` silent intervals (`38.5 bit-times` for `<= 19,200 bps`; `2 ms` timer granularity above `19,200 bps`).
   - Combines `t3.5` silence flushing with CRC16-Modbus-validated early PDU boundary extraction so back-to-back frames arriving in the same OS read chunk split cleanly without waiting for idle timeout.
3. **Reference-counted consumer enablement (`AcquireConsumer()`)**:
   - `ModbusDecoderTap.IsEnabled` is `true` only while at least one consumer holds a lease (visible decoder view, open Bus Monitor Modbus drawer, active Master transaction, or active polling loop). When idle/hidden, raw bytes are skipped with zero allocations.
4. **Workspace TX arbitration for active Master operations**:
   - Manual Modbus reads/writes and polling enter `SessionWorkspace._txGate` via `ExecuteModbusTransactionAsync` / `StartModbusPollingAsync`, canceling conflicting interactive sequences or MCP operations so user-always-wins invariants hold.
   - `BusMonitorWorkspace` attaches only the strictly passive `IModbusDecoderTap`, keeping Bus Monitor 100% read-only (ADR-0008).

## 3. Consequences

- Modbus RTU Master reads, writes, polling, and Bus Monitor passive decoding are completely immune to Text/HEX viewport switching and `0x0A` payloads.
- Back-to-back frames on high-baud buses split cleanly without `20 ms` coalescing artifacts.
- Sessions that never open or run Modbus pay zero runtime overhead.
- Future binary protocol plugins (e.g. custom framed protocols) can reuse `ISessionByteTap` without modifying `PortSession`.
