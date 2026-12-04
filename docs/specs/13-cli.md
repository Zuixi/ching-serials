# Spec 13: Command-Line Companion `cserial.exe` (`ChingSerials.Cli`)

- **Owned Directories**:
  - `src/ChingSerials.Cli/` (console-subsystem `Exe`, `AssemblyName = cserial`; references `ChingSerials.Core` only)
  - `tests/ChingSerials.Cli.Tests/` (pure-logic and fake-driver tests)
  - `tests/ChingSerials.IntegrationTests/Cli/` (com0com E2E slice; skips cleanly without `CHINGSERIALS_TEST_PORT_A/B`)
- **Scope Milestone**: `M13` ([task plan](../tasks/M13-cli.md))
- **Governing ADR**: [ADR-0012](../adr/0012-cli-companion-exe-and-terminal-passthrough.md)
- **Related Docs**: [Spec 01 Discovery](01-discovery.md), [Spec 02 Transport](02-transport.md), [Spec 04 Session](04-session.md), [Spec 06 Storage](06-storage.md), [Serial Quirks](../standards/serial-quirks.md), [Architecture](../architecture.md)

---

## 1. Scope, Non-Goals & Zero-Side-Effect Invariants

**Purpose**: a terminal-native way to attach to a serial port and use an **interactive shell on an embedded device** (history, Tab completion, arrow keys, `Ctrl+C` all handled by the device), with fast detach/re-attach and automatic reconnect across USB re-enumeration. Origin: GitHub issue #2.

- **Owns**: verb `connect` (interactive passthrough on Windows consoles and redirected-stream mode on pipes/files, including documented stream-mode fallback under Git Bash/mintty), verb `ls` (list, `--json`, `--watch`), console raw-mode handling, escape/command keys, post-decode device-output sanitizing, standalone read-only reuse of saved device profiles, single-flight CLI reconnect controller, optional recording, exit-code contract, packaging beside the GUI.
- **Does NOT own** (explicitly out of v1; do not add unprompted):
  - A `send` verb, `--expect`, scripting languages, or sequence execution (stream mode covers piped use; sequences stay in the GUI and MCP).
  - Terminal emulation, scrollback, search, hex+ASCII live views, waveform plotting, bus monitoring, port forwarding.
  - Native PTY interactive mode under MSYS2/Cygwin `mintty` pipes (users run under Windows Terminal, conhost, VS Code terminal, or `winpty`).
  - Attaching to a GUI tab, any IPC with `ChingSerials.App` / `ChingSerials.Mcp`, any network listener.
  - Writing or renaming any settings or profile store (`--save`, `.corrupt.*` backups, etc.).
  - Core contract changes, `InternalsVisibleTo` for the CLI, making `ReconnectCoordinator` public.
  - Localized (zh-CN) CLI strings (documentation only).

### 1.1 Invariants (Binding, Each Covered by a Test or the Manual Matrix)

| ID | Invariant |
|---|---|
| **C1** | A port is opened only by `connect`, only the resolved target, only once per attempt, and only after CLI arguments, config, and `--log` preconditions succeed. `ls` and target resolution never open a port (opening can pulse DTR/RTS). |
| **C2** | DTR/RTS are never toggled implicitly: open with both low unless `--dtr`/`--rts` is given; never inherited from a saved profile; later changes only by explicit command-key chords (and restored to that explicit state across reconnects). |
| **C3** | `cserial` never writes, creates, or renames `settings.json`, `device-profiles.json`, or any other store, and never calls `AtomicJsonStore`. It creates no files or directories except the explicit `--log` target file and its containing parent directory (`FileRecorderTap`). `ls` reads no stores at all. |
| **C4** | No network, no named pipe, no child process, no GUI interaction. |
| **C5** | Console input/output modes (including QuickEdit/Insert, restored with `ENABLE_EXTENDED_FLAGS`) are restored on every exit path (normal exit, escape key, exception, `Ctrl+Break` if delivered per `M13.0` Q3a, console close, logoff/shutdown), independently of bounded session teardown (never blocked behind an unbounded `DisposeAsync`). Neither the console input nor output code page is ever changed. When stdout is a console — under **every** `--vt` policy, including `raw` — a terminal-state reset (`ESC[0m ESC[?25h ESC[?7h ESC[r ESC[?2004l`) is emitted after the final RX drain and before restoring console modes, so a device that hid the cursor, set a scroll region, or left bracketed paste enabled can never leave the parent shell in a broken state; a pipe or disk file never receives these bytes. Restoration is idempotent. |
| **C6** | In interactive mode `Ctrl+C` is forwarded as `0x03` and never terminates or interrupts the CLI. `Ctrl+C` is never accepted as an escape or command key. |
| **C7** | **Interactive mode**: keystrokes typed while the session is not `Connected` are discarded and never queued or replayed after reconnect (replaying stale input into a freshly rebooted device is hazardous). |
| **C7b** | **Stream mode**: piped/file stdin bytes are never silently discarded; they backpressure through the bounded 256-slot TX channel and wait for `Connected` across reconnects (including retrying an in-flight chunk interrupted by `DeviceRemoved` or a close race). If unsent stdin bytes remain when `--reconnect-timeout` expires, `--no-reconnect` hits removal, or `--duration` expires, `cserial` prints `error: <n> bytes could not be sent.` to stderr and exits `5` (or `1` on a non-`DeviceRemoved` write failure) — it never exits `0` with unsent stdin data. |
| **C8** | `stdout` carries only primary command output: device data (or `--hex` dump) in `connect`, table/JSON/`--watch` stream in `ls`, or `--version`/`--help` text — plus, when `--echo` is set in interactive text mode, the local echo of forwarded typed text (it must interleave with device output on the same writer). Every diagnostic, error, and status notice goes to `stderr`. |
| **C9** | In `--vt safe` (default whenever stdout is a console or a pipe; `--vt raw` is explicit opt-in or disk-file redirection), device output is restricted to an explicit allow-list on decoded UTF-16 text (with surrogate-pair carry): it cannot write the clipboard, change window title/size/position (OSC/XTWINOPS), reset the terminal (`ESC c`, `CSI ! p`), emit CSI sequences with intermediate bytes (`0x20`-`0x2F`), clear host scrollback (`CSI 3 J`), switch to the alternate screen (`?1049`/`?47`/`?1047`), switch charsets (`SO`/`SI`, nF `ESC (`/`#`/`%`), enable mouse/focus/bracketed-paste reporting (`?1000`-`?1006`, `?1015`, `?1004`, `?2004`), send DCS/APC/PM/SOS payloads (dropped strings abort back to `Ground` at 4,096 code units), emit C1 controls (`U+0080`-`U+009F`), or trigger unbounded terminal replies (only `CSI 5n`/`6n` are passed, through a token bucket with burst `16` and sustained rate `<= 30`/s). |
| **C10** | Bounded memory regardless of session length (excluding `--log`, because Core's `FileRecorderTap` uses an unbounded internal queue that may grow under a sustained flood against a slow disk): Core upstream raw channel is fixed at `DefaultRawChannelCapacity = 256` (~1 MiB worst case) and the serial read loop is never blocked by a tap (`ISessionTap.OnFrame` runs on `PortSession`'s pipeline task, and marker/TX frames are additionally drained synchronously on `ConnectAsync`/`DisconnectAsync`/`SendRawAsync` caller threads, so `CliRxTap` guards its sequence/offset counters with a short `Lock` and stays `O(1)`), session `RawFrameStore` is clamped to `256` frames / `256 KiB`, CLI RX output channel is bounded to `1,024` chunks (`DropOldest` with exact **local** drop accounting from per-chunk offsets; upstream `marker:data_loss` bytes live in a separate `Interlocked` counter plus a coalesced wake signal to `OutputPump` so a dropped marker can never hide them and they report promptly), and CLI TX channel is bounded to `256` chunks. |
| **C11** | Zero impact on other components: no PATH change or `WM_SETTINGCHANGE` broadcast unless the opt-in installer task is ticked and modifies `PATH`, `ReadOnlyJsonStore` uses `FileShare.ReadWrite \| FileShare.Delete` so concurrent GUI writes are never blocked, no change to GUI/MCP behavior, and no change to any `docs/specs/00`-`12` contract. |

---

## 2. Command Grammar

```text
cserial ls      [--json] [--watch]
cserial connect [<target>] [options]
cserial --version | --help | <verb> --help
```

`<target>` (positional, optional):

| Form | Meaning |
|---|---|
| `COMn` / `\\.\COMn` / exact `PortName` (case-insensitive, incl. `CNCA0`/`CNCB0`) | Exact normalized port name (`DeviceIdentityParser.NormalizePortName`) |
| `vvvv:pppp` (hex VID:PID) | The single USB port with that VID/PID; ambiguity is an error |
| `last` | `LastDeviceFingerprint` from `settings.json`, resolved against current ports; unavailable with `--no-profile` (exit `2`); empty/unrecorded exits `3` immediately even with `--wait` |
| any other text | Case-insensitive substring of `FriendlyName`/`Description`; must match exactly one port |
| omitted | The only present port; zero ports is `NO_PORT`, more than one lists candidates on stderr and exits `3` (no interactive menu in v1). An explicit empty/whitespace target (`""`) is distinct from omitted and exits `3` immediately without waiting |

`connect` options (all optional; long names are normative, `-b -l -q -h` are the only short forms):

| Option | Values / default | Notes |
|---|---|---|
| `-b, --baud` | integer, `BaudRateRules.IsValid` (`110`-`4,000,000`); default profile, else `115200` | Syntax error -> `2`; out-of-range integer -> `6` |
| `--data` | `5`-`8`; default `8` | Syntax error -> `2`; out-of-range integer -> `6` |
| `--parity` | `none\|odd\|even\|mark\|space` (or `n\|o\|e\|m\|s`); default `none` | |
| `--stop` | `1\|1.5\|2`; default `1` | |
| `--flow` | `none\|rtscts\|xonxoff\|rtscts-xonxoff`; default `none` | |
| `--dtr`, `--rts` | switch; absent means low | Only way to start with a line high (C2) |
| `--encoding` | `utf8\|gbk\|gb18030\|ascii`; default profile, else `utf8` | TX+RX in interactive mode; RX-only in stream mode (stdin bytes are sent verbatim) |
| `--hex` | switch | Diagnostic hex dump of RX (`xx xx ...`, 16 per line); bypasses decoding and VT filter regardless of implicit `--vt` default (so `--hex > boot.hex` works); conflicts only with an **explicit** `--vt` flag; TX is unaffected |
| `--vt` | `safe\|raw\|strip`; default `safe` if stdout is a console or a pipe, `raw` if stdout is a disk file | See §6.3 |
| `--echo` | switch | Interactive text mode only: local echo of forwarded typed text (routed through `OutputPump`; translates `\r` to `\r\n`; never echoes escape/command/chord keys; prints a one-line stderr warning and is ignored in stream mode or with `--hex`) |
| `--backspace` | `del\|bs`; default `del` | Translates the console's `0x7F` to `0x08` when `bs` |
| `--enter` | `cr\|lf\|crlf`; default `cr` | Byte(s) sent for the Enter key (console sends `0x0D`) |
| `--escape` | key spec; default `ctrl+]` | Exit key (§5.2) |
| `--command-key` | key spec or `none`; default `ctrl+^` | Chord prefix (§5.3) |
| `--reconnect` / `--no-reconnect` | default on | `--no-reconnect`: device removal exits `5`; conflicts with explicit `--reconnect-timeout` |
| `--reconnect-timeout` | ms, `>= 0`, `0` = forever; default `0` (interactive), `30000` (stream mode) | Exceeded: exit `5` |
| `--wait` | switch | Wait for `<target>` (any target form except unrecorded `last`) to appear before the first open, and keep retrying while the port is present but busy |
| `--wait-timeout` | ms, `>= 0`, `0` = forever; default `0` | Legal with or without `--wait`; implies `--wait`; expired: exit `3` (never appeared) or `4` (still busy) |
| `-l, --log` | file path | Records via `IFileRecorder` (`FileRecorderTap`); fails (exit `2`) before open if target is an existing directory, or if file exists unless `--log-overwrite` |
| `--log-overwrite` | switch | Allows overwriting an existing `--log` target: the recorder opens it with `FileMode.Create`, so the file is **truncated at recorder start, before the port opens** — a failed initial connect therefore destroys the previous content |
| `--log-format` | `text\|hex\|raw`; default `text` | Maps to `RecordingFormat` (`raw` records RX bytes only) |
| `--no-profile` | switch | Ignore `settings.json` and `device-profiles.json` entirely |
| `--idle-exit` | ms, `>= 0`; default `1000` | Stream mode only (§8) |
| `--duration` | ms, `> 0` | Stream mode only: elapsed from initial successful `ConnectAsync`, then exit `0` (if no unsent stdin remains) |
| `-q, --quiet` | switch | Suppress status notices (errors still print) |

