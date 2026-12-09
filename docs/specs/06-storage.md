# Spec 06: Storage, Export & Recording Block (`ChingSerials.Core.Storage`)

- **Owned Directory**: `src/ChingSerials.Core/Storage/`
- **Related ADR**: [ADR-0004](../adr/0004-raw-first-frame-store-and-smart-framing.md), [ADR-0015](../adr/0015-microsoft-store-msix-packaging.md)

---

## 1. Scope & Non-Goals

- **Owns**:
  - **Portable Mode, MSIX Package Identity & Path Resolution** (`IStoragePaths`, `WindowsPackageIdentity`): when running inside a Microsoft Store / MSIX package (detected via `kernel32.dll` `GetCurrentPackageFullName` / `GetCurrentPackageFamilyName`, zero WinRT dependency), Portable mode is disabled and `DataDirectory` resolves directly to the physical VFS backing folder `%LocalAppData%\Packages\<PFN>\LocalCache\Local\ChingSerials` so Explorer and companion executables (`ChingSerials.App.exe`, `ChingSerials.Mcp.exe`, `cserial.exe`) all share the exact same physical path. Unpackaged builds detect `portable.txt` (or `portable`) beside the executable -> `./data/`, else `%LocalAppData%\ChingSerials\`. App-layer crash diagnostics (`ChingSerials.App/Services/CrashLogWriter.cs`, consuming `IStoragePaths.DataDirectory`) also write exclusive append-only logs under `<DataDirectory>/logs/crash.log` (rotates around 512 KiB with a single `.1` backup and per-PID fallback under multi-instance contention; `%TEMP%\ChingSerials-crash.log` fallback), while unobserved task faults are isolated to `<DataDirectory>/logs/unobserved-tasks.log`.
  - **Multi-Instance Safe JSON Persistence** (`IAtomicJsonStore`): atomic write-to-temp + replace with bounded retry so multiple open Ching Serials windows never corrupt settings.
  - **App Settings & Per-Device Profiles** (`IAppSettingsStore`, `IDeviceProfileStore`): remembers `SerialConfig`, `ReceiveViewMode`, `TextEncodingKind`, and `FramingOptions` per `DeviceIdentity.Fingerprint`.
  - **Frame Exporters** (`IFrameExporter`): exports buffered `DataFrame` snapshots to `.txt`, `.csv`, and raw `.bin`.
  - **Streaming Disk Recorder** (`IFileRecorder`, `FileRecorderTap : ISessionTap`): zero-loss asynchronous direct-to-file capture independent of `RawFrameStore` bounds.
- **Does NOT own**: File picker dialogs (owned by `App/Services/IDialogService`).

---

## 2. Public Contracts

```csharp
namespace ChingSerials.Core.Storage;

public enum StorageErrorKind : byte
{
    Unknown,
    AccessDenied,
    DiskFull,
    PathNotFound,
    IoFailure,
    InvalidFormat,
}

public sealed class StorageException : Exception
{
    public StorageErrorKind Kind { get; }
    public string? FilePath { get; }
    public StorageException(StorageErrorKind kind, string message, string? filePath = null, Exception? innerException = null);
}

public interface IStoragePaths
{
    bool IsPortableMode { get; }
    string DataDirectory { get; }
    string SettingsFilePath { get; }
    string DeviceProfilesFilePath { get; }
    string QuickCommandsFilePath { get; }
    string AutoReplyRulesFilePath { get; }
    string SendHistoryFilePath { get; }
    string SequencesFilePath { get; }          // v2.0 (M10): "sequences.json"
    string ForwardRulesFilePath { get; }       // v2.1 (M12): "forward-rules.json"
    string McpSettingsFilePath { get; }        // v2.1 (M11): "mcp.json" (owned exclusively by IMcpSettingsStore; lock file "mcp.json.lock")
    string CapturesDirectory { get; }          // v2.1 (M11): "<DataDirectory>/captures" (sandbox for MCP serial_log captures; created lazily)
    string UpdateStateFilePath { get; }        // v2.3 (M14): "update-state.json" (owned exclusively by IUpdateStateStore; runtime check/skip state)
    string ModbusConfigFilePath { get; }       // "modbus-config.json" (owned exclusively by IModbusConfigStore; last-used Modbus RTU master config)
}

