# Spec 03: Processing Block (`ChingSerials.Core.Processing`)

- **Owned Directory**: `src/ChingSerials.Core/Processing/`
- **Related ADR**: [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md)

---

## 1. Scope & Non-Goals

- **Owns**: Pure, deterministic, 100% unit-testable byte transformation building blocks:
  1. **Framing** (`IPacketFramer`, `PacketFramerFactory`): Smart default framing (`Auto`), `IdleTimeout`, `Delimiter`, `Immediate`.
  2. **Codecs** (`HexCodec`, `TextCodec`, `LineEndingHelper`): Forgiving Hex parsing/formatting, `HEX+ASCII` Wireshark-style dump formatting, lossless UTF-8 / GBK / GB18030 / ASCII decoding with escaped `\xHH` fallback for un-decodable bytes (never ugly `U+FFFD`), plus a baud-mismatch / garbled-data heuristic detector (`GarbledDataDetector`) and an allocation-free `O(1)` CRLF double-prompt detector (`LineEndingMismatchDetector`).
  3. **Checksums** (`IChecksumProvider`, `ChecksumRegistry`): `None`, `CRC-16/MODBUS` (LE), `CRC-16/CCITT-FALSE` (BE), `XOR-8`, `Sum-8`, `CRC-32/ISO-HDLC` (LE, 4 bytes), `CRC-8/SMBUS`, `LRC-8`, `Fletcher-16` (BE, 2 bytes), `Adler-32` (BE, 4 bytes). All CRC providers use static 256-entry lookup tables and Fletcher-16 / Adler-32 use deferred block reductions for high throughput; multi-byte display names state byte order (`LE`/`BE`) explicitly.
  4. **ANSI SGR Parser** (`AnsiSgrParser`): Parses standard 16-color/bright SGR codes (`\x1b[...m`) into styled text spans and supports strip mode.
- **Does NOT own**: I/O, timers (timers live in `Session` which calls `Framer.Flush()`), WinUI brushes (returns abstract `AnsiColor` enum/RGB values, not `Windows.UI.Color`).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Processing;

// --- Framing ---
public interface IPacketFramer
{
    bool HasPendingData { get; }
    TimeSpan? NextFlushDelay { get; } // Tells Session when to call Flush() if no new bytes arrive
    void Feed(ReadOnlySpan<byte> chunk, DateTimeOffset timestamp, Action<ReadOnlyMemory<byte>, DateTimeOffset> emit);
    void Flush(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit);
    void Reset();
}

// --- Hex Codec ---
public readonly record struct HexParseResult(
    bool IsSuccess,
    byte[] Bytes,
    int? ErrorPosition,
    string? ErrorCode); // Resource key e.g. "Error_HexInvalidChar", "Error_HexOddLength"

public static class HexCodec
{
    public static HexParseResult TryParse(string input);
    public static string FormatHex(ReadOnlySpan<byte> bytes, bool uppercase = true);
    public static string FormatHexAscii(ReadOnlySpan<byte> bytes, int bytesPerRow = 16);
}

// --- Text Encoding & Garbled-Data Heuristic ---
public static class EncodingRegistry
{
    public static void EnsureRegistered(); // Registers CodePagesEncodingProvider for GBK (CP936) & GB18030 (CP54936)
    public static Encoding GetEncoding(TextEncodingKind kind);
    // Decodes bytes using an escape DecoderFallback that renders invalid bytes as "\xHH" (never U+FFFD)
    public static string DecodeWithHexEscape(ReadOnlySpan<byte> bytes, TextEncodingKind kind, out int escapedByteCount);
}

public static class GarbledDataDetector
{
    // Returns true when a sample of RX bytes shows a high ratio (>25%) of un-decodable / non-printable bytes
    public static bool LooksLikeBaudMismatch(int totalBytes, int escapedBytes, int unexpectedControlBytes);
}

