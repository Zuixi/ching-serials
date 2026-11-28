# ADR-0004: Raw-First Bounded Frame Store, Smart Default Framing & Decoupled Disk Recording

- **Status**: Accepted
- **Date**: 2026-11-28

## Context
Classic serial tools convert incoming bytes to strings immediately and append them to a text box. This makes it impossible to fix garbled encoding (UTF-8 vs GBK) or inspect HEX bytes retroactively, shatters binary packets across arbitrary `Read()` chunks, and either leaks memory during long sessions or forces users to lose log history.

## Decision
1. **Raw-First Store**: `RawFrameStore` stores bounded immutable `DataFrame(SequenceId, Timestamp, Direction, ReadOnlyMemory<byte> Payload)` entries. Display mode (`Text`, `HEX`, `HEX+ASCII`), encoding (`UTF-8`, `GBK`, `ASCII`), timestamps, and ANSI SGR rendering are pure view-layer projections.
2. **Smart Default Framing**: Default framing mode is `Auto`, which adapts to the active view mode:
   - **Text mode**: splits on `\n` with an idle timeout fallback (default 100 ms) so prompts without trailing newlines still flush promptly.
   - **HEX / HEX+ASCII mode**: splits on a **20 ms idle timeout** so binary protocol frames stay intact.
   - Users can explicitly override to `Timeout`, `Delimiter`, or `Immediate` at any time.
3. **Decoupled Recording**: `FileRecorderTap : ISessionTap` streams every raw/formatted frame asynchronously to disk independently of `RawFrameStore` eviction.

## Consequences
- **Positive**: Lossless switching between Text/HEX/HEX+ASCII and UTF-8/GBK on existing history; clean protocol framing out of the box; flat memory under 921600 baud floods alongside 100% lossless multi-hour disk captures.
- **Negative / Trade-offs**: Switching display mode triggers a fast re-projection of visible/buffered frames (mitigated by keeping buffer bounds sensible, e.g., default 10,000 frames / 16 MB raw cap).