public interface IAtomicJsonStore
{
    Task<T> ReadOrDefaultAsync<T>(string filePath, Func<T> defaultFactory, CancellationToken ct = default);
    Task WriteAsync<T>(string filePath, T value, CancellationToken ct = default);
}

public sealed record WindowBounds(
    int X,
    int Y,
    int Width,
    int Height,
    bool IsMaximized = false);

public sealed record AppSettings(
    string Language = "system",              // "system", "en-US", "zh-CN"
    string Theme = "system",                 // "system", "light", "dark"
    double ViewportFontSize = 13.0,
    bool ShowTimestamps = true,
    bool ParseAnsiColors = true,
    bool EnterSends = true,
    bool AutoReconnect = true,
    bool IsToolShelfOpen = false,
    string? ActiveToolPanelId = null,
    int MaxBufferedFrames = 10_000,
    string? LastDeviceFingerprint = null,
    int[]? RecentBaudRates = null,           // most-recent-first, sanitized to <= 5 valid rates
    bool ShowTxFrames = true,
    WindowBounds? MainWindowBounds = null,   // multi-monitor-clamped window bounds + maximized state
    string DefaultCenterLayout = "LogOnly",  // v2.0 (M8): seed for newly opened tabs ONLY ("LogOnly" on fresh install, "Split", "PlotOnly") — never overwrites already-open tabs via Changed
    double DefaultWaveformSplitRatio = 0.45,// v2.0 (M8): seed split ratio for newly opened tabs ONLY
    double ToolShelfWidth = 320.0,           // clamped to 240–560 DIP
    string ViewportFontFamily = "",          // empty = default "Cascadia Mono, Consolas, Courier New"; sanitized to <= 128 non-control chars
    bool AutoCheckUpdates = true,            // v2.3 (M14, Spec 14): background static-manifest update check after settings/state load + 5 s delay
    bool IncludePreReleases = false,         // v2.3 (M14, Spec 14): opt-in prerelease update channel
                                             // v2.3 (M14, Spec 14): runtime check timestamp & skipped version live in update-state.json
                                             // (IUpdateStateStore) so background checks never fire AppSettingsStore.Changed across open tabs.
                                             // v2.1 (M11, ADR-0010): NO MCP property here. MCP settings + DPAPI token live in
                                             // mcp.json (IMcpSettingsStore, Spec 12 §2.1) so no AppSettings save can roll them back.
    LineEndingKind DefaultSendLineEnding = LineEndingKind.Cr); // Seed send line ending for new/unpinned devices (matches cserial.exe & standard terminals; explicit per-device overrides live in DeviceProfile.SendLineEnding)

public sealed record DeviceProfile(
    string DeviceFingerprint,
    string LastPortName,
    string LastFriendlyName,
    SerialConfig SerialConfig,
    ReceiveViewMode ViewMode = ReceiveViewMode.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    FramingOptions? Framing = null,
    DateTimeOffset LastUsedUtc = default,
    LineEndingKind? SendLineEnding = null);  // null = inherit AppSettings.DefaultSendLineEnding (preserved until user explicitly selects a line ending for this device)

public interface IAppSettingsStore
{
    AppSettings Current { get; }
    // v2.0 (M7): broadcasts global setting updates monotonically (never delivering a stale snapshot
    // after a newer commit) on both LoadAsync and SaveAsync; subscribers must tolerate the startup LoadAsync fire.
    event EventHandler<AppSettings>? Changed;
    Task LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
    // v2.3 (M14): atomic read-modify-write under store I/O lock (re-reads latest settings.json,
    // applies updater, writes atomically) so UI preference toggles and window-close saves never clobber each other.
    Task UpdateAsync(Func<AppSettings, AppSettings> updater, CancellationToken ct = default);
}

