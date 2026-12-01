# Competitive Survey: Leading Open-Source Serial Tools

> Purpose: drive v1.1/v2 roadmap decisions for Ching Serials by studying battle-tested serial
> terminals. **Ideas and UX patterns are free to borrow; source code follows the license rules in
> §6.** License-copyleft or unlicensed projects are studied for behaviour only.

- **Status**: living document (updated as surveys complete)
- **Owners**: v1.1 planning (M6.3)

---

## 1. Projects Surveyed

| Project | Stack | License | Why it matters |
|---|---|---|---|
| [llcom](https://github.com/chenxuuu/llcom) | C# / Windows | Apache-2.0 | Command pages/groups, Lua send/receive hooks, MQTT/TCP test tools |
| [Comrade](https://github.com/antoniovazquezblanco/Comrade) | C# / .NET 10 / WinUI 3 | MIT | Our primary architectural reference; device identity, re-enumeration, signed releases |
| [diSerial](https://github.com/dsdtech-official/diSerial) | C# / Avalonia 12 | Apache-2.0 | Auto-reply safety model, two-port monitor, 9 languages, recordings DB |
| [COMDBG](https://github.com/wenhuix/COMDBG) | C# / WinForms | BSD-3 | Minimal CRC16 + auto-send feature reference |
| [SerialTest](https://github.com/wh201906/SerialTest) | C++ / Qt | GPL-3.0 (`src/`) | Plotting, multi-transport, modem-line control — ideas only |
| [AtopSerial](https://github.com/mt6595/AtopSerial) | C# / Windows | Apache-2.0 | Derives from llcom; `CheckSum.lua` algorithm catalog, ScottPlot curves |
| [hterm](https://www.der-hammer.info/pages/terminal.html) | C++ / wxWidgets | Proprietary freeware | CMD/sequence mode, combined coloured view — ideas only |
| COMTool | Python / Qt | LGPL-3.0 | Plugin architecture, framing/checksum gate — ideas only |
| Serial Studio | C++ / Qt | GPL-3.0+ | Decoder-vs-parser separation, data-driven dashboard — ideas only |
| UartAssist / SSCOM / XCOM | C++ / Delphi / Windows | Proprietary | Windows incumbent UX baseline — ideas only |

---

## 2. Feature Matrix (Ching Serials v1.0 baseline vs. leaders)

| Capability | Ching Serials | llcom | Comrade | diSerial | SerialTest | COMDBG |
|---|---|---|---|---|---|---|
| Text / HEX / HEX+ASCII receive | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ (hex) |
| UTF-8 / GBK encoding | ✅ | ✅ | — | ✅ | — | — |
| Smart framing + manual override | ✅ | ✅ | ✅ | ✅ | ✅ (timeout) | — |
| Quick commands | ✅ (v1.0 flat) | ✅ 10 named pages | ✅ history | ✅ | ✅ | — |
| Auto-reply | ✅ v1.1 (safe) | ⚠️ Lua script only | — | ✅ (safe) | — | ⚠️ unguarded |
| Timed / periodic send | ✅ | ✅ (Lua) | — | ✅ | ✅ | ✅ |
| Checksum on send | ✅ 5 algorithms | ✅ (Lua) | — | ✅ (tool) | ✅ (CRC32 xfer) | ✅ CRC16 |
| DTR/RTS explicit control | ✅ | ✅ | ✅ (MCP) | ✅ | ✅ | ⚠️ implicit |
| Streaming record to disk | ✅ | ✅ | ✅ | ✅ (DB) | ✅ | — |
| Per-device profiles | ✅ | — | ✅ | ✅ | ✅ | — |
| Multi-port tabs | ❌ (v2) | — | ✅ | — | ✅ instances | — |
| Two-port passive monitor | ❌ (v2) | ✅ | — | ✅ | — | — |
| Plotting / charts | ❌ (v2) | — | — | — | ✅ | — |
| Scripting / macros | ❌ (v2) | ✅ Lua | — | — | — | — |
| AI/MCP assistant | ❌ (v2) | — | ✅ | — | — | — |
| i18n | ✅ zh/en | zh/en | — | ✅ 9 langs | ✅ | — |
| Portable / no install | ✅ | — | ✅ | — | — | ✅ |
| Package-manager distribution | ❌ (M6.4) | — | ✅ MSI/winget | — | — | — |

---

## 3. Auto-Reply: How the Leaders Do It

Additional precedent studied: **YAT** (text/hex triggers, regex with `$1` substitution, `[Any Line]`,
no cooldown/fire cap), **SerialTool** (per-port ASCII/HEX trigger→answer pairs with a fire counter),
**Tasmota rules** (fail-safe `ON…DO…ENDON`, one-shot mode, auto-disable after boot loops), and
**RFC 3834** (never answer auto-generated messages, one reply per sender per window). These reinforce
layering a hard circuit breaker on top of per-rule cooldown, and matching raw RX bytes only.

- **diSerial (best model):** a rule = trigger byte sequence **contained in a received frame** plus a
  predefined reply; terminal sessions only; **all rules disabled at launch**; first enabled match
  wins; matching is per frame, so idle-gap framing changes which frames hit; per-rule delay added
  in v1.1.0. No documented rate limit.
- **Ching Serials v1.1** adopts this safe baseline and adds: explicit master **Arm** switch defaulting
  OFF every launch, echo suppression (500 ms), per-rule cooldown + optional `MaxFires`, a 50 replies/s
  global window, background bounded send queue, and sent/suppressed counters. See
  [Spec 05 §3](../specs/05-automation.md).
- **COMDBG:** one checkbox re-sends the send-box on any RX — no match, delay, arming, or rate limit;
  loop-prone. Deliberately rejected.
- **llcom / AtopSerial:** no auto-reply rule table or UI — auto-reply exists only as a full-trust
  Lua script (`sys.waitUntil("UART"); apiSendUartData("ok!")`), with no echo suppression, dedupe,
  cooldown, or rate limit. A scripting engine is a v2 consideration, not v1.1, and if adopted it must
  be sandboxed with capability gates and quotas rather than the full-trust xLua host.

---

## 4. Checksums & CRC

- **Current Ching Serials:** none, `crc16-modbus`, `crc16-ccitt`, `xor8`, `sum8`.
- **diSerial** exposes a standalone CRC tool (Modbus, CRC-8/SMBUS, CRC-32/ISO-HDLC, sum8, XOR).
- **AtopSerial `CheckSum.lua`** catalogues CRC16 IBM/MAXIM/USB/MODBUS, CCITT/KERMIT/FALSE/X25/XMODEM/
  DNP, CRC32/MPEG2, LRC, sum8/16 — a good source of **test vectors** (Apache-2.0; reimplement).
- **Decision:** add CRC32 (ISO-HDLC), CRC-8/SMBUS, LRC, Fletcher-16 and Adler-32 behind the existing
  `IChecksumProvider` registry, verified against published vectors; expose a live hex preview and
  endianness in `SendComposer` and `AutoReplyRuleEditDialog`; document checksum-vs-line-ending order
  (line ending appended first, then checksum computed over the framed payload, matching `PortSession.SendAsync`).

---

## 5. UX Patterns Worth Adopting

- **Send history:** Up/Down recall plus searchable, deduped, pinnable persisted history (Comrade,
  diSerial).
- **Quick-command groups/pages + import/export** (llcom, diSerial) — aligns with the in-progress
  QuickCommands group work.
- **Device identity robustness:** port Comrade's placeholder-serial / USB-location / composite
  `MI_xx` fallback precedence into reconnect and profile matching.
- **Safety guardrails for automation:** "Armed/Disarmed" status indicator, dry-run/test button,
  and disabling timed send + auto-reply while in passive-monitor mode (all leaders that have a
  monitor do this).

---

## 6. License Hygiene

| License | Projects | Rule |
|---|---|---|
| MIT | Comrade | Borrow patterns/code with attribution in `THIRD-PARTY-NOTICES.md` |
| Apache-2.0 | llcom, diSerial, AtopSerial | Code OK with NOTICE/attribution; AtopSerial derives from llcom — preserve notices |
| BSD-3 | COMDBG | Code OK with attribution, no endorsement |
| LGPL-3.0 | COMTool | Do **not** link/copy into our MIT app; reimplement ideas |
| GPL-3.0 | SerialTest `src/`, Serial Studio | Do **not** copy into our MIT app; ideas/UX only |
| Proprietary | hterm, UartAssist, SSCOM, XCOM | No code; ideas only. Unverified "MIT" mirrors are not trusted |
| Unlicensed | Serial-Lab, SerialScope | Ideas only — no code |

---

## 7. Decisions

### Adopt in v1.1
1. **Auto-Reply** (done): diSerial-style rules + Ching Serials safety layer (arm switch, echo
   suppression, cooldown/fire cap, rate window).
2. **Checksum expansion** + live preview and endianness in send.
3. **Send history** recall/search/persistence.
4. **Quick-command groups, naming, import/export** (with current panel work).
5. **Device-identity edge cases** from Comrade.
6. **Distribution:** winget manifest + optional installer alongside the portable ZIP. winget's
   `zip`/`NestedInstallerType: portable` route is an alternative, but WinUI's adjacent `.pri`/`.xbf`/
   DLL resolution makes an Inno Setup wrapper the lower-risk manifest target for v1.1.

### Selected for v2.0 (`M7`–`M10`)
1. **Multi-port tabs (`M7`)**: Title-bar `TabView` + per-tab `AsyncServiceScope` & atomic `IPortLeaseRegistry` cross-tab jump ([ADR-0006](../adr/0006-multi-tab-per-session-di-scope.md)).
2. **Live waveform plotting (`M8`)**: Center vertical split `WaveformViewport` (`ScottPlot.WinUI` 5.x `SignalXY` + per-channel `IYAxis`, MIT) + `CsvFireWater` / `KeyValueRegex` / resyncing `VOFA+ JustFloat` ([ADR-0007](../adr/0007-waveform-split-viewport-and-scottplot5.md), [Spec 09](../specs/09-waveform.md)).
3. **Dual-port passive bus monitor (`M9`)**: Strictly read-only (`ReadOnlySerialTransportDecorator` + `NullFrameStore`) dedicated Bus Monitor tab with arrival-order merged timeline ([Spec 10](../specs/10-bus-monitor.md)).
4. **Interactive command sequence runner (`M10`)**: Dedicated `SequenceRunnerPanel` (`IInteractiveSequenceRunner`: `O(1)` `OnFrame` + background `Send + Expect RX`, TX/AutoReply mutual exclusion, retry/timeout/loop/single-step, Quick Command group import) ([Spec 11](../specs/11-sequence-runner.md)).

### Defer to v2.1+
- Sandboxed Lua/JS scripting engine, MCP/AI integration, intra-tab split panes, transparent A↔B bus bridging, auto-update.