**Usage / syntax errors (`exit 2`) vs serial-config validation (`exit 6`)**:
- **Exit `2`** (CLI syntax, flag conflicts, CLI-only timers, log preconditions): unknown options, missing option values, non-numeric or unparseable option tokens (`--baud abc`, `--parity foo`), extra positional arguments, invalid CLI-only timer values (`--idle-exit -1`, `--duration 0`, `--wait-timeout -1`, `--reconnect-timeout -1`), `--escape` equal to `--command-key` (including `--escape ctrl+^` when `--command-key` is left at its default — hint to pass `--command-key none` or another key), forbidden key specs, `--hex` combined with an **explicit** `--vt` flag (implicit `--vt` default never conflicts with `--hex`), `--reconnect` combined with `--no-reconnect`, `--no-reconnect` combined with an explicit `--reconnect-timeout`, `--rts` combined with hardware RTS/CTS flow control (`--flow rtscts` or `--flow rtscts-xonxoff`), `--log-overwrite` or `--log-format` without `--log`, `ls --watch` combined with `--json`, target `last` combined with `--no-profile`, or a `--log` path that is an existing directory or an existing file without `--log-overwrite`. (`--wait` + `--wait-timeout` is **valid**, not a conflict.)
- **Exit `6`** (semantic/range validation of parsed serial configuration): parsed serial parameters outside legal hardware bounds (`--baud 10`, `--baud 5000000`, `--data 4`, `--data 9`, or transport-rejected `SerialErrorKind.InvalidConfig`).
- `--idle-exit` and `--duration` print a one-line stderr warning and are ignored if supplied in interactive mode; `--echo` prints a one-line stderr warning and is ignored in stream mode or under `--hex`. The parser is hand-written BCL code (ADR-0012 decision 11).

**Key spec grammar**: `ctrl+<char>` where `<char>` is `a`-`z` or one of `[ \ ] ^ _`, or a hex control byte `0x01`-`0x1F` (`ctrl+@` / `0x00` and bytes `>= 0x20` are rejected). Forbidden for both keys: `0x03 0x08 0x09 0x0A 0x0D 0x1B 0x7F`. Escape and command key must differ.

**`ls` behavior**: loads **no** JSON stores (C3) and never opens any port (C1). Default output is a table `PORT  VID:PID  SERIAL  FRIENDLY NAME` on stdout (ASCII, no color). `--json` emits one JSON array of `{portName, friendlyName, description, isUsb, vendorId, productId, serialNumber, fingerprint}` (camelCase). These are a **projection**: `vendorId`/`productId`/`serialNumber`/`fingerprint` map to `PortDescriptor.Identity.VendorId`/`ProductId`/`SerialNumber`/`Fingerprint`, and `isUsb` comes from `PortDescriptor.IsUsb` (not from `DeviceIdentity`). `--watch` installs an explicit `SetConsoleCtrlHandler` returning `true` for `CTRL_C_EVENT` (sets atomic cancel flag + cancels CTS in `<= 10 ms`), prints and flushes the initial table, then prints and flushes `+COM5 <friendlyName>` / `-COM5` on each hot-plug (flushing stdout after every write so piped consumers like `| tee` see events immediately) until `Ctrl+C`, stops watching, disposes discovery, and exits `0`. `--watch` + `--json` is rejected with exit `2`.

---

## 3. Target Resolution & Configuration Precedence