public interface IDeviceProfileStore
{
    IReadOnlyList<DeviceProfile> GetAll();
    DeviceProfile? FindByFingerprint(string fingerprint);
    Task LoadAsync(CancellationToken ct = default);
    Task SaveProfileAsync(DeviceProfile profile, CancellationToken ct = default);
}

public enum ExportFormat : byte { PlainText, TimestampedLog, Csv, RawBinary }

public sealed record ExportOptions(
    ExportFormat Format,
    ReceiveViewMode ViewMode = ReceiveViewMode.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    bool IncludeTx = true,
    bool StripAnsi = true,
    string? ChannelAAlias = null,            // v2.0 (M9): formats ChannelId=1 as [AliasA]; non-null rejects ExportFormat.RawBinary
    string? ChannelBAlias = null);           // v2.0 (M9): formats ChannelId=2 as [AliasB]

public interface IFrameExporter
{
    Task ExportAsync(IEnumerable<DataFrame> frames, string filePath, ExportOptions options, CancellationToken ct = default);
}

public enum RecordingFormat : byte { RawBinary, TimestampedTextLog, TimestampedHexLog }

public sealed class FileRecorderErrorEventArgs : EventArgs
{
    public StorageErrorKind Kind { get; }
    public string Detail { get; }
    public string? FilePath { get; }
}

public interface IFileRecorder : ISessionTap, IAsyncDisposable
{
    bool IsRecording { get; }
    string? ActiveFilePath { get; }
    long WrittenBytes { get; }
    long WrittenFrames { get; }