// --- Checksums ---
public interface IChecksumProvider
{
    string Id { get; }               // "none", "crc16-modbus", "crc16-ccitt", "xor8", "sum8", "crc32-iso-hdlc", "crc8-smbus", "lrc8", "fletcher16", "adler32"
    string DisplayNameKey { get; }   // Localization resource key
    ReadOnlyMemory<byte> Compute(ReadOnlySpan<byte> payload);
}

public interface IChecksumRegistry
{
    IReadOnlyList<IChecksumProvider> All { get; }
    IChecksumProvider? FindById(string? id);
}

// --- ANSI SGR ---
public enum AnsiStandardColor : byte
{
    Default = 0,
    Black, Red, Green, Yellow, Blue, Magenta, Cyan, White,
    BrightBlack, BrightRed, BrightGreen, BrightYellow, BrightBlue, BrightMagenta, BrightCyan, BrightWhite
}

public readonly record struct AnsiTextRun(
    string Text,
    AnsiStandardColor Foreground,
    AnsiStandardColor Background,
    bool IsBold,
    bool IsDim,
    bool IsUnderline);

public static class AnsiSgrParser
{
    public static IReadOnlyList<AnsiTextRun> Parse(string input);
    public static string Strip(string input);
}
```

---

## 3. Core Algorithms & Smart Default Framing

### Smart Default Framing (`FramingMode.Auto`)
- `Session` resolves `Auto` using the current `ReceiveViewMode`:
  - `ReceiveViewMode.Text` -> `DelimiterPacketFramer(delimiter: '\n', fallbackTimeout: 100ms, maxBytes: 4096)`
  - `ReceiveViewMode.Hex` / `HexAscii` -> `IdleTimeoutPacketFramer(timeout: 20ms, maxBytes: 4096)`
- Notice `IPacketFramer` is **clock-free and synchronous**: it accepts `timestamp` and exposes `NextFlushDelay`, letting `Session` drive timeouts with a single timer and allowing unit tests to test framing deterministically with zero `Task.Delay`!

### Forgiving Hex Input Parser (`HexCodec.TryParse`)
Must comfortably accept every format embedded engineers paste from datasheets/logs:
- Spaces, tabs, newlines, commas, semicolons, hyphens as separators: `"01 03 00 00 00 02"`, `"01,03,00"`, `"01-03-00"`.
- Optional `0x` / `0X` prefixes per token: `"0x01 0x03 0xFF"`.
- Contiguous even-length hex strings: `"010300000002"`.
- Rejects invalid characters (`'G'`) or odd nibble count (`"01 3"`) with exact `ErrorPosition` and error resource key so `SendComposer` can underline/report cleanly.

### Checksum Reference Vectors (Must Match Exactly)
- `crc16-modbus`: Poly `0xA001` (reflected `0x8005`), Init `0xFFFF`, output **Low byte first, High byte second** (e.g., `01 03 00 00 00 02` -> `C4 0B`).
- `crc16-ccitt`: CRC-16/CCITT-FALSE, Poly `0x1021`, Init `0xFFFF`, output **High byte first, Low byte second** (ASCII `"123456789"` -> `29 B1`).
- `xor8`: XOR of all payload bytes (`b0 ^ b1 ^ ... ^ bn`).
- `sum8`: `(byte)(sum of all payload bytes & 0xFF)`.
- `crc32-iso-hdlc`: Poly `0xEDB88320` reflected, Init/XorOut `0xFFFFFFFF`, output **Low byte first** (`"123456789"` -> `26 39 F4 CB`).
- `crc8-smbus`: Poly `0x07`, Init `0x00`, no reflection, no final XOR (`"123456789"` -> `F4`).
- `lrc8`: Two's complement of the byte sum (`01 03 00 00 00 02` -> `FA`).
- `fletcher16`: Mod-255 sums, output **Sum2 then Sum1** (`"abcde"` -> `C8 F0`).
- `adler32`: Mod-65521 A/B sums, output **High byte first** (`"Wikipedia"` -> `11 E6 03 98`).

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Multi-byte UTF-8 / GBK / GB18030 character split across two `Read()` chunks** | In Text mode framing (`DelimiterPacketFramer`), bytes stay raw until `\n` or timeout, preventing most splits. Un-decodable byte sequences use a custom `DecoderFallback` that renders each bad byte as `\xHH` (e.g., `\x80`) — **never silent data loss, never `U+FFFD`**, and never throws `DecoderFallbackException`. |
| **CRLF (`\r\n`) split across two chunks** (`\r` ends chunk 1, `\n` starts chunk 2) | `DelimiterPacketFramer` tracks trailing `\r` across chunk boundaries so `\r\n` NEVER produces a spurious empty line (prevents Serial-Studio `#199` blank-line bug). Raw bytes remain intact in `DataFrame.Payload` (`0x0D` is never dropped!). |
| **GBK (`CP936`) & GB18030 (`CP54936`) on .NET 11** | `.NET` core does NOT include GBK/GB18030 by default! `EncodingRegistry.EnsureRegistered()` MUST call `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)` once (idempotent) and reference `System.Text.Encoding.CodePages`. |
| **All 256 byte values (`0x00..0xFF`) in HEX / HEX+ASCII** | 100% lossless byte-oriented formatting — `0x0D`, `0x0A`, `0x00`, and `>= 0x80` are never transformed or stripped. |
| **Continuous flood without `\n` or idle pause** | Both `DelimiterPacketFramer` and `IdleTimeoutPacketFramer` force-emit once internal buffer reaches `MaxFrameBytes` (default 4096) so UI never stalls waiting forever. |
| **Malformed / truncated ANSI escape sequence** (e.g., `\x1b[32` with no `m`, or non-SGR CSI like `\x1b[2J` cursor clear) | `AnsiSgrParser` strips recognized non-SGR CSI control sequences cleanly (or leaves safe plain text on truncated tail) without crashing or infinite looping. |
| **Empty or whitespace-only Hex input** | Returns `IsSuccess = true`, empty `byte[]` (UI disables Send when empty). |
| **Embedded `0x00` NUL bytes in Text mode** | Render safely as `\x00` (or visible glyph) so WinUI `TextBlock` never truncates text at NUL! |

