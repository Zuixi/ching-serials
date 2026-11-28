# ADR-0002: Use `SerialPortStream` Instead of `System.IO.Ports`

- **Status**: Accepted
- **Date**: 2026-11-28

## Context
`System.IO.Ports.SerialPort` in .NET has well-documented reliability issues on Windows: unhandled background-thread `IOException` crashes on USB unplug, flaky `DataReceived` events, poor pin-change behavior, and quirks with non-standard baud rates and `COM10+` ports.

## Decision
Use the NuGet package **`RJCP.SerialPortStream`** (`SerialPortStream` v3.x, Ms-PL license) wrapped behind `ISerialTransport` in `ChingSerials.Core.Transport`. Ban direct references to `System.IO.Ports` via an automated architecture test.

## Consequences
- **Positive**: Clean async `Stream` read/write semantics, graceful handling of device removal mid-read, native handling of `\\.\COMn` for `COM10+`, reliable non-standard baud rates and DTR/RTS/pin-signal APIs.
- **Negative / Trade-offs**: Adds an external Ms-PL dependency (must be attributed in `THIRD-PARTY-NOTICES.md`). Wrapping behind `ISerialTransport` keeps the dependency isolated and allows pure in-memory `LoopbackSerialTransport` unit tests.