    event EventHandler? StateChanged;
    event EventHandler<FileRecorderErrorEventArgs>? ErrorOccurred;

    Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding = TextEncodingKind.Utf8,
        CancellationToken ct = default);

    // v2.0 (M9): Dual-channel Bus Monitor overload (keeps CancellationToken last per CA1068).
    // When channelAAlias/channelBAlias are supplied, RecordingFormat.RawBinary throws ArgumentException
    // because unframed raw bytes lose channel boundaries irreversibly.
    Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias,
        CancellationToken ct = default);
    Task StopAsync();
}
```

---

## 3. Core Flows

### Portable Mode Resolution
- Inspect `AppContext.BaseDirectory`:
  - If `portable.txt` or `portable` exists -> `IsPortableMode = true`, `DataDirectory = Path.Combine(AppContext.BaseDirectory, "data")`.
  - Otherwise -> `IsPortableMode = false`, `DataDirectory = Path.Combine(Environment.GetFolderPath(LocalApplicationData), "ChingSerials")`.
- Ensure `DataDirectory` is created lazily on first write.

### Multi-Instance Safe Atomic JSON Write (`AtomicJsonStore`)
1. Serialize with `System.Text.Json` (indented, camelCase, enum string converters, schema version field `schemaVersion: 1`).
2. Write to unique sibling temp file: `<filePath>.<processId>.<guid>.tmp`.
3. Flush to disk (`FlushAsync`), close stream.
4. Atomically replace target via `File.Move(tmpPath, filePath, overwrite: true)` inside a short exponential backoff retry loop (up to 5 attempts, 20–160 ms) to survive concurrent readers/writers from a second Ching Serials instance.
5. Delete orphaned `.tmp` file in `finally` if move fails.

### Streaming Recorder (`FileRecorderTap`)
- Implements `ISessionTap`. When `StartAsync()` is active:
  - `OnFrame(in DataFrame frame)` performs a **non-blocking** enqueue (`Channel.Writer.TryWrite(frame)`) into an **unbounded** internal channel (`Channel.CreateUnbounded<DataFrame>`), returning in nanoseconds with zero frame loss even when slow disks, network shares, or AV scanners temporarily stall disk writes!
  - A dedicated background writer task drains the channel into a buffered `FileStream` (64 KB buffer) and flushes periodically (every 1 second or on `StopAsync()`).
  - `RawBinary` mode writes `frame.Payload` bytes verbatim (optionally RX-only by default so binary captures match the wire!).
  - `TimestampedTextLog` / `TimestampedHexLog` writes ISO-8601 millisecond timestamp + `[RX]`/`[TX]` + formatted payload.
- v2.1 (M11): `public FileRecorderTap(string tapId)` constructor; the default constructor keeps `TapId = "file-recorder"`. The MCP capture recorder uses `"mcp-capture"` so it never replaces the user's recorder (`AttachTap` replaces taps with equal Ids). Output formats are unchanged in v2.1 (`FrameOrigin` is not written).
- v2.1 (M11, ADR-0011 §2.4): `mcp.json`, `mcp.json.lock`, and `captures/` are created with a current-user-only DACL; a UNC/remote `DataDirectory` is rejected for MCP. `McpSettingsStore.UpdateAsync` uses field-level callbacks and a monotonic `Revision`; a stale whole-record write is rejected. Emergency Pause cancels the in-process server token before persisting, and a failed persist leaves the process paused.

---

## 4. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Two Ching Serials windows saving `device-profiles.json` simultaneously** | `SaveProfileAsync` re-reads latest file right before merging the single updated `DeviceProfile` and writing atomically — Window A's save for `COM3` never wipes Window B's save for `COM5`! |
| **Corrupted / truncated JSON on disk** | `ReadOrDefaultAsync` catches `JsonException`, renames bad file to `<name>.corrupt.<timestamp>`, and returns clean defaults instead of crashing on launch. |
| **Disk full / permission denied while recording** | Background writer catches `IOException`, stops recording cleanly, closes stream, and raises an error event so UI alerts the user while serial RX continues uninterrupted. |
| **App exits while recording is active** | `DisposeAsync()` completes the channel, flushes remaining buffered frames to disk, and closes the file cleanly without losing the final tail. |
| **CSV export with quotes/commas/newlines in payload** | Properly RFC-4180 escapes CSV fields (`"..."` with doubled quotes). |

---

## 5. Threading & Performance Budget

- `FileRecorderTap.OnFrame()` MUST NOT perform synchronous file I/O; execution time `< 1 µs`.
- `DeviceProfileStore` keeps cached dictionary in memory for O(1) lookup on port selection.

---

## 6. Acceptance Criteria & Unit Tests (`Core.Tests/Storage/`)

- `StoragePathsTests`: detects `portable.txt` vs non-portable path resolution; v2.1: `McpSettingsFilePath` / `CapturesDirectory` resolve under `DataDirectory` in both modes.
- `McpSettingsStoreTests` (v2.1, Spec 12 §2.1): missing `mcp.json` -> defaults without creating the file; two store instances interleaving `UpdateAsync` never lose an update; a stale in-memory snapshot can never overwrite a newer token or `IsEnabled = false`; `Revision` increments and rejects a stale whole-record write; DPAPI round-trip; undecryptable blob -> `GetBearerToken() == null`; file/lock/capture ACLs are current-user-only; pause cancels before a failed persist; `AppSettingsStore.SaveAsync` never touches `mcp.json`.
- `AtomicJsonStoreTests`: round-trip read/write, corrupt JSON backup + fallback, **4-task concurrent stress test (4 x 50 writes) producing 0 corrupt files and 0 unhandled exceptions**.
- `DeviceProfileStoreTests`: multi-device merge preserves distinct fingerprints without clobbering.
- `FrameExporterTests`: verifies `.txt`, `.log`, `.csv` (including commas/quotes/newlines), and exact `.bin` byte fidelity.
- `FileRecorderTapTests`: streams 10,000 frames at high speed, `StopAsync()` flushes 100% of bytes with zero loss; v2.1: golden-file output is byte-identical for frames with any `FrameOrigin`.