---

## 5. Threading & Performance Budget

- `IPacketFramer` instances are owned by a single `Session` pipeline task (not shared across threads).
- `HexCodec`, `IChecksumProvider`, and `AnsiSgrParser` are stateless and 100% thread-safe.
- Avoid regex backtracking in `AnsiSgrParser` and `HexCodec` — write tight single-pass span parsers.

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Processing/`)

- `PacketFramerTests`:
  - `DelimiterPacketFramer`: splits multiple `\n` lines in one chunk, joins fragmented lines across 3 chunks, handles `\r` + `\n` split across two chunks without blank lines or dropping `0x0D`, flushes partial prompt on `Flush()`, force-splits at `MaxFrameBytes`.
  - `IdleTimeoutPacketFramer`: coalesces chunks arriving within 20 ms, emits on `Flush()`, force-splits at `MaxFrameBytes`.
  - `ImmediatePacketFramer`: emits every non-empty chunk immediately.
- `HexCodecTests`: spaced, contiguous, `0x`-prefixed, comma/hyphen-separated, mixed case, odd length error, invalid char position, full `0x00..0xFF` round-trip, `FormatHexAscii` alignment on `<16`, `=16`, `>16` bytes.
- `EncodingRegistryTests`: UTF-8, GBK, and GB18030 (`你好串口`) round-trip encode/decode; invalid byte sequences decode cleanly as `\xHH` (never `U+FFFD`) and never throw; `GarbledDataDetector` triggers on simulated wrong-baud noise and stays quiet on valid UTF-8/GBK text.
- `ChecksumTests`: verified against standard Modbus (`01 03 00 00 00 02` -> `C4 0B`), CCITT-FALSE (`"123456789"` -> `29 B1`), XOR-8, Sum-8, and published CRC-32/SMBUS/Fletcher-16/Adler-32/LRC-8 vectors.
- `AnsiSgrParserTests`: 16-color foreground/background, combined codes (`\x1b[1;32m`), reset (`\x1b[0m` and `\x1b[m`), `Strip()` removes all SGR codes, malformed ESC does not crash.