1. **Read-only store loading** (no port I/O): unless `--no-profile` is set, use the injected `IStoragePaths` (production default: `StoragePaths()` using `AppContext.BaseDirectory`, sharing the GUI's portable detection — `portable.txt` **or** a bare `portable` file beside the exe — and creating no directories) and inject a CLI-owned `ReadOnlyJsonStore` (implementing `IAtomicJsonStore`) into `AppSettingsStore` and `DeviceProfileStore`; `connect` then calls `await AppSettingsStore.LoadAsync()` and `await DeviceProfileStore.LoadAsync()` (`DeviceProfileStore.FindByFingerprint` only searches the in-memory dictionary, so a skipped `LoadAsync` silently yields no profile).
   - `ReadOnlyJsonStore` **must implement its own read path** and must **never** call or wrap `AtomicJsonStore` (which calls `BackupCorruptFile` / `File.Move` on empty or malformed files).
   - It opens files with `FileMode.Open`, `FileAccess.Read`, **`FileShare.ReadWrite | FileShare.Delete`** (C11: never blocks a concurrent GUI atomic rename), and unwraps the envelope like `AtomicJsonStore`: if `root.ValueKind == JsonValueKind.Object` and it has **both** `schemaVersion` and `data`, deserialize `data` as `T`; if `root.ValueKind == JsonValueKind.Object` and it has **only one** of `schemaVersion` or `data` (partial envelope), return `defaultFactory()`; otherwise (a plain JSON object with neither key, **or** a top-level JSON array such as an un-enveloped `List<DeviceProfile>`), deserialize `root` directly as `T`. Any null result, `JsonException`, or zero-length file returns `defaultFactory()` (with `PropertyNameCaseInsensitive = true` and `JsonStringEnumConverter`), retrying transient `IOException`/`UnauthorizedAccessException` briefly (up to 3 short retries) — always **without modifying or creating any file on disk** (C3). `WriteAsync` always throws `NotSupportedException`.
2. **Flag-level serial-config validation (exit `6`, before any discovery or port I/O)**: validate every explicitly supplied serial parameter (`BaudRateRules.IsValid` = `110`-`4,000,000`, data bits `5`-`8`, enums) so that `cserial connect COM999 --baud 10` exits `6` (invalid configuration) rather than `3` (no such port). Failure prints `error: <detail>` and exits `6`.
3. **Target resolution** (no open): normalize `<target>` with `DeviceIdentityParser.NormalizePortName` for exact port-name checks (`COMn`, `\\.\COMn`, and virtual port names such as `CNCA0`/`CNCB0`), then resolve `<target>` to a `PortDescriptor` via `IPortDiscoveryService.GetPorts()` using the match rule below; zero or ambiguous matches exit `3`. If `<target>` is `last` and `settings.json` has no `LastDeviceFingerprint`, print `error: no last device recorded in settings.json.` and exit `3` immediately (even if `--wait` is set).

   | Target form | Initial resolution | Reconnect match (§4) |
   |---|---|---|
   | `COMn` / `\\.\COMn` / exact `PortName` | `PortName` equals normalized target (case-insensitive) | `PortName` equals normalized target (case-insensitive) — a **renumbered** port is *not* a match, because the user asked for that exact name |
   | `vvvv:pppp` | exactly one port with that VID/PID | `Identity.Fingerprint` of the resolved port |
   | `last` | `LastDeviceFingerprint` equals `Identity.Fingerprint` | same fingerprint |
   | substring | exactly one port whose `FriendlyName`/`Description` contains it | `Identity.Fingerprint` of the resolved port |
   | omitted | the only present port | `Identity.Fingerprint` of the resolved port; if the list is no longer unique, keep waiting |

   `Identity.Fingerprint` is never empty (`usb:…` / `pnp:{InstanceId}` / `port:{COMn}`; `port:` is only produced for ports with no instance id), so the reconnect controller must key on the **rule above**, never on a single "targetFingerprint" for all forms.
4. **Config merge precedence**: **explicit flag > saved `DeviceProfile` for `Identity.Fingerprint` > built-in default** (`115200 8N1`, no flow). The profile contributes `BaudRate`, `DataBits`, `Parity`, `StopBits`, `FlowControl`, `Encoding`; its `ViewMode`/`Framing` are ignored. `DeviceProfile.SerialConfig` **also carries `InitialDtr`/`InitialRts`**, so the merger must **explicitly overwrite both** with the `--dtr`/`--rts` values (default `false`) — C2 must never depend on a profile omitting them.
5. **Merged-config validation (exit `6`)**: re-validate the merged configuration (a stored profile may hold out-of-range values, undefined enums, or hardware RTS/CTS flow control conflicting with explicit `--rts`) **before** any open.
6. **`--wait` / `--wait-timeout`**: when `<target>` (any target form except unrecorded `last`, which exits `3` immediately) is not currently present, **call `discovery.StartWatching()` first** (`PortSession` never starts watching because the CLI sets `AutoReconnectEnabled = false`), subscribe to `IPortDiscoveryService.PortsChanged`, and also poll `GetPorts()` every 1 s. Because `Win32PortDiscoveryService.GetPorts()` overwrites the watcher's diff baseline as a side effect, a poll landing inside the 150 ms debounce window suppresses the `PortsChanged` event for that arrival; the 1 s poll is therefore the **authoritative** resolution path and the event is only a latency optimization. Re-resolve after a 300 ms driver settle delay ([serial-quirks](../standards/serial-quirks.md)) until a unique match appears or `--wait-timeout` expires (exit `3`); ambiguous matches still exit `3` immediately. The reader / `InputRouter` runs during the wait, so `Ctrl+]` cancels with exit `3` (interactive mode has no other cancel key because C6 swallows `Ctrl+C`). Once the target is present, an initial `ConnectAsync` failing with `PortBusy` / `AccessDenied` is retried every 1 s under `--wait` (`[cserial] COM5 is in use by another program; waiting...`) until it opens or `--wait-timeout` expires (exit `4`).

---

## 4. Interactive Architecture

Selected when **stdin is a Windows console** (`GetConsoleMode(stdin)` succeeds). All console code sits behind `IConsoleDriver` so everything else is testable with a fake.

```mermaid
flowchart LR
    KB[Keyboard / terminal replies] --> RD[Reader thread\nIsBackground=true, cancel+join<=200ms]
    RD --> IR[InputRouter\nbracketed-paste strip + unconditional exit]
    IR -->|Forward chars| TXE[TxEncoder]
    TXE --> TXQ[TX channel, bounded 256\ninteractive TryWrite / stream WriteAsync]
    IR -->|Exit| SD[Shutdown]
    IR -->|Chord action| CA[Chord handler]
    TXQ --> TXP[TX pump task]
    TXP -->|SendRawAsync, catch TX errors| PS[PortSession]
    PS -->|ISessionTap.OnFrame O(1)\npipeline task + caller threads| RXQ[RX channel, bounded 1024\nDropOldest + seq/offset]
    PS -->|StateChanged / ErrorOccurred| WD[Reconnect Controller & Notices]
    RXQ --> OP[OutputPump task + 2s decoder flush]
    WD --> OP
    OP -->|RxTranscoder -> VtStreamFilter| OUT[stdout WriteText / WriteBytes]
    OP -->|notices| ERR[stderr]
    CA --> PS
    WD -.->|single-flight _reconnectGate:\nPortsChanged + 1s GetPorts / ConnectAsync| PS
```

**Threads**: (1) `main` composes, awaits shutdown, and performs bounded disconnect/drain/recorder-flush/reset/restore; (2) one dedicated reader thread (`Thread.IsBackground = true`, blocking console read with serialized `30 ms` bare-`Esc` flush support per §5.1/§5.2; on shutdown `main` signals the stop event or runs a `CancelSynchronousIo` + `Join(10 ms)` retry loop up to `200 ms` total — never blocking exit — so a blocked read cannot keep consuming the parent console's input buffer during teardown, R3-22); (3) TX pump; (4) `PortSession`'s existing read and pipeline tasks; (5) `OutputPump` (sole stdout/stderr writer — flushes pending stdout before any stderr notice, routes local `--echo`, reports upstream/local drops promptly, and drives the 2 s `RxTranscoder` idle-flush timer via `TimeProvider`); (6) `ReconnectController` timer (idle when `Connected`). The reader / `InputRouter` starts **before** target resolution so `Ctrl+]` also cancels `--wait`.

**Session wiring (zero Core change)**:
- `new PortSession(factory, discovery, new ChecksumRegistry())` (public ctor; the frame store is created internally as `RawFrameStore`)
- `session.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Text)`
- `session.Frames.SetCapacity(256, 256 * 1024)`
- `session.AutoReconnectEnabled = false` — Core's internal `ReconnectCoordinator` stays inactive; `CliSessionHost` owns the single-flight `ReconnectController` (see below) so target-form rules and double-open immunity hold by construction.
- `session.ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct)` / `session.DisconnectAsync(ct)`.
- Attach `CliRxTap` (id `cli-rx`) and optionally an `IFileRecorder` (from the injected `Func<IFileRecorder>` factory, defaulting to `static () => new FileRecorderTap()`). `ISessionTap.OnFrame(in DataFrame frame)` is **not** called on the serial read loop: RX frames arrive on `PortSession`'s pipeline task, and marker/TX frames are additionally drained **synchronously on the caller's thread** inside `ConnectAsync` / `DisconnectAsync` / `SendRawAsync` (`marker:connected:*`, `marker:disconnected`, `marker:tx_aborted:*`). `CliRxTap` therefore guards its monotonic `(chunkSeq, endByteOffset)` pair under a short `Lock` and tolerates `TryWrite` returning `false` after the RX channel is completed. For `FrameDirection.Rx` it advances `(chunkSeq, endByteOffset)` and calls `TryWrite(RxQueueItem.Data(chunkSeq, endByteOffset, frame.Payload))` (no payload copy); for `FrameDirection.Marker` whose payload starts with `marker:data_loss:` it adds the parsed byte count to an `Interlocked` upstream-loss counter and triggers a non-blocking coalesced wake signal to `OutputPump` (**never** relying on a droppable data slot, §6.4); every other frame (`marker:connected:*`, `marker:disconnected`, `marker:device_removed:*`, `marker:reconnected:*`, `marker:tx_aborted:*`, TX frames) is ignored. Taps are never detached by `ConnectAsync`/`DisconnectAsync` (only `DisposeAsync` clears them), and `DisconnectAsync` neither flushes nor stops them.
- Discovery lifecycle: `connect` calls `discovery.StartWatching()` when `--wait` or reconnect (`!noReconnect`) is enabled, and disposes the discovery service on exit.

**Initial Connect**: validate `--log` (§9) before calling `ConnectAsync(port, config, ct)`. Only this initial connect (before `_hasConnectedOnce` becomes true) uses §7's startup exit-code mapping (`PortNotFound` -> `3`, `PortBusy`/`AccessDenied` -> `4`, `InvalidConfig` -> `6`); under `--wait`, `PortBusy`/`AccessDenied` is instead retried every 1 s until the port opens or `--wait-timeout` expires (exit `4`, §3.6). On failure, stop the recorder and delete the log file **only if this run created it** (§9), print the notice, and exit. On success, print the banner notice (unless `-q`): `[cserial] COM5 connected (115200 8N1; exit: Ctrl+], cmd: Ctrl+^ ?)` (reflecting active `--escape` / `--command-key`).

**TX & Real `PortSession` Write-Path Semantics (F2)**:
- In `PortSession.cs`, only the **read loop** calls `HandleUnexpectedDisconnectAsync` (`DeviceRemoved` -> `ErrorOccurred(DeviceRemoved)` followed by `marker:disconnected` and `TransitionState(Disconnected)` when `AutoReconnectEnabled == false`; `ReadFailed`/`Timeout`/`Unknown` -> `Disconnected`). `SendRawWithResultAsync` / `SendRawAsync` **never** call `TransitionState`: on transport write failures the session stays `Connected` with a dead write path (for `DeviceRemoved`, `SerialPortStreamTransport` closes the handle so the read loop also transitions; for `WriteFailed`/`Timeout`/`Unknown` it does not). Two distinct `PortNotFound` cases must be handled:
  - **Pre-write state check** (`_disposed || State != Connected || transport is null || !IsOpen`): `SendRawAsync` and `SendBreakAsync` throw `SerialTransportException(PortNotFound)` **without** raising `ErrorOccurred`.
  - **Transport throw after `IsOpen` passed** (including a close race): **any** `SerialTransportException` from `transport.WriteAsync` raises `ErrorOccurred(ex.Kind)` first and is then rethrown. `SendBreakAsync` never raises `ErrorOccurred`.
- **Session-time `ErrorOccurred(PortNotFound)` from either path must never map to exit `3`** (only target resolution and the initial `ConnectAsync` may exit `3`): it is a disconnect race — arm `_awaitingReconnect` when reconnect is enabled (or exit `5` under `--no-reconnect`), discard the in-flight TX chunk in interactive mode (or retain it for retry in stream mode per C7b), and deduplicate the notice against the exception `TxPump` catches.
- `InputRouter` emits UTF-16 chunks; `TxEncoder` encodes them with `--encoding` (carrying surrogate pairs across reads), applies `--enter` and `--backspace` translations, and enqueues into the bounded 256-slot TX channel (`BoundedChannelFullMode.Wait`: interactive mode uses non-blocking `TryWrite`, dropping on full with a throttled `[cserial] input dropped (tx queue full)` notice at most 1/s; stream mode uses backpressured `WriteAsync` per C7b).
- `TxPump` checks `session.State == Connected` (in interactive mode, discards when not `Connected` with at most one `[cserial] input discarded (not connected)` notice per second per C7; in stream mode, awaits `Connected` or shutdown/timeout per C7b) and calls `SendRawAsync`, catching `SerialTransportException`:
  - `Kind == PortNotFound`: treat as a disconnect/reconnect race (interactive: discard + throttled `not connected` notice; stream: hold chunk for retry after reconnect/timeout per C7b). **Must never map to exit `3`** (only target resolution and initial `ConnectAsync` may exit `3`).
  - `Kind == DeviceRemoved`: in stream mode, **retain the failed chunk** for retry after reconnect (or count its bytes toward `error: <n> bytes could not be sent.` per C7b); if `--no-reconnect`, initiate shutdown with exit `5`; otherwise arm `_awaitingReconnect` (and let `ReconnectController` recover).
  - Any other `Kind` (`WriteFailed`, `Timeout`, `Unknown`): emit `error: <detail>` (deduplicated against `ErrorOccurred`), force `await session.DisconnectAsync()` (bounded 2 s), and initiate fatal shutdown with exit `1`.

**Error & State-Transition Precedence Rule (F5, M1)**:
- Because `PortSession.HandleUnexpectedDisconnectAsync` fires `ErrorOccurred(ex.Kind)` **synchronously before** `TransitionState(Disconnected)`, `CliSessionHost`'s `ErrorOccurred` handler arms `_awaitingReconnect` synchronously on `DeviceRemoved` (when reconnect is enabled) before `StateChanged(Disconnected)` arrives. Because **both** the write path (`PortSession.cs:474`) and the read loop (`PortSession.cs:951`) can raise `ErrorOccurred(DeviceRemoved)` for the same unplug, `session.AppendMarker($"marker:device_removed:{port.PortName}")` is gated by an atomic flag (`Interlocked.Exchange(ref _deviceRemovedMarkerEmitted, 1) == 0`, reset to `0` only after a subsequent `ConnectAsync` succeeds) so `marker:device_removed:*` is appended **at most once per removal**.
- When `_awaitingReconnect` is armed, `_manualReconnectInFlight` is set, or `_shutdownRequested` is set, `StateChanged` transitions (`Disconnected`/`Connecting`) and `ErrorOccurred(kind)` **must never** map to process exit codes (preventing transient `PortBusy` during reconnect retries from exiting `4`, or manual `c` chord disconnect from exiting `1`), and notices are deduplicated (one throttled notice per failed attempt, never double-printed by both `ErrorOccurred` and a caught exception).
- Outside those exempt states (i.e. normal `Connected` operation), an unexpected transition to `Disconnected` from the read loop (`ReadFailed`, `Timeout`, `Unknown`) prints `error: <detail>` and initiates shutdown with exit `1`. `ErrorOccurred(PortNotFound)` is exempt in every state (see the write-path rule above).

**Single-Flight CLI-Owned Reconnect Controller (`AutoReconnectEnabled = false`, H4, F7, L2, R3-1, R3-2, R3-3)**:
- Leaving `PortSession.AutoReconnectEnabled = true` causes two structural flaws without modifying Core: `ReconnectCoordinator` matches strictly by `Identity.Fingerprint` (violating §3's rule that an explicit `COMn` target must **not** reconnect to a renumbered port), and a second CLI controller polling alongside `ReconnectCoordinator` can race during slow opens (> 2 s, e.g. Bluetooth SPP) or coordinator backoff gaps to cause a double-open. Separately, `Win32PortDiscoveryService.GetPorts()` unconditionally overwrites the watcher's diff baseline, so any poll landing inside the `150 ms` debounce window suppresses `PortsChanged`.
- `CliSessionHost` therefore sets `session.AutoReconnectEnabled = false` and runs **one** single-flight `ReconnectController` serialized by `_reconnectGate` (`SemaphoreSlim(1, 1)`), shared with the manual `c` chord:
  - Notices: `[cserial] COM5 removed, waiting for device...`, `[cserial] reconnecting (attempt n)`, `[cserial] COM9 connected (was COM5)` (fingerprint-matched targets only; an explicit `COMn`/port-name target that renumbered keeps waiting), and every 30 s while waiting: `[cserial] still waiting for <target> (exit: Ctrl+])...`.
  - When `_awaitingReconnect` is armed (and `--no-reconnect` is not set), `ReconnectController` triggers on **both** `IPortDiscoveryService.PortsChanged` (low-latency fast path) and a `1000 ms` `GetPorts()` poll timer (authoritative path resilient to debounce baseline clobbering), applying the **§3 match rule** (`COMn`/exact port name by `PortName`, every other form by `Identity.Fingerprint`).
  - Both triggers attempt a non-blocking `_reconnectGate.Wait(0)` (so ticks and event bursts never stack). Inside `_reconnectGate`:
    1. Re-check `_awaitingReconnect && !_shutdownRequested` (if a prior attempt already reconnected, return immediately — zero double-open).
    2. Wait the `300 ms` driver settle delay (respecting `_shutdownCts`), then re-check `_awaitingReconnect && !_shutdownRequested`.
    3. Call `await session.ConnectAsync(matchedPort, config with { InitialDtr = activeDtr, InitialRts = activeRts }, ct)`. `CliRxTap` and `IFileRecorder` remain attached across `ConnectAsync`.
    4. On success, clear `_awaitingReconnect = false` and reset `_deviceRemovedMarkerEmitted = 0` inside `_reconnectGate`, reset the `--reconnect-timeout` clock, and emit the connected notice.
    5. On transient failure (`PortBusy`/`AccessDenied`/`PortNotFound`), keep `_awaitingReconnect` armed and let subsequent `1000 ms` ticks retry until connected or `--reconnect-timeout` expires (exit `5`). `InvalidConfig` is not transient and exits `6`.
  - With `--no-reconnect`, the first `DeviceRemoved` exits `5` immediately.

**Final RX Drain, Recorder Flush, Terminal Reset & Bounded Teardown on Every Exit Path (L10, F14, R3-22)**: on escape key, stream completion, error, `Ctrl+Break`, or console close, the `main` thread executes in strict order:
1. Stop accepting new input and `await session.DisconnectAsync()` bounded to `2 s` (cancels read loop, drains `PortSession`'s pipeline — delivering remaining buffered RX and `marker:disconnected` to `CliRxTap` and `IFileRecorder` — and closes the OS serial handle).
2. Complete the RX channel and let `OutputPump` drain already-queued RX chunks and flush stdout (bounded to `500 ms`).
3. Emit the terminal-state reset sequence (`ESC[0m ESC[?25h ESC[?7h ESC[r ESC[?2004l`) when stdout is a console — under every `--vt` policy.
4. If `--log` is active, `await recorder.StopAsync()` (bounded to `2 s`) to flush all queued frames (including the final RX tail and `marker:disconnected`) and print `[cserial] logged <n> bytes to <file>` to stderr.
5. Signal reader thread shutdown (`WaitForMultipleObjects` stop event or `CancelSynchronousIo` + `Join(10 ms)` loop up to `200 ms` total).
6. In `finally` — **independently of whether steps 1–5 timed out or threw** — restore saved console modes (passing `savedInputMode | ENABLE_EXTENDED_FLAGS`, idempotent), await bounded `session.DisposeAsync()` (`<= 2 s`, never an unbounded `await using` ahead of console restore because `PortSession.DisposeAsync` waits on `_lifecycleLock` without a timeout), dispose `discovery`, and terminate.

---

## 5. Console Driver & Key Handling

### 5.1 Modes (`IConsoleDriver.EnterRawMode`)

- Save: input mode, stdout output mode (when stdout is a console), and stderr output mode (when stderr is a console and modified in interactive mode).
- Input: set `ENABLE_EXTENDED_FLAGS | ENABLE_VIRTUAL_TERMINAL_INPUT`; **clear** `ENABLE_LINE_INPUT`, `ENABLE_ECHO_INPUT`, `ENABLE_PROCESSED_INPUT`, **`ENABLE_QUICK_EDIT_MODE`**, and **`ENABLE_INSERT_MODE`** (F6: prevents stray clicks in conhost from freezing stdout and causing RX drops). On restore, pass `savedInputMode | ENABLE_EXTENDED_FLAGS` so Windows actually restores `ENABLE_QUICK_EDIT_MODE` and `ENABLE_INSERT_MODE` (without `ENABLE_EXTENDED_FLAGS`, `SetConsoleMode` silently ignores both bits).
- Output: when stdout is a console, set `ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING` and **leave `DISABLE_NEWLINE_AUTO_RETURN` clear** (locked by `M13.0` Q8 so bare `LF` performs an implicit carriage return with zero staircasing; applied in **both** interactive mode and stream mode, saved/restored on exit). In **interactive mode only**, then write `CSI ? 2004 h` to **request bracketed paste from the host terminal** (Windows Terminal and VS Code honor it; conhost ignores it) — without this the host never sends `CSI 200~`/`201~` and `InputRouter`'s paste handling is dead code (R3-4); the matching `CSI ? 2004 l` is part of the C5 reset (a benign no-op in stream mode). When stderr is a console in interactive mode, enable `ENABLE_VIRTUAL_TERMINAL_PROCESSING` (saved/restored) or check whether it is already set; in stream mode (or when stdout is redirected), never modify stderr mode and emit dim ANSI styling only if `ENABLE_VIRTUAL_TERMINAL_PROCESSING` is already active on stderr (preventing raw `^[2m` on legacy conhost).
- **Code pages (R3-23, locked by `M13.0` Q2)**: the CLI **never** changes the console input or output code page. Console input returns UTF-16 directly (`ReadConsoleW`), and **every** console stdout path — including `--vt raw` on a console, `--vt safe`/`strip`, `--hex`, notices, and the C5 reset — decodes/formats to UTF-16 and writes via `WriteConsoleW` (`IConsoleDriver.WriteText(ReadOnlySpan<char>)`). Because all VT/OSC/DCS sequences are ASCII, `--vt raw` on a console still passes full-screen TUI escapes verbatim while handling split multi-byte characters cleanly and eliminating any parent-shell code-page mutation risk. Pipes and disk files always use `WriteBytes(ReadOnlySpan<byte>)` (true byte passthrough for `--vt raw --encoding utf8`, UTF-8 bytes for all decoded paths).
- **Reader (locked by `M13.0` Q9)**: one `IsBackground = true` thread running blocking `ReadConsoleW` (`char[1024]`). `ReadConsoleInputW` is rejected because in VT mode it delivers emoji surrogate pairs only on `bKeyDown == FALSE` keyup records while duplicating BMP characters on keyup.
  - A `TimeProvider` `30 ms` bare-`Esc` flush timer acquires the same per-router `Lock` as the reader thread before calling `InputRouter.FlushPending` and enqueuing to TX, guaranteeing strict `Esc`-before-next-char ordering with no concurrent `InputRouter` calls.
  - `InputRouter` also carries a dangling trailing high surrogate across input chunks so split emoji pairs forward intact.
  - On shutdown, `main` sets the stop flag, duplicates the reader thread handle, calls `CancelSynchronousIo`, and retries `Join(10 ms)` up to `200 ms` total (measured `0.44`-`0.63 ms` in Q2/Q11), then exits regardless (R3-22).
- **Non-blocking `SetConsoleCtrlHandler` & Restore (C5, F3, F13, locked by `M13.0` Q3a/Q3b)**:
  - Restore sources: `finally` in `main` (always executed independently of bounded session teardown), `SetConsoleCtrlHandler`, and `AppDomain.ProcessExit`; guarded by one atomic idempotent flag.
  - The ctrl handler runs on a console-owned thread and **must never run `await`s, `DisconnectAsync`, or synchronous `CancellationTokenSource.Cancel()`** (Q3b measured up to `8.34 ms` handler wall clock under 921600-equivalent flood due to scheduler preemption; running registered CTS callbacks inline risks breaching the `10 ms` budget). Instead the handler sets atomic `_shutdownRequested` + exit code, schedules an off-handler wake (e.g., `ThreadPool.UnsafeQueueUserWorkItem` invoking `_shutdownCts.Cancel()` off-handler), and **returns `true` immediately**:
    - In **interactive mode**: ignore `CTRL_C_EVENT` (return `true`, C6). On `CTRL_BREAK_EVENT` (confirmed delivered with `ENABLE_PROCESSED_INPUT` cleared in Q3a on both ConPTY and real conhost), set atomic `_shutdownRequested` + exit code `130`, schedule off-handler `_shutdownCts.Cancel()`, and return `true`; `main` executes the bounded disconnect, drain, terminal reset, recorder flush, and console restore.
    - In **stream mode** (§8): `CTRL_C_EVENT` and `CTRL_BREAK_EVENT` set exit code `130`, schedule off-handler `_shutdownCts.Cancel()`, and return `true`.
    - In **`ls --watch`**: `CTRL_C_EVENT` sets exit code `0`, schedule off-handler `_shutdownCts.Cancel()`, and return `true`.
    - On `CTRL_CLOSE_EVENT` / `CTRL_LOGOFF_EVENT` / `CTRL_SHUTDOWN_EVENT`: synchronously restore saved console modes (passing `ENABLE_EXTENDED_FLAGS`, fast Win32 calls), schedule off-handler `_shutdownCts.Cancel()`, and wait at most `500 ms` on a host-cleanup signal for best-effort port close before returning.
- **Handle-type inspection (`GetFileType` + `GetConsoleMode`, F12)**:
  - **Stdin is console, stdout is console**: interactive mode, VT output enabled, `--vt` defaults to `safe`.
  - **Stdin is console, stdout is not console** (e.g. `cserial connect COM5 > rx.bin` or `| tee`): interactive mode, raw input enabled, VT output mode changes and the `CSI ?2004h` request skipped (nothing can be written to the host terminal, so a paste arrives as raw keystrokes and the §5.2 raw-paste rules apply); `--vt` defaults to `safe` when stdout is `FILE_TYPE_PIPE`, `raw` when stdout is `FILE_TYPE_DISK`.
  - **Stdin is not console (`FILE_TYPE_PIPE` or `FILE_TYPE_DISK`, e.g. pipe, file, or Git Bash / mintty)**: stream mode (§8); console **input** modes are untouched (no raw input, no `CSI ?2004h`), and stderr mode is untouched; when stdout is a Windows console, enable and restore `ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING` on stdout only (so default `--vt safe` SGR/CSI output and the C5 reset render cleanly on legacy conhost). When stdin is `FILE_TYPE_PIPE` and `TERM` or `MSYSTEM` is set (plausible mintty/MSYS2 terminal, avoiding false warnings on standard PowerShell/`cmd` pipes), print a one-line stderr hint unless `-q`: `[cserial] stdin is not a Windows console; running in stream mode. Use Windows Terminal or conhost (or winpty) for interactive mode.`
- If stdin is a console but `SetConsoleMode` for VT input fails (old conhost), print `error: this console does not support virtual terminal input (Windows 10 1809+ required)` and exit `1`; the CLI never falls back to a degraded interactive mode.

### 5.2 `InputRouter` (Pure, Sequence-Aware, Unconditional Exit Outside Bracketed Paste, F1)

Input: a chunk of UTF-16 code units from one console read (plus `TimeProvider` timestamp and optional `KEY_EVENT` metadata if `M13.0` Q9 selects `ReadConsoleInputW`). Output: an ordered list of actions: `Forward(string)`, `Exit`, `Chord(char)`, `ChordCancelled`, `ShowHelp`.

1. **Bracketed paste stripping (always on)**: a streaming matcher detects `ESC [ 2 0 0 ~` (enter `InBracketedPaste`) and `ESC [ 2 0 1 ~` (leave `InBracketedPaste`), chunk-boundary safe. Both delimiters are **stripped** and never forwarded to the device. Every character inside `InBracketedPaste` (including `0x1D` and `0x1E`) is forwarded literally. The CLI requests the mode from the host itself (§5.1 `CSI ?2004h`), so Windows Terminal and VS Code always send the delimiters; conhost (and any host that ignores the request, including redirected stdout) delivers a paste as raw keystrokes, which is indistinguishable from typing — the raw-paste rules in item 2 are the fallback for that case.
   - **Partial-prefix release & bare-`Esc` flush**: a partial delimiter or VT prefix held at a chunk boundary is released the moment the next character breaks the match (the consumed prefix is **forwarded literally** — keyboard input is never silently dropped — and scanning resumes at the mismatching character). In addition, `InputRouter` exposes `HasPendingPrefix` and `FlushPending(DateTimeOffset now)` armed with a **`30 ms` disambiguation timeout** (`TimeProvider`, driven per §5.1 so `FlushPending` and chunk processing are strictly serialized): if a bare `Esc` (`0x1B`) or partial prefix receives no follow-up characters within `30 ms`, it is flushed literally as `Forward` so pressing `Esc` in `vi`, `menuconfig`, or U-Boot never stalls waiting for another keystroke.
   - **Paste-state watchdog (anti-lockout, R3-4)**: `InBracketedPaste` tracks `lastNonEscapeInputTime` (`TimeProvider`). Before processing each chunk, if `now - lastNonEscapeInputTime >= 2 s`, `InputRouter` returns to `Ground` first (so an incoming `Ctrl+]` immediately exits). Crucially, **isolated single-char `escapeKey` chunks do not refresh `lastNonEscapeInputTime`** (so frantically tapping `Ctrl+]` every 300 ms during an unterminated paste still escapes after 2 s instead of starving the watchdog). A second `CSI 200~` without an intervening `CSI 201~` also returns to `Ground`. An unterminated paste can never make `Ctrl+]` permanently ineffective.
2. **Unconditional exit-key scanning outside `InBracketedPaste` (no length/time heuristic)**: outside `InBracketedPaste`, **never** suspend exit-key detection based on chunk length or timing (real VT keys like `F5`-`F12` = 5 chars, `Ctrl+Arrow`/`Shift+Home` = 6 chars, and device-triggered `CSI 6 n` terminal replies like `ESC [ 2 4 ; 8 0 R` = 9+ chars routinely exceed 4 chars and must never swallow `Ctrl+]`). Scan the chunk sequentially with a lightweight VT key lexer:
   - Well-formed VT key/reply sequences (`CSI <params> <final>`, `SS3 <final>`) are recognized as atomic tokens: outside an armed chord they are forwarded intact and never arm a chord or suppress subsequent keys; while a chord is armed they follow the §5.3 armed-chord rules (host CPR/DSR replies `ESC[row;colR` / `ESC[0n` / `ESC[3n` forward intact without disarming the chord, whereas VT key sequences cancel the chord cleanly as a whole token without leaking tail bytes). A partial sequence held at a chunk boundary is **aborted** by the escape key or the command key (neither is a valid CSI parameter, intermediate, or final byte), so `ESC [` in one chunk followed by `Ctrl+]` in the next still exits.
   - **Escape key** (default `Ctrl+]`, `0x1D`): **unconditionally** emits `Exit` and stops immediately (any trailing characters in the same chunk, e.g. rapid `Ctrl+]` + `Enter`, are discarded and not forwarded). Even if coalesced right after `F5`, `Ctrl+Left`, or `ESC[24;80R`, `Exit` still fires.
   - **Command key** (default `Ctrl+^`, `0x1E`, unless `--command-key none`): arms a 2 s chord window (via `TimeProvider`), except when non-VT input in the current chunk **or aggregated over a `100 ms` sliding window (`TimeProvider`) reaches `>= 32` characters** (covering both single-chunk and split raw clipboard pastes on hosts without bracketed paste; exact mechanism locked by Q9), in which case `commandKey` inside that paste burst is forwarded literally without arming a chord (while `escapeKey` still exits unconditionally). The `32`-char threshold is deliberately far above any typing burst (F1 showed that a `> 4` threshold swallows real keys); a raw paste containing `0x1D` on conhost is accepted as a known, documented limitation.
   - Everything else (including `Ctrl+C` = `0x03`, `Tab`, arrows) -> `Forward`.
3. Spike `M13.0` Q9 validates this contract against both `ReadConsoleW` and `WaitForMultipleObjects` + `ReadConsoleInputW` on Windows Terminal and conhost (including the `CSI ?2004h` request, bare `Esc` `30 ms` flush, and raw-paste fallback) and locks any reader-specific refinement before `M13.1`.

### 5.3 Command-Key Chords

While a chord is armed (2 s window, automatically cancelled by the flush timer if no follow-up key arrives), the next typed key is interpreted; unknown or timed-out keys cancel the chord with a one-line notice and are **not** forwarded. Escape/command/chord keystrokes are never echoed by `--echo`.

- **Armed chord + non-character input**:
  - **VT key sequences** (`CSI` arrows/`F5`–`F12`, `SS3`, etc.): treated as an unknown chord key — cancel the chord and drop the entire token atomically so tail bytes (e.g. `[A`) never leak into the device.
  - **Host terminal probe replies** (`CSI 6n` CPR `ESC[row;colR` and `CSI 5n` DSR `ESC[0n`/`ESC[3n`): forwarded intact without cancelling the armed chord.
  - **Bracketed paste start** (`CSI 200~`): cancels the armed chord and enters `InBracketedPaste` so inner bytes (including `0x1D`) remain protected.
  - **Bare `Esc` (30 ms flush) and surrogate pairs** (intact or split across chunks): cancel the armed chord cleanly without forwarding or leaking a stray low surrogate.

| Chord (after command key) | Action |
|---|---|
| `b` | If `Connected`: `SendBreakAsync(250)` (it never raises `ErrorOccurred`; catch `PortNotFound` as `not connected`, never exit `3`); else print `[cserial] not connected` |
| `d` | If `Connected`: toggle DTR (`SetDtr`), update tracked `ActiveDtr`, **re-read `CurrentPins`** and print the state actually reported (`SetDtr` is `void` and silently no-ops when the transport is closed); else print `[cserial] not connected` |
| `r` | If not `Connected`: print `[cserial] not connected`. If `FlowControl` is `RtsCts` or `RtsCtsXonXoff`: print `[cserial] RTS is controlled by hardware flow control` (no toggle). Otherwise: toggle RTS (`SetRts`), update tracked `ActiveRts`, **re-read `CurrentPins`** and print the state actually reported |
| `c` | Acquire `_reconnectGate` and trigger an immediate reconnect attempt (arms `_awaitingReconnect` if disconnected/reconnecting, or sets `_manualReconnectInFlight`, closes and re-opens the current port with tracked explicit pins without tripping exit `1`) |
| `s` | Print status (port, config, state, RX/TX bytes from `session.Traffic`, DTR/RTS/CTS/DSR/CD/RI from `CurrentPins`) |
| `x` | Same as the escape key (`Exit`) |
| `?` | Print the key help |
| command key again | Forward the literal command-key byte to the device |

`--command-key none` disables chords (the command-key byte is always forwarded).

---

## 6. RX Path: Transcode, Sanitize, Write

### 6.1 No Framing

`ImmediatePacketFramer` emits every read chunk (at most `MaxFrameBytes`, default 4,096) as a frame; the CLI does not render from `RawFrameStore` and does not use the text framer or `AnsiSgrParser`.

### 6.2 `RxTranscoder` (Post-Decode UTF-16 With Surrogate-Pair Carry, F11, F16)

- **`--vt raw` + `--encoding utf8` on redirected (non-console) stdout**: true byte passthrough via `WriteBytes` (guarantees 100% byte-exact binary capture when stdout is redirected to a file, e.g. `cserial connect COM5 > rx.bin`).
- **All console stdout paths** (including `--vt raw`, `--vt safe`, `--vt strip` with any encoding) **and all remaining redirected combinations** (`--vt safe`/`strip` with any encoding, or `--vt raw` with `gbk`/`gb18030`/`ascii`):
  - Call `EncodingRegistry.EnsureRegistered()` and instantiate a CLI encoding with explicit **`new DecoderReplacementFallback("\uFFFD")`** for code pages `65001` (`utf8`), `936` (`gbk`), `54936` (`gb18030`), and `20127` (`ascii`), so invalid bytes (including `0x80`-`0x9F` in `utf8` or `ascii`) **uniformly** decode to `U+FFFD` (never `?` and never a C1 scalar).
  - Incomplete multi-byte sequences are held in the stateful `Decoder` across chunks and flushed with `U+FFFD` by `OutputPump` after 2 s idle (driven by `TimeProvider`, no extra thread).
  - **Surrogate-pair carry rule (F11)**: `RxTranscoder` emits UTF-16 `ReadOnlySpan<char>` chunks and **never splits a surrogate pair** across a chunk boundary — if a decoded buffer ends with a trailing high surrogate (`0xD800`-`0xDBFF`), hold that `char` and prepend it to the next chunk (or emit `U+FFFD` on 2 s idle flush / reset). Filtered UTF-16 text is written directly to a console via `WriteText` (`WriteConsoleW`, no code-page change) or re-encoded to UTF-8 bytes via `WriteBytes` when stdout is a pipe or disk file.
- **`--hex`**: formats raw bytes as hex lines (`xx xx ...`, 16 bytes/line); bypasses decoding and `VtStreamFilter` (written via `WriteText` on console or UTF-8 `WriteBytes` when redirected).
- **Unmappable TX characters**: `TxEncoder` uses `EncoderReplacementFallback("?")` for every encoding and emits a throttled `[cserial] <n> characters could not be encoded (<encoding>)` notice, so typing CJK or emoji under `--encoding ascii`/`gbk` degrades predictably instead of throwing.

### 6.3 `VtStreamFilter` (Post-Decode Streaming State Machine, F11, F16)

Operates on **decoded UTF-16 code units with explicit high-surrogate carry** (so GBK trail bytes like `0x5B` and GB18030 4-byte digits `0x30`-`0x39` are already decoded before VT scanning, UTF-8 `C2 80`-`C2 9F` arrive unambiguously as `U+0080`-`U+009F`, and supplementary-plane characters cannot break across chunks).

States: `Ground`, `Esc`, `EscSs3Drop`, `EscNfDrop`, `CsiParam`, `CsiOverflowDrain`, `StringDrop` (OSC/DCS/APC/PM/SOS), `StringDropEsc`.

| Policy | Behavior |
|---|---|
| `raw` | Pass everything unchanged. Explicit opt-in (or automatic when stdout is a disk file). |
| `safe` | **Explicit allow-list**: (1) printable characters (preserving valid surrogate pairs) and safe C0 controls `BEL` (`0x07`), `BS` (`0x08`), `HT` (`0x09`), `LF` (`0x0A`), `VT` (`0x0B`), `FF` (`0x0C`), `CR` (`0x0D`) — drops `SO`/`SI` (`0x0E`/`0x0F`) and all other C0 controls; (2) explicit 2-byte `ESC` sequences `ESC 7`, `ESC 8`, `ESC D`, `ESC E`, `ESC M` — **drops `ESC c` (RIS)**, SS3 sequences via `EscSs3Drop` (`ESC O` consuming one following final byte `0x40`-`0x7E`, so echoed `ESC O P` / `ESC O A` never leak a stray letter), all nF sequences via `EscNfDrop` (intermediates `0x20`-`0x2F` such as `ESC (`, `ESC )`, `ESC *`, `ESC +`, `ESC #`, `ESC %` consumed through first final byte `0x30`-`0x7E`, capped at 16 intermediates — covering `ESC # 8` DECALN and `ESC % G` by construction), and all other 2-byte `ESC` sequences; (3) standard CSI (**no private prefix `< = > ?` and zero intermediate bytes `0x20`-`0x2F`**, blocking sequences such as `CSI ! p` DECSTR and `CSI ... $ r`) with final bytes `@ A B C D E F G H J K L M P S T X d f m n r s u` and parameters restricted to `0`-`9` and `;` — **except**: for `m` (SGR), ITU T.416 colon subparameters (`:`, e.g. `38:2::r:g:b`, `4:3`) are also permitted; for `J`, allow only empty/`0`/`1`/`2` (**drop `CSI 3 J`** scrollback erase and any compound `J`); for `n`, allow only exact `CSI 5 n` and `CSI 6 n` **passed through a token bucket** (burst `16`, sustained `<= 30` queries/second, via `TimeProvider`; excess dropped with a throttled notice). The limit exists only to bound reply amplification (about 10 bytes per query) and must stay above device-side line editors that probe on every redraw (ESP-IDF `linenoise`): an `8`/s cap is below a fast typist's redraw rate and silently degrades device-side history and arrow keys, i.e. the primary scenario (R3-20; `M13.0` Q1/Q9 measure the real rate); **drop `CSI c`, `CSI > c`, and `CSI ... t` (XTWINOPS)**; (4) private `?` CSI allow-list: **only `h`/`l` with zero intermediate bytes where every `;`-separated parameter is non-empty and in `{7, 25}`** (cursor visibility `?25` and autowrap `?7`) — **drops compound sequences containing any disallowed param (e.g. `CSI ? 25 ; 1049 h`)**, `?1049`/`?1047`/`?47` (alternate screen), `?2004` (bracketed paste), `?1000`-`?1006`/`?1015` (mouse tracking), `?1004` (focus reporting), `?1048`, and all other `< = > ?` private CSI; (5) **drops** all OSC (`ESC ]`), DCS (`ESC P`), APC (`ESC _`), PM (`ESC ^`), SOS (`ESC X`) strings through `ST` (`ESC \` or `U+009C`, plus `BEL` for OSC) up to the `4,096`-code-unit cap, and drops all C1 controls (`U+0080`-`U+009F`). |
| `strip` | Drop every escape sequence, all C1 controls, `DEL` (`0x7F`), and all C0 controls except `CR`, `LF`, `HT`, `BS`. |

**Bounds & ECMA-48 recovery (L8)**:
- CSI buffer cap: **256** code units (accommodates long true-color SGR sequences). Dropped-string cap: **4,096** code units.
- On CSI overflow, transition to `CsiOverflowDrain` and drop until a final byte (`0x40`-`0x7E`), `ESC`, `CAN` (`0x18`), or `SUB` (`0x1A`) — never print truncated parameter digits as visible text.
- On reaching the **4,096-code-unit** cap inside `StringDrop` without a terminator, **abort back to `Ground`** (emitting no buffered string bytes) so an unterminated OSC/DCS caused by baud mismatch or line noise can never permanently black-hole subsequent device output.
- `ESC` inside `Esc`, `EscSs3Drop`, `CsiParam`, `CsiOverflowDrain`, or `EscNfDrop` aborts the current sequence and transitions to `Esc` (ECMA-48); `CAN` (`0x18`) and `SUB` (`0x1A`) cancel any in-progress sequence back to `Ground`. Any unexpected C0/C1/non-ASCII code unit outside `0x20`-`0x7E` encountered inside `Esc`, `EscSs3Drop`, `EscNfDrop`, `CsiParam`, or `CsiOverflowDrain` aborts the malformed sequence back to `Ground` (dropping the partial sequence and re-evaluating safe C0/printable characters in `Ground`, while dropping C1/unsafe C0).
- Inside `StringDrop`, `ESC` followed by `\` (`ST`) or C1 `U+009C` (`ST`) finishes the drop back to `Ground`; for OSC (`ESC ]`), `BEL` (`0x07`) also finishes the drop back to `Ground`; `ESC` followed by anything else stays in `StringDrop` (except `CAN`/`SUB` which cancel to `Ground`).
- Full-screen alternate-screen TUIs (`htop`, `vi`) require explicit `--vt raw`.

### 6.4 Backpressure & Drop Recovery (H6)

- `CliRxTap` guards its `(ChunkSeq, EndByteOffset)` pair under a short `Lock` and pushes each RX chunk into the bounded `1,024`-slot `DropOldest` RX channel. Upstream `marker:data_loss:<n>` frames do **not** rely on a droppable data slot — a `DropOldest` slot could drop the marker itself and with it the loss count (R3-21); the tap instead adds `n` to a monotonic `Interlocked` counter `upstreamLossTotal` and triggers a non-blocking coalesced wake signal to `OutputPump` so upstream loss is reported promptly even if no subsequent RX chunk arrives.
- Whenever `OutputPump` detects `item.ChunkSeq != expectedSeq` (computing exact `dropped = item.EndByteOffset - item.Payload.Length - lastEndByteOffset`; the offsets only advance for bytes the tap actually saw, so this is the exact **local** loss) **or** observes `upstreamLossTotal` advance:
  1. **Reset `RxTranscoder` decoder/surrogate state and `VtStreamFilter` state to `Ground`** (a dropped terminator can never permanently wedge `StringDrop` or corrupt subsequent output).
  2. Emit `[cserial] N bytes dropped (output too slow)` (local drop) and/or `[cserial] N bytes dropped (rx overrun)` (upstream `marker:data_loss`) to stderr before processing the new chunk.
- The serial read loop is never blocked by the CLI: `OnFrame` runs on `PortSession`'s pipeline task and is `O(1)`. Marker and TX frames are additionally delivered synchronously on `ConnectAsync` / `DisconnectAsync` / `SendRawAsync` caller threads, so `CliRxTap` is thread-safe and tolerates a completed RX channel.

---

## 7. Errors, Busy Ports & Notices

| Context / `SerialErrorKind` | Notice (stderr) | Exit |
|---|---|---|
| Target resolution / initial `ConnectAsync`: `PortNotFound` | `error: COM5 not found.` | `3` |
| Initial `ConnectAsync`: `PortBusy` / `AccessDenied` | `error: COM5 is in use by another program (another terminal, or Ching Serials). Close it and retry, or use --wait to wait until it is free.` (under `--wait`: `[cserial] COM5 is in use by another program; waiting...` every 1 s until open or `--wait-timeout`, then exit `4`) | `4` |
| Config validation / initial `ConnectAsync`: `InvalidConfig` | `error: <detail>` | `6` |
| `DeviceRemoved` (`--no-reconnect` or `--reconnect-timeout` exceeded), or stream mode unsent stdin on disconnect/timeout | `error: COM5 removed.` / `error: <n> bytes could not be sent.` | `5` |
| Session-time `ErrorOccurred(PortNotFound)` (write race, either path) | `[cserial] COM5 disconnected` (throttled, deduplicated against the caught exception) | **never `3`** — arms reconnect (`5` under `--no-reconnect`) |
| Unexempted mid-session read or write `ReadFailed` / `WriteFailed` / `Timeout` / `Unknown` | `error: <detail>` | `1` |
| Any other unexpected error | `error: <exception message>` | `1` |

Cross-process contention with the GUI is resolved by the OS exclusive open (`IPortLeaseRegistry` is in-process only), so the message above is the contract. The hint `[cserial] no data received; USB CDC devices may require --dtr (or Ctrl+^ d)` is printed once, only when the device is USB, `ActiveDtr == false`, and zero RX bytes arrive within 3 s of connect ([serial-quirks](../standards/serial-quirks.md)).

Notices go to `stderr` with dim styling (`ESC[2m ... ESC[0m`) **only when stderr is a console with `ENABLE_VIRTUAL_TERMINAL_PROCESSING` active** (plain text otherwise, preventing raw `^[2m` on legacy conhost in stream mode or redirected-stdout mode), framed by leading and trailing `CR LF`, routed through `OutputPump` after flushing stdout, and suppressed by `-q` (errors excepted).

---

## 8. Non-Interactive Stream Mode

Selected when **stdin is not a Windows console** (`GetConsoleMode(stdin)` fails: pipe, file, or Git Bash/mintty). Console **input** modes are untouched (no raw input, no `CSI ?2004h`, no escape key, no chords) and stderr mode is untouched; when stdout is a Windows console, stdout enables and restores `ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING` on exit so default `--vt safe` SGR/CSI output and the C5 reset render cleanly on legacy conhost.

- Stdin bytes are read raw (no re-encoding; `--encoding` applies to RX decoding only) and written to the bounded 256-slot TX channel using backpressured `WriteAsync` (C7b: piped scripts never silently drop commands).
- RX goes to stdout (`--vt safe` when stdout is a console or pipe, e.g. `| tee`; `--vt raw` when stdout is a disk file, e.g. `> rx.bin`).
- `CTRL_C_EVENT` / `CTRL_BREAK_EVENT` trigger non-blocking shutdown (`<= 10 ms` handler), graceful disconnect, bounded RX drain/flush, and exit `130`.
- **Termination**:
  1. Wait for stdin EOF **and** for the TX channel to drain completely (`SendRawAsync` finished for all stdin bytes) before arming the `--idle-exit` timer (default `1000 ms`). Once armed, exit `0` after `--idle-exit` ms of consecutive RX idle **while `Connected`** (paused while reconnecting so a reboot covered by `--reconnect-timeout` is not cut short by `--idle-exit`; if `--reconnect-timeout` expires first, exit `5`). If the TX channel cannot drain before `--reconnect-timeout` expires or `--no-reconnect` hits removal, print `error: <n> bytes could not be sent.` and exit `5` (or `1` on a non-`DeviceRemoved` write failure) per C7b. Note: a device that streams continuously never satisfies `--idle-exit`; pass `--duration <ms>` to bound capture.
  2. `--duration <ms>` starts when initial `ConnectAsync` succeeds (not process start, so `--wait` does not consume it); on expiry, disconnect, drain RX, and exit `0` if zero read-but-unsent stdin bytes remain in the TX pipeline (even if an idle stdin pipe has not reached EOF), or print `error: <n> bytes could not be sent.` and exit `5` if unsent bytes remain.
- `--reconnect-timeout` defaults to `30000 ms` so unattended scripts cannot hang forever.
- Example: `"version`r`n" | cserial connect COM5 --idle-exit 2000` (PowerShell pipes text using `$OutputEncoding`; document in README).

---

## 9. Recording

`--log <file>` uses `IFileRecorder` via an injected `Func<IFileRecorder>` seam (production default: `static () => new FileRecorderTap()`), passing the resolved `--encoding` (`TextEncodingKind`) to `IFileRecorder.StartAsync(path, format, encoding, ct)`. This avoids `FileRecorderTap`'s MCP-sandbox `createNew: true` DACL path (`McpFileSecurity.ApplyCurrentUserOnlyDacl`), so user-specified `--log` files work across NTFS, FAT32/exFAT USB drives, SMB shares, and WSL paths (matching GUI recording semantics) without leaving 0-byte orphan files on non-NTFS volumes.

- **Pre-connect ordering (M6)**: before calling `ConnectAsync`:
  1. If `Directory.Exists(logPath)`, print a usage error and exit `2` with zero port opens (C1).
  2. When `!overwrite`: create any missing parent directory (C3) and atomically reserve `logPath` via `File.OpenHandle(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)` (immediately disposing the handle) to eliminate the TOCTOU window before `FileMode.Create`. If `File.Exists(logPath)` or `Directory.Exists(logPath)` after an `IOException`/`UnauthorizedAccessException`, print a usage error and exit `2` with zero port opens; any other I/O/permission failure exits `1` with zero port opens.
  3. Record `createdByThisRun = !overwrite || !File.Exists(logPath)`, then call `await recorder.StartAsync(logPath, format, encoding, ct)` (`FileMode.Create` opens the freshly reserved file when `!overwrite`, or truncates an existing file immediately when `--log-overwrite` is set — a failed initial connect therefore destroys the previous content, which is the documented cost of `--log-overwrite`). Any I/O or permission error during `StartAsync` cleans up `logPath` if `createdByThisRun` and exits `1` with zero port opens.
  4. Subscribe to `recorder.ErrorOccurred` **only after `StartAsync` succeeds** so a startup failure is never double-reported.
  5. If initial `ConnectAsync` fails before `_hasConnectedOnce`, call `await recorder.StopAsync()` and delete `logPath` **only if `createdByThisRun`** (never an overwritten pre-existing file); a newly created parent directory may remain per C3.
- **Format & filtering notes (M5, F16)**: `--log` attaches directly to `PortSession` and therefore records **unfiltered** device frames (not the `--vt`-filtered stdout stream):
  - `--log-format raw` maps to `RecordingFormat.RawBinary`, which records **wire RX bytes only** (TX and Marker frames are skipped by `FileRecorderTap`).
  - `--log-format text` and `hex` include `[SYS]` lines for session markers (`marker:connected:*`, `marker:device_removed:*`, `marker:disconnected`); `text` runs Core's `AnsiSgrParser.Strip` + `EncodingRegistry.DecodeWithHexEscape(..., encoding)`, which renders undecodable bytes as literal `\xNN` escapes (not `U+FFFD`).
- `IFileRecorder.ErrorOccurred` prints a stderr notice. A disk error stops recording **permanently** (`IsRecording` stays false for the rest of the session), so the notice must read `[cserial] logging stopped: <detail>` and must never be suppressed as a duplicate. The recorder stays attached across reconnects. On exit, per Spec 04 and §4's teardown order, `session.DisconnectAsync()` drains the Core pipeline and closes the port **first**, and `await recorder.StopAsync()` (bounded `<= 2 s`) then flushes all queued frames (including the final RX tail and `marker:disconnected`) and closes the file, printing `[cserial] logged <n> bytes to <file>` (`recorder.WrittenBytes`) to stderr.

---

## 10. Exit Codes & Stream Contract

| Code | Meaning |
|---|---|
| `0` | Normal end: escape key, stream mode finished cleanly (all stdin sent), `--duration` elapsed cleanly, `ls` / `ls --watch` (`Ctrl+C`) ok, `--help`/`--version` |
| `1` | Unexpected failure (including unsupported console, `--log` open I/O/permission failure, or unexempted mid-session non-`DeviceRemoved` read/write error) |
| `2` | Usage / syntax error (unknown flag, non-numeric value, conflicting flags incl. `--hex` + explicit `--vt raw|safe|strip`, `--flow rtscts`/`rtscts-xonxoff` + `--rts`, and `--no-reconnect` + `--reconnect-timeout`, invalid CLI timer, forbidden key spec, `--log` existing directory or existing file without `--log-overwrite`, target `last` with `--no-profile`) |
| `3` | No such port / ambiguous or empty target / `last` with no recorded `LastDeviceFingerprint` / `--wait-timeout` expired before the target appeared / `--wait` cancelled with `Ctrl+]` / initial `ConnectAsync` `PortNotFound` (never a session-time TX `PortNotFound`) |
| `4` | Initial `ConnectAsync` port busy or access denied (immediate, or after `--wait-timeout` expired while the port stayed busy) |
| `5` | Device removed (`--no-reconnect`), `--reconnect-timeout` exceeded, or stream-mode unsent stdin on disconnect/timeout |
| `6` | Invalid serial configuration (out-of-range parsed `--baud`/`--data`, merged profile conflicts such as saved `rtscts`/`rtscts-xonxoff` with explicit `--rts`, or transport `InvalidConfig`) |
| `130` | `Ctrl+Break` (interactive/stream), console close, or stream-mode `Ctrl+C` |

`stdout`: primary command output only (device data or `--hex` dump in `connect`, `ls` table/JSON/`--watch` stream, `--version`/`--help` text). `stderr`: all diagnostics, notices, and errors (C8). No ANSI styling unless stderr is a console with `ENABLE_VIRTUAL_TERMINAL_PROCESSING` active.

---

## 11. Tests & Acceptance

### 11.1 Unit (`tests/ChingSerials.Cli.Tests`, AnyCPU-only, runs in `verify.ps1 -Fast`)

- **Args (F8, F9, F10)**: every option form, defaults, short flags (`-b -l -q -h`); `--wait-timeout 500` alone equals `--wait --wait-timeout 500` (valid, not a conflict); `--hex` with omitted `--vt` on disk-file stdout succeeds (does NOT conflict with implicit `--vt raw`), while `--hex` with **explicit** `--vt raw`, `--vt safe`, or `--vt strip` exits `2`; syntax errors (`--baud abc`, `--parity foo`, `--idle-exit -1`, `--duration 0`) exit `2` while parsed out-of-range serial config (`--baud 10`, `--data 9`) exits `6`; all remaining conflict pairs (`--escape == --command-key`, `--reconnect` + `--no-reconnect`, `--no-reconnect` + explicit `--reconnect-timeout`, `--flow rtscts`/`rtscts-xonxoff` + `--rts`, `ls --watch --json`, forbidden key specs, `ctrl+@`/`0x00`/`0x20`, target `last` + `--no-profile`) exit `2`; flag-level validation precedes target resolution, so `connect COM999 --baud 10` exits `6` and not `3` (R3-17).
- **KeySpec / InputRouter (F1, R3-4, R3-24)**: rapid coalesced `Ctrl+]` + `Enter` exits without forwarding `Enter`; **`Ctrl+]` typed immediately after `F5` (`ESC[15~`), `Ctrl+Left` (`ESC[1;5D`), `Shift+Home` (`ESC[1;2H`), or a synthetic `ESC[24;80R` terminal reply (both in consecutive chunks and coalesced in one chunk) always emits `Exit`**; a partial `ESC [` held at a chunk boundary followed by `Ctrl+]` in the next chunk still exits; a bare `Esc` (`0x1B`) flushes literally via `FlushPending` after `30 ms` (using a local `FakeTimeProvider` test double, no new NuGet package) without waiting for a second keystroke; `Ctrl+C` forwarded and never an escape; bracketed paste `CSI 200~ ... 0x1D ... CSI 201~` (including split across chunks) strips delimiters and forwards inner `0x1D` literally; a partial delimiter that fails to match is forwarded literally (never dropped); paste-state watchdog returns to `Ground` after `2 s` without non-escape input (repeated isolated `Ctrl+]` presses every 300 ms do **not** starve the watchdog and escape after `2 s`) and on a second `CSI 200~` without `CSI 201~`; a single `>= 32`-char non-VT chunk **and** a split paste aggregating `>= 32` non-VT chars within `100 ms` containing `Ctrl+^` forward literally without arming a chord, while **`5` printable chars + `Ctrl+^` in one chunk arms the chord**; chord arm/timeout/cancel/literal-command-key/`--command-key none`; surrogate pairs preserved; `--echo` excludes escape/command/chord keys.
- **VtStreamFilter (F11, F16, R3-20)**: table-driven `safe`/`strip`/`raw` over every class (SGR incl. ITU T.416 colon subparameters `38:2::255:0:0`/`4:3`, cursor, `CSI 0/1/2 J`, `?25 h/l`, `?7 h/l`, `CSI 5n`/`6n` allowed; `ESC c`, `SO`/`SI`, SS3 `ESC O P` / `ESC O A` incl. chunk-split variants, `ESC ( 0`, `ESC # 8`, `ESC % G`, `CSI ! p` / `CSI 1 $ r` / `CSI 2 q` intermediate-byte CSI, `CSI 3 J`, `CSI c`, `CSI > c`, `CSI ... t`, `?1049 h`, `?47 h`, `?1047 h`, `CSI ? 25 ; 1049 h` compound private bypass, `?2004 h`, `?1000`-`?1006 h`, `?1015 h`, `?1004 h`, OSC 0/8/52, DCS, APC, PM, SOS, C1 `U+0080`-`U+009F` dropped); `CSI 6n` token bucket (`16` burst, `30`/s sustained; excess dropped with notice via local `FakeTimeProvider`); sequences split at every code-unit boundary; CSI cap 256 (long true-color SGR passes; `> 256` drains to final byte without printing digits); unterminated `StringDrop` exceeding 4,096 code units aborts back to `Ground` so subsequent text renders; ECMA-48 `ESC` inside `Esc`/`EscSs3Drop`/`CsiParam`/`CsiOverflowDrain`/`EscNfDrop`, `CAN`/`SUB` cancel, unexpected C0/C1/non-ASCII inside escape states, `ESC \` / `U+009C` (`ST`) and OSC `BEL` inside `StringDrop`, `DEL` in `strip`; trailing lone high surrogate carried across chunk boundaries without corruption.
- **RxTranscoder / TxEncoder (F11, F16)**: UTF-8 `C2 9B` dropped in `safe`; lone invalid `0x9B` becomes `U+FFFD` across **all** encodings including `ascii` (never `?`, never CSI); GBK char with trail byte `0x5B` (`[`) survives `safe`/`strip` intact; 4-byte UTF-8 and 4-byte GB18030 supplementary-plane characters split at **every** byte boundary and across buffer boundaries produce intact output (zero mangled surrogates); partial flush on 2 s idle via `FakeTimeProvider`; `--vt raw --encoding utf8` true byte passthrough on redirected stdout and UTF-16 `WriteText` on console stdout; TX encode of GBK + surrogate pairs across reads; `--enter`/`--backspace` translations.
- **PortTargetResolver / ConfigMerger**: `COMn` / `\\.\COMn` / virtual `CNCA0` exact port-name normalization (`com12`, `\\.\com12`, `cnca0`), `vid:pid`, `last` (incl. empty `LastDeviceFingerprint` -> exit `3` immediately even with `--wait`), substring match, ambiguity, `--wait` / `--wait-timeout` across all target forms, precedence flag > profile > default, `InitialDtr`/`InitialRts` explicitly overwritten from `--dtr`/`--rts` even when the profile carries them (C2), `--no-profile`.
- **ReadOnlyJsonStore (H1, M4, R3-13, R3-14)**: `WriteAsync` throws `NotSupportedException`; reads unwrap the schema envelope directly without `AtomicJsonStore`, including the fallback where a plain object with **neither** `schemaVersion` nor `data` — or a bare top-level JSON array (`List<DeviceProfile>`) — is deserialized as `T`, while an object with only one of `schemaVersion`/`data` yields the default; seeding a **zero-length** and a **malformed JSON** `settings.json`/`device-profiles.json` leaves both files and the directory listing byte-identical (C3); holding a `ReadOnlyJsonStore` read open while `AtomicJsonStore.WriteAsync` writes to the same path succeeds without sharing violation (M4/C11); `DeviceProfileStore.LoadAsync()` is awaited before `FindByFingerprint` (a skipped load yields no profile); a profile whose `SerialConfig.InitialDtr`/`InitialRts` are `true` still opens with both lines low unless `--dtr`/`--rts` is given (C2); a full `connect` against `LoopbackSerialTransport` with an injected temp `IStoragePaths` leaves the data directory byte-identical.
- **CliSessionHost** (fake `IConsoleDriver`, `LoopbackSerialTransport` factory, fake discovery, fake `IFileRecorder` factory, temp `IStoragePaths`, `FakeTimeProvider`):
  - Connect -> initial transport config has `InitialDtr == false && InitialRts == false` unless `--dtr`/`--rts` (C2); `session.AutoReconnectEnabled` is `false`; RX bytes appear unframed and in order; typed bytes reach TX; final RX drain flushes queued bytes before exit (L10); console exit writes `ESC[0m ESC[?25h ESC[?7h ESC[r ESC[?2004l` before mode restore under **every** `--vt` policy (F14, C5), whereas a pipe or disk file never receives it; the fake driver records the `CSI ?2004h` request emitted by `EnterRawMode`; the reader thread is cancelled and joined within `200 ms` on exit (R3-22).
  - Input while disconnected/awaiting reconnect is discarded and never replayed in interactive mode (C7); chords `b`/`d`/`r` while not `Connected` print `not connected`; chord `r` under `RtsCts` prints hardware-flow-control notice (L1); chords `d`/`r` print the state re-read from `CurrentPins` (never a state the closed transport silently ignored).
  - Removal/arrival renumbered `COM5 -> COM9` reconnects for fingerprint-matched targets and prints notices; **fast re-enumeration with no `PortsChanged` event** recovers via the single-flight `ReconnectController` restoring explicit DTR/RTS (H4); a **`GetPorts()` poll landing inside the 150 ms debounce window** (event suppressed) still recovers on the 1 s poll (R3-1); **concurrent `PortsChanged` bursts, 1 s poll ticks, and slow opens (> 2 s `SimulatedOpenDelay`) serialize through `_reconnectGate` with zero double-open and zero duplicate `marker:connected` entries in the recorder** (R3-2, F7); **write failing with `DeviceRemoved` first followed by read-loop `DeviceRemoved` emits exactly one `marker:device_removed:*` (and one `marker:disconnected`) in the recorder**; a **`COMn` target that returns as `COM9` keeps waiting instead of connecting — even when `PortsChanged` fires** (R3-3); transient `PortBusy` during reconnect retry does **not** exit `4` (F5); manual `c` chord closes and reopens without tripping exit `1` (F5); a reconnect `ConnectAsync` rejected with `InvalidConfig` exits `6`.
  - Mid-session read error (`ReadFailed`) exits `1` (M1); **mid-session `WriteAsync` throwing `WriteFailed` forces disconnect and exits `1` rather than hanging (F2)**; **mid-session `SendRawAsync`/`SendBreakAsync` throwing `PortNotFound` on a disconnect race does NOT exit `3` (F2)**, including the transport-throw variant that also raises `ErrorOccurred(PortNotFound)` — which arms reconnect and is never mapped to `3` (R3-5); `--no-reconnect` on `DeviceRemoved` exits `5`; initial busy open exits `4`.
  - `--wait` calls `StartWatching()`, still resolves through the 1 s poll when the arrival event is swallowed, retries an initial `PortBusy` every 1 s until open or `--wait-timeout` (then exit `4`), fails immediately with exit `3` on unrecorded `last`, and `Ctrl+]` during the wait exits `3` (R3-18, R3-19).
  - Existing `--log` file (without `--log-overwrite`, checked atomically via `FileMode.CreateNew` reservation) or existing directory exits `2` with `OpenCallCount == 0` (M6); a failed initial connect deletes the log file only when this run created it (an overwritten pre-existing file is left in place, R3-15); on normal exit, `DisconnectAsync()` completes before `recorder.StopAsync()` so trailing RX frames and `marker:disconnected` are flushed; an injected fake `IFileRecorder` raising `ErrorOccurred` prints the non-throttled `logging stopped` notice (and startup `StartAsync` failure is not double-reported).
  - Output backpressure drops oldest with exact byte count **and resets `RxTranscoder` + `VtStreamFilter` from `StringDrop` back to `Ground`** so subsequent text is visible (H6); upstream `marker:data_loss` (tracked in the `Interlocked` counter + wake signal, never relying on a droppable data slot) also resets the filter and emits the notice promptly even with no trailing RX chunk, and a locally dropped marker cannot hide it (R3-21); `CliRxTap` tolerates marker frames delivered synchronously on the `DisconnectAsync` caller thread while RX is flowing and after the RX channel is completed (R3-6).
  - Stream mode drains TX before starting `--idle-exit` timer (L7), pauses `--idle-exit` while reconnecting, retains a chunk interrupted by `DeviceRemoved` or `PortNotFound` for retry after reconnect (C7b), exits `5` with `error: <n> bytes could not be sent.` when `--reconnect-timeout` expires with unsent stdin bytes (C7b/F4), and exits `0` when `--duration` expires with zero buffered unsent bytes on an open idle stdin pipe; when stdout is a console in stream mode, stdout enables and restores `ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING` while input mode and stderr mode stay untouched (no `CSI ?2004h`); `--duration` starts after initial connect; `Ctrl+C` exits `130`; pipe-stdin with `TERM`/`MSYSTEM` prints mintty fallback notice (F12); stderr without `ENABLE_VIRTUAL_TERMINAL_PROCESSING` receives plain notices (no `ESC[2m`).
  - Console modes (including QuickEdit/Insert restored with `ENABLE_EXTENDED_FLAGS`) are restored on every exit path including thrown exceptions and timed-out teardown (C5, R3-23); neither input nor output code page is ever changed.
- **Architecture guard** (M11, R3-8) — the four checks live in **two** projects because `ChingSerials.Core.Tests` references only `ChingSerials.Core`:
  1. `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`: `ChingSerials.Cli.csproj` `PackageReference`, `Reference`, and **`ProjectReference`** allow only `ChingSerials.Core` + build-time `Microsoft.Windows.CsWin32` (reject `ChingSerials.App`, `ChingSerials.Mcp*`, WinUI/WindowsAppSDK, `ModelContextProtocol*`, `Microsoft.AspNetCore*`).
  2. `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`: `ChingSerials.Core.csproj` `<InternalsVisibleTo>` items contain neither `cserial` nor `ChingSerials.Cli`.
  3. `tests/ChingSerials.Cli.Tests/`: runtime `typeof(Program).Assembly.GetReferencedAssemblies()` check on `cserial`.
  4. `tests/ChingSerials.Cli.Tests/`: `ChingSerials.Cli.Tests.deps.json` transitive-closure check for forbidden packages.

### 11.2 E2E (`tests/ChingSerials.IntegrationTests/Cli/`, com0com, skips cleanly, F18)

Reference `ChingSerials.Cli.csproj` from `ChingSerials.IntegrationTests.csproj` (because `IntegrationTests` runs before `publish\win-x64` in `verify.ps1 -Full`, mirroring `McpExecutableLocator`), copy the built CLI artifacts and runtime DLLs into an isolated temp directory containing a `portable.txt` marker file (so `StoragePaths()` targets `<temp>\data` and never touches or races the developer's live `%LOCALAPPDATA%\ChingSerials`), then launch real `cserial.exe` over a redirected stdin/stdout pair (stream mode): bytes round-trip A<->B at 115200 8N1; `--hex` (incl. disk-file output), `--encoding gbk`, `--log` content (incl. RX-only `--log-format raw`); `ls --json` lists the pair and parses; exit codes `2`/`3`/`4`/`6` on existing log / missing / occupied port / `--baud 10`; pipe stdout defaults to `--vt safe` while disk-file stdout defaults to `--vt raw` (M7); no `ChingSerials.App` process spawned and `<temp>\data` remains empty/untouched (C3/C4). (C2 DTR/RTS low-on-open is asserted in §11.1 on the fake transport and verified via the `s` chord in §11.4, since com0com does not wire DTR->DSR by default.)

### 11.3 Publish Smoke (`verify.ps1 -Full`)

`cserial.exe` (and its non-shared artifacts) exist beside `ChingSerials.App.exe` and `ChingSerials.Mcp.exe`; `cserial.deps.json`'s `ChingSerials.Core` version and the staged `ChingSerials.Core.dll` match (M8); `cserial --version` exits `0`; `cserial ls --json` exits `0` with a valid JSON array; `cserial connect COM999` exits `3` within 5 s; `cserial connect COM999 --baud 10` exits `6`; zero `ChingSerials.App` processes started.

### 11.4 Manual Matrix

_(Before release; raw-mode console behavior and the Inno installer are not automated in CI.)_

Run on both Windows Terminal and legacy conhost, on a real embedded shell (ESP-IDF console with `linenoise`, Zephyr shell, U-Boot, a Linux `getty`):

1. Tab completion, Up/Down history, Left/Right/Home/End/Delete/Insert/Backspace (`--backspace` both ways), bare `Esc` (arrives cleanly within ~30 ms in `vi`/U-Boot without needing a follow-up key), `F5`-`F12`, `Ctrl+Left`/`Right`, `Shift+Home`/`End`, `Ctrl+A/E/U/K`.
2. `Ctrl+C` interrupts a running device command (`ping`, `top`) and the CLI keeps running; `Ctrl+]` exits cleanly — including rapid `Ctrl+]` + `Enter` and `Ctrl+]` pressed immediately after `F5`, `Ctrl+Left`, or an `ESC[6n` redraw — and the parent shell prompt is restored with **no lost or duplicated keystrokes** (`echo hello`), no stray echo, bracketed paste disabled again (`CSI ?2004l`), QuickEdit restored, and unchanged console code pages.
3. Device color output (SGR), `Ctrl+L` / `clear` (`CSI 2 J`), bare `LF` formatting (no staircasing), `ESC [ 6 n` probe answered (`linenoise` enables editing, including while typing fast — the token bucket must not drop probes); exiting after device hides cursor (`?25l`), sets scroll region (`CSI 1;3 r`), and sets color restores a clean prompt (`ESC[0m ESC[?25h ESC[?7h ESC[r ESC[?2004l`) under `--vt safe` **and** `--vt raw`; full-screen alternate-screen TUIs (`htop`, `vi`) work under explicit `--vt raw` while `--vt safe` blocks OSC/scrollback-clear/mouse/alternate-screen.
4. Reset and re-enumerate (unplug/replug; rapid `< 150 ms` replug; ESP32-S3 native USB COM renumbering) -> automatic reconnect (via single-flight `ReconnectController`, zero double-open in `--log`), notices correct, `s` chord confirms DTR/RTS low unless explicitly toggled and preserved across reconnect.
5. Port occupied by the GUI -> exit `4` with the contract message; close the GUI tab and rerun succeeds.
6. `Ctrl+Break` (if delivered per Q3a) and closing the terminal window mid-session restore the parent console and release the port without hanging; click-dragging inside conhost during a 921600 flood causes zero stall/drop.
7. Bracketed paste containing `0x1D` strips `CSI 200~`/`201~` and does not exit on Windows Terminal and VS Code (the CLI requests `CSI ?2004h` itself); on conhost, which ignores the request, verify the documented raw-paste fallback (a pasted `0x1D` exits — accepted limitation); pasting a large printable block neither corrupts nor arms chords; a 921600 baud flood does not hang the console (drop notice appears, filter recovers, process stays responsive).
8. Non-ASCII & IME: UTF-8 device text (incl. 4-byte emoji/CJK), GBK device with `--encoding gbk` typed and received, and active Microsoft Pinyin IME does not break `Ctrl+]`/`Ctrl+^`/`Ctrl+C`/plain typing.
9. Host terminals: PowerShell, `cmd.exe`, Windows Terminal, VS Code integrated terminal (`ls`, `connect`, `| tee` safe default, `> rx.bin` raw default, `--hex > boot.hex`), stream mode with console stdout (`type cmds.txt | cserial connect COM5` on conhost and Windows Terminal: clean SGR rendering and clean exit reset, no raw `^[[...`), plus Git Bash/mintty displaying the documented stream-mode fallback notice, and legacy conhost stream/redirected modes showing clean stderr notices (no raw `^[2m`).
10. Inno installer (compiled locally via `ISCC.exe`, since `verify.ps1 -Release` builds only the portable ZIP): per-user install with `addtopath` ticked -> new shell resolves `cserial` and `WM_SETTINGCHANGE` was broadcast (via the `external` `SendMessageTimeoutW` declaration with 64-bit-safe `DWORD_PTR`, not `ChangesEnvironment`); all-users (`IsAdminInstallMode()`) install with `addtopath` ticked updates `HKLM` system `Path` rather than an elevated admin's `HKCU`; install with the task unticked -> PATH byte-identical and no broadcast; upgrade with `addtopath` unticked preserves existing state; silent `/SILENT /TASKS="addtopath"` applies PATH; uninstall removes only `{app}` and preserves all other `Path` entries.

---

## 12. Packaging

- **Publish staging (`scripts/verify.ps1`, M8, locked by `M13.0` Q6/Q7/Q14)**: inside the `publish\win-x64` step, **after** App publish and MCP staging, publish `ChingSerials.Cli` (`-c Release -r win-x64 --self-contained -p:Platform=x64 -p:Version=$numericVersion -p:InformationalVersion=$Version`, leaving `PublishReadyToRun` OFF — enabling R2R for CLI alone alters the staged `ChingSerials.Core.dll` SHA-256 while saving < 2 ms on `ls` p50) to a temp staging directory. Copy the CLI entry artifacts (`cserial.exe`, `cserial.dll`, `cserial.deps.json`, `cserial.runtimeconfig.json`) into `publish\win-x64`, copy any missing runtime DLLs without overwriting App/MCP files (the CLI closure adds 0 extra DLLs beyond App/MCP), and **assert version & SHA-256 parity** between `cserial.deps.json` / CLI-staged `ChingSerials.Core.dll` and `publish\win-x64\ChingSerials.Core.dll`. Then run the §11.3 smoke.
- **Inno Setup (`packaging/inno/ChingSerials.iss`, M9, F17)**: the recursive `[Files]` entry already packages the whole folder. Add an **unchecked** task `addtopath` ("Add `cserial` to PATH") implemented via Pascal Script (`CurStepChanged(ssPostInstall)` / `CurUninstallStepChanged(usPostUninstall)`):
  - Respect `IsAdminInstallMode()` (required because `ChingSerials.iss` sets `PrivilegesRequiredOverridesAllowed=dialog`): per-user installs read-modify-write `HKCU\Environment\Path`; all-users installs read-modify-write `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment\Path` so over-the-shoulder UAC elevation does not write into an administrator account's `HKCU`. Always write back with `RegWriteExpandStringValue` (any `REG_SZ` value is a valid `REG_EXPAND_SZ`, avoiding `RegQueryValueExW` type-sniffing; **never** use `uninsdeletevalue` on `Path`), and handle a missing or empty `Path` value cleanly without introducing a leading `;`.
  - Match `{app}` case-insensitively, quote-aware, and tolerant of trailing `\` and `;` (handles the space in `Ching Serials` and both `{userpf}` and `Program Files`).
  - Guard against registry/string truncation: skip with a non-fatal notice only if `Length(current) + Length(entry) + 1 > 30000` (avoid blocking developer machines with > 2047-char PATHs; log an advisory warning if `> 2047`).
  - Broadcast `WM_SETTINGCHANGE` **only** when `PATH` was actually modified (preserving C11 when the task is unchecked). `SendMessageTimeoutW` is **not** an Inno Pascal-Script built-in: declare it in `[Code]` as `function SendMessageTimeoutW(hWnd: HWND; Msg: UINT; wParam: WPARAM; lParam: string; fuFlags, uTimeout: UINT; var lpdwResult: DWORD_PTR): DWORD_PTR; external 'SendMessageTimeoutW@user32.dll stdcall';` (using `var`, not `out`, per Inno Pascal Script syntax; verify compilation with `ISCC.exe` in M13.3). Do **not** use `[Setup] ChangesEnvironment=yes`, which broadcasts on every install regardless of the task.
  - Document silent-install opt-in (`/SILENT /TASKS="addtopath"` / `/MERGETASKS="addtopath"`) in `README.md` and `packaging/README.md`, and verify via §11.4 item 10 (the installer is not compiled by `verify.ps1 -Release` or PR CI).
- **Portable ZIP**: `cserial.exe` is included automatically; users call it by path.
- **Docs**: `README.md` and `README-ZH.md` gain a CLI section (usage, escape/command keys, `--vt` console/pipe vs disk-file defaults, stream mode, Git Bash/mintty note, exit codes, PowerShell `$OutputEncoding` note). `THIRD-PARTY-NOTICES.md` is unchanged (no new package).

---

## 13. Project Layout & Seams

```text
src/ChingSerials.Cli/
  ChingSerials.Cli.csproj         # Exe, AssemblyName=cserial, Platforms=AnyCPU;x64, Core + CsWin32 only
  Program.cs                      # entry, verb dispatch, exit-code mapping
  Cli/Args/                       # ArgParser, ConnectOptions, LsOptions, KeySpec, ExitCode, CliMessages
  Cli/Targets/                    # PortTargetResolver, ConfigMerger, ReadOnlyJsonStore
  Cli/Terminal/                   # IConsoleDriver, Win32ConsoleDriver (CsWin32), InputRouter, ChordHandler
  Cli/Text/                       # RxTranscoder, TxEncoder, VtStreamFilter, HexDumpFormatter
  Cli/Host/                       # CliSessionHost, CliRxTap, ReconnectController, OutputPump, TxPump, NoticeWriter
  Cli/Commands/                   # LsCommand, ConnectCommand (interactive + stream)
  NativeMethods.txt               # CsWin32: console modes/handles/file-type/ctrl handler/ReadConsole*/WriteConsoleW/WaitForMultipleObjects
tests/ChingSerials.Cli.Tests/     # AnyCPU-only (mapped Release|x64 -> Release|Any CPU in .sln)
tests/ChingSerials.IntegrationTests/Cli/
```

Seams: `IConsoleDriver` (real Win32 vs fake; `EnterRawMode`/`EnableConsoleVtOutput`/`Restore`, `WriteText(ReadOnlySpan<char>)`, `WriteBytes(ReadOnlySpan<byte>)`, blocking `ReadInput` with serialized `30 ms` flush support, `GetFileType`/`GetConsoleMode`, stderr VT capability detection, and reader-thread cancel/join), `IStoragePaths` (real `StoragePaths` vs temp test path, F18), `IPortDiscoveryService` and `ISerialTransportFactory` (Core interfaces; fakes in tests), `Func<IFileRecorder>` (default `static () => new FileRecorderTap()`; fake in tests for disk-error and teardown-order coverage), `TimeProvider` (tested with a small local `FakeTimeProvider` in `ChingSerials.Cli.Tests` matching `Core.Tests`, with zero new NuGet packages: chord timeout, bare-`Esc` `30 ms` flush, paste-state watchdog, raw-paste `100 ms` window, `CSI 5n`/`6n` token bucket, `OutputPump` 2 s decoder idle flush, reconnect controller, idle-exit, notice throttling). `Win32ConsoleDriver` is the only file allowed to P/Invoke.

---

## 14. Normative References

- [ADR-0012](../adr/0012-cli-companion-exe-and-terminal-passthrough.md), [M13 task plan](../tasks/M13-cli.md)
- [Spec 04 Session](04-session.md) (reconnect, `SendRawAsync`, taps), [Spec 06 Storage](06-storage.md) (stores, recorder), [Spec 02 Transport](02-transport.md), [Spec 01 Discovery](01-discovery.md)
- Microsoft Learn: Console Virtual Terminal Sequences; `SetConsoleMode`; `SetConsoleCtrlHandler`; `GetFileType`

---

## 15. Spike Results (`M13.0`)

Executed 2026-12-04 on Windows 11 Pro `10.0.26300.0` (x64), .NET SDK `11.0.100`, `Microsoft.Windows.CsWin32` `0.3.183`, host console CP `936`, using three isolated throwaway probes (ConPTY + real hidden `AllocConsole` conhost; pump-free Core session/reconnect/soak; repo-inheriting build/publish/cold-start). **All 16 questions (Q1-Q16) passed GO.**

| Q | Verdict | Key Empirical Findings & Locked Contract |
|---|---|---|
| **Q1** | **GO** | All 36 VT input cases (`Backspace`, `Tab`, arrows, `Home`/`End`/`Ins`/`Del`, `F5`-`F12`, `Ctrl+Arrow`, `Shift+Home`/`End`, `Ctrl+C`/`0x03`, `Ctrl+]`/`0x1D`, `Ctrl+^`/`0x1E`, `ESC[24;80R`, bracketed paste `CSI 200~`/`201~`, CJK, emoji) arrived intact via `ReadConsoleW`. Inner `0x1D` inside paste arrives literally -> router tracks `InBracketedPaste`. |
| **Q2** | **GO** | **Locked: `WriteConsoleW` only, zero CP changes.** Input/output CP stayed `936` throughout; ASCII, SGR, CJK (`U+4E2D U+6587`), and emoji (`U+1F600` surrogate pair `D83D DE00`) reached ConPTY intact. Teardown joined in `0.63 ms` (`CancelSynchronousIo`). |
| **Q3a** | **GO** | **Locked: `Ctrl+Break` works with `ENABLE_PROCESSED_INPUT` cleared** (`0.19`-`1.03 ms` delivery on ConPTY & real conhost; no contingency needed). Note: `GenerateConsoleCtrlEvent(CTRL_C_EVENT, ...)` is a silent no-op on OS `10.0.26300`, so tests must use `CTRL_BREAK_EVENT` / injected `0x03` and real-keyboard `Ctrl+C` stays in §11.4. |
| **Q3b** | **GO** | 20/20 `CTRL_BREAK` delivered under 921600-equivalent flood; exact bit-for-bit mode restore (`0x01F7`) on normal exit, `Ctrl+Break`, exception, and `ProcessExit`. Worst-case handler wall clock reached `8.34 ms` under flood -> **locked: handler sets atomic flag only and cancels `_shutdownCts` off-handler.** |
| **Q3c** | **GO** | Clearing `ENABLE_QUICK_EDIT_MODE | ENABLE_INSERT_MODE` produced exact `0x0390`; restoring with `saved | ENABLE_EXTENDED_FLAGS` restored exact `0x01F7`. |
| **Q3d** | **GO** | C5 reset `ESC[0m ESC[?25h ESC[?7h ESC[r ESC[?2004l` succeeded cleanly via `WriteConsoleW` (`err=0`); visual verification on direct conhost/WT stays in §11.4 item 3. |
| **Q4** | **GO** | Real `Win32PortDiscoveryService.StartWatching()` (`CM_Register_Notification`) succeeded on pump-free MTA console thread in `11.56 ms`; `GetPorts()` median `1.45 ms`; clean `Dispose()`. Fingerprint reconnect `COM5 -> COM9` completed in `200.4 ms` with pins preserved; explicit `COM5` stayed waiting. |
| **Q5** | **GO** | Sustained `93.6 KiB/s` (`>= 92,160 B/s`) with 0 drops and flat heap; slow consumer produced exact 8,192,000 B accounting (`4,198,400` output + `3,993,600` local dropped); `marker:data_loss:777` woke `OutputPump` in `0.2 ms` with no trailing RX and reset `StringDrop -> Ground`; software-path echo p95 `0.02`-`0.03 ms`. |
| **Q6** | **GO** | Self-contained non-R2R warm-disk p50 / p95: `--version` `55.0 / 60.3 ms`, `ls` **`73.2 / 103.3 ms`** (budget `< 400 ms`), `connect-init` `77.3 / 82.6 ms`. **Locked: keep `PublishReadyToRun=false`** (R2R gave ~1.7 ms on `ls` p50 while breaking Core SHA parity). |
| **Q7** | **GO** | Copy-without-overwrite staging beside App+MCP required **0 extra DLLs**; staged `cserial.exe` executed `--version`/`ls`/`connect-init` cleanly with 0 `ChingSerials.App` processes; total bundle **`229.10 MiB`** (`<= 280 MB` budget). |
| **Q8** | **GO** | **Locked: leave `DISABLE_NEWLINE_AUTO_RETURN` clear (`0x0007`).** Flag clear: `"AB\nCD"` -> cursor `(2,1)` (`AB` / `CD`, no staircasing). Flag set (`0x000F`): `"AB\nCD"` -> cursor `(4,1)` (`AB` / `  CD`, staircasing). |
| **Q9** | **GO** | **Locked: `ReadConsoleW` (`char[1024]`) + duplicated-thread-handle `CancelSynchronousIo` (`Join(10 ms)` up to `200 ms`) + per-router `Lock` for `30 ms` bare-`Esc` flush + input high-surrogate carry.** `ReadConsoleInputW` rejected: VT mode delivers emoji surrogates only on keyup (`bKeyDown == FALSE`) and duplicates BMP chars on keyup. |
| **Q10** | **GO** | Active zh-CN/US HKL (`0x08040804`): matching on received `0x1D`/`0x1E` chars is layout-independent; live Microsoft Pinyin IME composition check stays in §11.4 item 8. |
| **Q11** | **GO** | After `Ctrl+]` teardown (`0.44 ms` reader join), `echo hello\r` arrived at the parent with exact 11/11 code units (0 lost, 0 duplicated). |
| **Q12** | **GO** | 20/20 rapid `< 150 ms` unplug/replug cycles (including 7 TX-time removals) reconnected (p50 `201.5 ms`, pins preserved); single `FileRecorderTap` recorded exact `21` `marker:connected`, `20` `marker:device_removed`, `21` `marker:disconnected`, with trailing RX flushed before `StopAsync`. Explicit `COM5` did not follow `COM9`. |
| **Q13** | **GO** | Repo `Directory.Build.props` (`TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild`): **0 warnings / 0 errors with zero `<NoWarn>`** and clean `dotnet format` when using `CultureInfo.InvariantCulture`, `StringComparison.Ordinal`, `await using`, and `AllowUnsafeBlocks=true` (confirmed mandatory for CsWin32 console pointers: `PInvoke002`/`CS0227`). |
| **Q14** | **GO** | Non-R2R CLI-staged `ChingSerials.Core.dll` is **byte-identical** to App-published `ChingSerials.Core.dll` (SHA-256 `010dc966...1a7c9d`, `deps.json` `ChingSerials.Core/0.0.4`, FileVersion `0.0.4.0`) and binds cleanly. Enabling CLI-only R2R changes Core SHA-256 and breaks parity -> keep R2R OFF. |
| **Q15** | **GO** | All 7 matrix rows (`a`-`g`: console/pipe/disk combinations, stream-mode console stdout enabling/restoring VT `0x0007` while keeping stdin/stderr untouched, `MSYSTEM=MINGW64` hint) matched Spec 13 §5.1/§8 defaults. |
| **Q16** | **GO** | **Q16a**: `GetPorts()` 50 ms into 150 ms debounce suppressed `PortsChanged` (`0` events); 1 s poll recovered reconnect in `949.6 ms` and `--wait` in `1000.2 ms`. **Q16b**: 10 `PortsChanged` bursts + poll ticks + manual `c` + `2.5 s` slow open + TX/RX `DeviceRemoved` race produced max concurrent `ConnectAsync = 1`, exact `2` opens (0 double-open), and exact `2` `marker:connected` / `1` `marker:device_removed` in `--log`. |
