# Spec 14: Auto-Update Subsystem & Global Menu (`ChingSerials.Core.Updates` + `ChingSerials.App`)

- **Owned Directories**:
  - Core (UI-free): `src/ChingSerials.Core/Updates/`, plus targeted additions in `src/ChingSerials.Core/Storage/` and `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`
  - App (Coordinator, Apply Host, Menu, Banner, Settings About): `src/ChingSerials.App/Services/Update*`, `src/ChingSerials.App/Services/UiDispatcher.cs`, `src/ChingSerials.App/Services/DialogService.cs`, `src/ChingSerials.App/Controls/UpdateBanner*`, `src/ChingSerials.App/Blocks/Settings/AboutSettings*`, plus targeted wiring in `App.xaml.cs`, `MainWindow.xaml/.cs`, `WorkbenchHost.xaml/.cs`, `BusMonitorHost.xaml/.cs`, `SettingsView.xaml/.cs`, `SettingsViewModel.cs`, `SettingsModels.cs`, `SettingsWindowService.cs`, and `Strings/**/Resources.resw`
  - Packaging & CI: `packaging/inno/ChingSerials.iss`, `packaging/README.md`, `.github/workflows/release.yml`, `scripts/verify.ps1`
  - Tests: `tests/ChingSerials.Core.Tests/Updates/`, `tests/ChingSerials.App.Tests/Updates/`
- **Related ADR**: [ADR-0014](../adr/0014-auto-update-and-global-menu.md), [ADR-0015](../adr/0015-microsoft-store-msix-packaging.md), [ADR-0008](../adr/0008-multi-tab-per-session-di-scope.md), [ADR-0013](../adr/0013-cli-companion-exe-and-terminal-passthrough.md)
- **Related Specs**: [Spec 06 Storage](06-storage.md), [Spec 07 UI Workbench](07-ui-workbench.md), [WinUI 3 & UX Standards](../standards/winui3-and-ux.md), [DESIGN.md](../../DESIGN.md)

---

## 1. Scope, Non-Goals & Normative Invariants

- **Owns**:
  - Static update manifest fetching (`https://zuixi.github.io/ching-serials/updates/latest.json`) with in-memory `UpdateManifest` + `ETag` / `If-None-Match` caching, SemVer 2.0 comparison, Stable/PreRelease channel selection, 24-hour background throttling, and version skipping persisted in isolated `update-state.json`.
  - Strict HTTPS + hop-by-hop redirect-validated host allow-list enforcement and streaming fail-closed SHA-256 artifact verification with throttled progress reporting, stall timeout, and cancellation.
  - Installation flavor detection (`Installed` vs. `Portable`), non-destructive same-directory sibling process pre-flight inspection, per-window `ContentDialog` ownership, safe single-shutdown Inno Setup `/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE` upgrade handoff, and Portable ZIP download-and-reveal workflow.
  - Unified Windows Terminal-style global menu in `MainWindow`'s title-bar `∨` dropdown, DI-resolved non-blocking `UpdateBanner`, and non-modal `Settings -> About & Updates` section.
  - CI pipeline generation of `updates/latest.json` on `gh-pages` in `.github/workflows/release.yml`.
- **Non-Goals**:
  - No traditional top `MenuBar` row.
  - No custom user-supplied mirror/feed URLs.
  - No external self-replacing batch/PowerShell updater script for Portable ZIPs.
  - No force-killing of sibling `ChingSerials.App`, `ChingSerials.Mcp`, or `cserial` processes.
  - No update checking or network I/O in `ChingSerials.Cli` (`cserial.exe`) or `ChingSerials.Mcp.exe` (`--headless`).
  - No new NuGet packages in `Directory.Packages.props`.

### 1.1 Hard Invariants (`U1`–`U12`)

Every invariant below is an acceptance criterion verified by automated tests or the §7.3 manual matrix:

| ID | Invariant |
|---|---|
| **`U1`** | **Zero serial / UI thread starvation**: all network I/O, disk writes, SHA-256 verification (`VerifyArtifactAsync`), registry flavor probing, and sibling process scanning run strictly off the UI thread (`ConfigureAwait(false)`, `HttpCompletionOption.ResponseHeadersRead`, `80 KiB` streaming chunks). Progress reporting MUST NOT use a UI-captured `Progress<T>`: the background loop invokes a non-capturing `IProgress<UpdateDownloadProgress>` throttled to `>= 150 ms` (except stage changes), and `UpdateCoordinator` coalesces via a single-slot `Interlocked` buffer scheduled on `IUiDispatcher.TryEnqueueLowPriority` (never running inline if uninitialized, resetting the scheduled flag if enqueue returns `false`). Every `StateChanged` broadcast runs on the UI thread, never starving `ReceiveViewport`'s 33 ms batcher or user input. |
| **`U2`** | **Strict HTTPS & hop-by-hop host/path allow-list**: manifest requests are pinned to `https://zuixi.github.io/ching-serials/updates/latest.json` (body capped at `1 MiB`); initial artifact downloads are pinned to `https://github.com/Zuixi/ching-serials/releases/download/...`; redirect hops allow only `https://` on `github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`, and `github-releases.githubusercontent.com`. `AllowAutoRedirect` is `false`; relative `Location` headers resolve against the current request URI; redirects (`301`/`302`/`303`/`307`/`308`) are followed manually up to `5` hops, rejecting HTTP downgrade, IP literals, userinfo, and non-default ports on every hop. |
| **`U3`** | **Fail-closed SHA-256 verification**: every downloadable artifact MUST carry a valid 64-hex-character SHA-256 digest and a safe bare `fileName` in `latest.json`. Downloads write to a per-download unique temp file (`<fileName>.<pid>.<guid>.download`) while feeding `IncrementalHash.CreateHash(HashAlgorithmName.SHA256)`, flush to disk before atomic promotion with bounded retry (tolerating AV locks), and re-verify via `IUpdateService.VerifyArtifactAsync` off-thread before launching an installer. On missing/malformed hash, digest mismatch, size overflow, I/O error, or cancellation, the temp or mismatched final file is deleted immediately and execution/finalization is refused. *(Trust model: protects transport/CDN/redirect integrity; does not defend against a compromised GitHub Pages origin.)* |
| **`U4`** | **Zero client-side GitHub API calls**: the client never calls `api.github.com`; all release discovery reads the static `latest.json` manifest. |
| **`U5`** | **Cold-startup & automation silence**: background auto-checks run ONLY after `IAppSettingsStore.LoadAsync()` and `IUpdateStateStore.LoadAsync()` complete plus a `5 s` delay, respect the `24 h` throttle (`UpdateState.LastUpdateCheckUtc` with future-clock sanitization), are skipped when `AutoCheckUpdates == false` or launched with `--minimized`, and swallow network/parse failures silently without writing `LastUpdateCheckUtc` or raising any banner/dialog. Successful manual checks refresh `LastUpdateCheckUtc`. (`ChingSerials.Mcp.exe --headless` does not load `ChingSerials.App` or `UpdateCoordinator`.) |
| **`U6`** | **Never interrupts active work & safe apply handoff**: background update discovery never displays a modal dialog; `UpdateBanner` is non-blocking, sits outside `ReceiveViewport`, and does not collide with tab error `InfoBar`s. Applying an installed update routes through `IUpdateApplyHost`, hosts confirmation and sibling-process dialogs on the **invoking window's `XamlRoot`** (`ContentDialogResult.None` is never treated as consent), preserves the running app cleanly if `Process.Start` fails or UAC is cancelled (`Win32Exception 1223`), and invokes `App`'s single-shutdown exit path only after launch succeeds. |
| **`U7`** | **Accurate installation flavor detection**: returns `Store` immediately when running under an MSIX / Microsoft Store package identity (`WindowsPackageIdentity.Current.IsPackaged`, suppressing external update checks/downloads per ADR-0015). Otherwise returns `Portable` if `IsPortableMode == true`. Otherwise checks Inno Setup Uninstall registry keys (`{B4B7C0A1-6D2F-4C6B-9F2A-3E8D5A1C7B90}_is1`) across both `HKCU` and `HKLM` and both `RegistryView.Registry64` and `RegistryView.Registry32` using normalized long-path directory equality. Matches `baseDirectory` -> `Installed`; registry entry exists for a *different* folder (copied install) -> `Portable`; only when no registry entry exists does an adjacent `unins*.exe` file classify as `Installed`. |
| **`U8`** | **Unattended `winget` & medium-integrity relaunch preservation**: `packaging/inno/ChingSerials.iss` adds `runasoriginaluser` to both `[Run]` entries (so per-machine installs never relaunch the GUI elevated) and guards the silent relaunch entry with `Check: ShouldLaunchAfterUpdate` (`WizardSilent()` AND `/LAUNCHAFTERUPDATE`), leaving `winget`'s `/SILENT` / `/VERYSILENT` unattended installs untouched. |
| **`U9`** | **Zero new NuGet packages**: implemented purely with .NET 11 BCL primitives and existing build-time `Microsoft.Windows.CsWin32` (`SHGetKnownFolderPath` / `QueryFullProcessImageName` / `GetFinalPathNameByHandle` as needed; tests use a hand-written `TimeProvider` subclass). `Directory.Packages.props` and `THIRD-PARTY-NOTICES.md` remain unchanged. |
| **`U10`** | **Core & CLI isolation**: `ChingSerials.Core/Updates/` has zero WinUI/WindowsAppSDK references and returns typed `UpdateErrorKind` values (no localized UI copy); `ChingSerials.Cli` makes zero network calls and does not consume `IUpdateService` (`ADR-0013` untouched). |
| **`U11`** | **Localization, theming & style guard parity**: static UI text uses `res:Res.Key` across `en-US` and `zh-CN`; dynamic text (`MenuFlyoutItem` update label, `UpdateBanner` formatted title/message) is formatted via `ILocalizationService` on both `StateChanged` and `LanguageChanged` without attaching `res:Res.Key`; Light, Dark, and High Contrast themes work live; `MainWindow.xaml` and `Controls/UpdateBanner.xaml` stay at `0` accent budget (`∨` dot is a sibling overlay `Ellipse` outside `Button.Content` using `ReconnectingStatusBrush` + dynamic tooltip); `Blocks/Settings/AboutSettingsView.xaml` registers `1` in `UiStyleGuardTests._accentBudget`. |
| **`U12`** | **Private update cache & multi-instance hygiene**: installed update artifacts cache in `%LOCALAPPDATA%\ChingSerials\Updates\` (current-user-only DACL, reparse-point check, non-UNC). `CleanupStaleCacheAsync` runs asynchronously after startup, deletes only older-version installers, stale `.download` files older than `1 hour`, and files older than `14 days`, while always skipping any active `protectedFilePath` (`ReadyToApply`) and tolerating per-file sharing violations from sibling instances. |

---

## 2. Static Update Manifest Schema & CI Publication

### 2.1 Manifest Location & JSON Schema (`updates/latest.json`)

Published at `https://zuixi.github.io/ching-serials/updates/latest.json`:

```json
{
  "schemaVersion": 1,
  "generatedAtUtc": "2026-12-06T12:00:00Z",
  "stable": {
    "version": "2.3.0",
    "tag": "v2.3.0",
    "publishedAtUtc": "2026-12-06T11:58:00Z",
    "releaseUrl": "https://github.com/Zuixi/ching-serials/releases/tag/v2.3.0",
    "notes": "## What's Changed\n- Added automatic update checks and global menu...",
    "installer": {
      "fileName": "ChingSerials-2.3.0-win-x64-setup.exe",
      "url": "https://github.com/Zuixi/ching-serials/releases/download/v2.3.0/ChingSerials-2.3.0-win-x64-setup.exe",
      "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      "sizeBytes": 42156032
    },
    "portable": {
      "fileName": "ChingSerials-2.3.0-win-x64-portable.zip",
      "url": "https://github.com/Zuixi/ching-serials/releases/download/v2.3.0/ChingSerials-2.3.0-win-x64-portable.zip",
      "sha256": "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
      "sizeBytes": 46812416
    }
  },
  "prerelease": null
}
```

Parsing & validation rules (`UpdateManifestParser`):
- Response stream read with `ResponseHeadersRead` and capped at `MaxManifestBytes` (`1 MiB`) before parsing; tolerates optional UTF-8 BOM.
- `schemaVersion` MUST equal `1`; unknown schema versions fail with `UpdateErrorKind.InvalidManifest`.
- `stable` and `prerelease` are nullable objects; both `null` is valid (resolves to `UpToDate`).
- `notes` is capped at `16 KiB` UTF-8 bytes on a valid code-point boundary (truncated cleanly with `...` by CI and clamped defensively by the parser).
- `sha256` MUST match `^[0-9a-fA-F]{64}$` (normalized to lowercase).
- `sizeBytes` MUST be `> 0` and `<= MaxArtifactBytes` (`512 MiB`).
- `fileName` validation: `Path.GetFileName(name) == name`, not rooted, length `<= 128`, no control chars or forbidden Windows path chars (`:`, `*`, `?`, `"`, `<`, `>`, `|`, `/`, `\`), no `..`, no trailing dot/space, not a Windows reserved device name (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`, with or without extension), and case-insensitively ends in `.exe` (installer) or `.zip` (portable).
- Artifact `url` and `releaseUrl` are validated against `UpdateHostPolicy` at **parse time** as well as at download/open time.

### 2.2 CI Generation Rules (`.github/workflows/release.yml`)

1. **`package-win-x64` updates**:
   - Export job outputs: `value`, `tag`, `prerelease`, and `artifact_name` (and parse prerelease from the segment **before** `+` so `v2.3.0+build-1` is not misclassified as prerelease).
   - Add `overwrite: true` on `actions/upload-artifact@v4` so workflow re-runs on the same tag succeed cleanly.
   - Generate real changelog notes (via GitHub REST `repos/{owner}/{repo}/releases/generate-notes` with `GITHUB_TOKEN`, falling back cleanly if unavailable), store the changelog notes into an uploaded artifact file (`dist/RELEASE_NOTES.md`), and combine those generated notes with the Downloads/SmartScreen/SHA-256 template into `softprops/action-gh-release`'s `body` (so `generate_release_notes` is never silently ignored by `body`).
2. **New job `publish-update-manifest`**:
   - Runs ONLY on tags: `if: startsWith(github.ref, 'refs/tags/v')`, `needs: package-win-x64`, `runs-on: ubuntu-latest`, job-level `permissions: { contents: write }`, and `concurrency: { group: update-manifest, cancel-in-progress: false }`.
   - Downloads the exact named artifact (`needs.package-win-x64.outputs.artifact_name`) containing the `.zip`, `-setup.exe`, `SHA256SUMS.txt`, and `RELEASE_NOTES.md`.
   - Parses `SHA256SUMS.txt` tolerating CRLF and optional GNU `*filename` prefix; fails the job if either artifact file or its valid 64-hex hash is missing; URL-encodes tag and filenames (`EscapeDataString`) when building download URLs.
   - Uses a dedicated working directory for `gh-pages`:
     - Probes `git ls-remote --exit-code origin gh-pages`.
     - If `gh-pages` exists: clones/fetches `gh-pages` into a separate directory and reads existing `updates/latest.json`.
     - If `gh-pages` does not exist yet: initializes a clean orphan branch (`git init` + `git checkout --orphan gh-pages` with zero repo files) and writes `.nojekyll`.
     - Configures `git config user.name "github-actions[bot]"` and `git config user.email "41898282+github-actions[bot]@users.noreply.github.com"`.
   - Applies SemVer 2.0 slot rules (using an explicit SemVer comparator — never `[version]` or lexicographical string compare):
     - If `prerelease == 'true'`: updates `prerelease` slot ONLY if existing `prerelease` is `null` or `newVersion >= existingPreRelease` (never downgrading a newer prerelease); preserves `stable` unchanged.
     - If `prerelease != 'true'`: updates `stable` slot ONLY if existing `stable` is `null` or `newVersion >= existingStable` (protecting against backport tags overwriting a newer major/minor); if `stable` is updated and existing `prerelease <= newStable`, clears `prerelease` to `null` (otherwise preserves a newer active prerelease such as `v2.4.0-rc.1`).
   - Serializes deterministic UTF-8 **without BOM** (`[ordered]@{}` + `ConvertTo-Json -Depth 10` in PowerShell or `jq`/`python3`/`node` JSON serializer) and verifies round-trip parsing of both `installer.sha256` and `portable.sha256` before committing.
   - Skips committing if `updates/latest.json` content is unchanged; otherwise commits and pushes with a bounded `git pull --rebase` retry loop (up to 3 attempts).

### 2.3 Channel Selection & Version Precedence (`SemanticVersion`)

- Parses `[vV]?<major>.<minor>.<patch>(-<prerelease>)?(+<buildMetadata>)?`, plus a 4-part fallback (`TryParseAssemblyVersion`) that maps `System.Version(major, minor, build, revision)` (e.g. `0.0.5.0`) to `SemanticVersion(major, minor, build)` when `AssemblyInformationalVersionAttribute` is absent.
- Strips `+buildMetadata` for precedence (`2.2.0+abc1234 == 2.2.0`).
- Prerelease has lower precedence than the matching normal version (`2.3.0-alpha.1 < 2.3.0-rc.1 < 2.3.0`).
- Numeric prerelease identifiers reject leading zeros (except `"0"`) and compare by length-then-lexicographical ASCII digits (never overflowing 32-bit `int`); alphanumeric identifiers compare lexicographically ASCII.
- **Candidate selection**:
  - `IncludePreReleases == false`: candidate = `manifest.Stable`.
  - `IncludePreReleases == true`: candidate = `max(manifest.Stable, manifest.PreRelease)` by `SemanticVersion` (ignoring `null` slots).
  - An update is available iff `candidate != null && candidate.Version > currentVersion`.

---

## 3. Public Core Contracts (`ChingSerials.Core.Updates` & `ChingSerials.Core.Storage`)

All update domain types live in `src/ChingSerials.Core/Updates/` with zero UI dependencies.

```csharp
namespace ChingSerials.Core.Updates;

public readonly record struct SemanticVersion(
    int Major,
    int Minor,
    int Patch,
    string? PreRelease = null) : IComparable<SemanticVersion>
{
    public bool IsPreRelease => !string.IsNullOrEmpty(PreRelease);
    public static bool TryParse(string? raw, out SemanticVersion version);
    public static bool TryParseAssemblyVersion(string? informationalVersion, Version? assemblyVersion, out SemanticVersion version);
    public int CompareTo(SemanticVersion other);
    public override string ToString(); // e.g. "2.3.0" or "2.3.0-rc.1"
}

public enum InstallationFlavor : byte
{
    Portable = 0,
    Installed = 1,
    Store = 2,
}

public enum UpdateCheckTrigger : byte
{
    Automatic = 0,
    Manual = 1,
}

public enum UpdateCheckStatus : byte
{
    UpToDate = 0,
    UpdateAvailable = 1,
    Skipped = 2,      // Automatic check found newer version matching SkippedUpdateVersion
    Throttled = 3,    // Automatic check skipped because LastUpdateCheckUtc is within ThrottleInterval
    Disabled = 4,     // Automatic check skipped because AutoCheckUpdates == false
    Failed = 5,
}

public enum UpdateErrorKind : byte
{
    None = 0,
    Network = 1,
    Timeout = 2,
    HttpError = 3,
    InvalidManifest = 4,
    UntrustedHost = 5,
    ArtifactUnavailable = 6,
    SizeLimitExceeded = 7,
    HashMismatch = 8,
    IoError = 9,
    Cancelled = 10,
}

public enum UpdateDownloadStage : byte
{
    Connecting = 0,
    Downloading = 1,
    Verifying = 2,
    Completed = 3,
    Cancelled = 4,
    Failed = 5,
}

public sealed record UpdateArtifact(
    string FileName,
    Uri DownloadUri,
    string Sha256,
    long SizeBytes);

public sealed record UpdateReleaseInfo(
    SemanticVersion Version,
    string Tag,
    DateTimeOffset PublishedAtUtc,
    Uri ReleasePageUri,
    string ReleaseNotes,
    bool IsPreRelease,
    UpdateArtifact? Installer,
    UpdateArtifact? Portable);

public sealed record UpdateManifest(
    int SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    UpdateReleaseInfo? Stable,
    UpdateReleaseInfo? PreRelease)
{
    public UpdateReleaseInfo? SelectCandidate(bool includePreReleases);
}

public sealed record UpdateCheckRequest(
    SemanticVersion CurrentVersion,
    bool IncludePreReleases,
    string? SkippedVersion,
    UpdateCheckTrigger Trigger,
    DateTimeOffset? LastCheckUtc,
    bool AutoCheckEnabled,
    string? InMemoryETag = null,
    UpdateManifest? InMemoryManifest = null);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    SemanticVersion CurrentVersion,
    UpdateReleaseInfo? AvailableRelease = null,
    UpdateManifest? Manifest = null,
    string? ResponseETag = null,
    bool WasNotModified = false,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null); // Diagnostics/logging only; UI localizes from ErrorKind

public sealed record UpdateDownloadProgress(
    UpdateDownloadStage Stage,
    long DownloadedBytes,
    long? TotalBytes,
    double BytesPerSecond,
    double? Percent); // null while indeterminate (Connecting / unknown total / Verifying)

public sealed record UpdateDownloadResult(
    bool Succeeded,
    bool WasCancelled,
    string? LocalFilePath,
    string? VerifiedSha256,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null); // Diagnostics/logging only

public sealed record SiblingProcessInfo(
    int ProcessId,
    string ProcessName,
    string ExecutablePath);

public sealed record SiblingProcessScanResult(
    IReadOnlyList<SiblingProcessInfo> RunningSiblings,
    int UninspectableProcessCount = 0); // e.g. elevated processes where path lookup failed cleanly

public sealed record UpdateState(
    DateTimeOffset? LastUpdateCheckUtc = null,
    string? SkippedUpdateVersion = null);

public interface IUpdateStateStore
{
    UpdateState Current { get; }
    Task LoadAsync(CancellationToken ct = default);
    Task UpdateAsync(Func<UpdateState, UpdateState> updater, CancellationToken ct = default);
}

public sealed record UpdateServiceOptions
{
    public TimeSpan AutoCheckThrottleInterval { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan ManifestRequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan DownloadStallTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ProgressReportInterval { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan StaleDownloadAge { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan StaleArtifactAge { get; init; } = TimeSpan.FromDays(14);
    public int MaxRedirects { get; init; } = 5;
    public long MaxManifestBytes { get; init; } = 1L * 1024 * 1024;
    public long MaxArtifactBytes { get; init; } = 512L * 1024 * 1024;
    public int StreamBufferBytes { get; init; } = 81_920; // 80 KiB
}

public interface IUpdateService : IDisposable
{
    Task<UpdateCheckResult> CheckForUpdatesAsync(
        UpdateCheckRequest request,
        CancellationToken ct = default);

    Task<UpdateDownloadResult> DownloadArtifactAsync(
        UpdateArtifact artifact,
        string destinationFilePath,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);

    Task<bool> VerifyArtifactAsync(
        string filePath,
        string expectedSha256,
        bool deleteOnMismatch = true,
        CancellationToken ct = default);

    Task CleanupStaleCacheAsync(
        string cacheDirectory,
        SemanticVersion currentVersion,
        string? protectedFilePath = null,
        CancellationToken ct = default);
}

public interface IInstallationFlavorDetector
{
    InstallationFlavor Detect(string baseDirectory, bool isPortableMode);
}

public interface ISiblingProcessInspector
{
    SiblingProcessScanResult FindRunningInDirectory(string baseDirectory, int currentProcessId);
}
```

### 3.1 Storage Split & Atomic Read-Modify-Write (Cross-Reference [Spec 06](06-storage.md))

- **`AppSettings` (2 user preference fields)**:
  - `bool AutoCheckUpdates = true`
  - `bool IncludePreReleases = false`
- **`IAppSettingsStore.UpdateAsync(Func<AppSettings, AppSettings> updater, CancellationToken ct = default)`**:
  - Acquires the store's `_ioLock`, re-reads the latest `settings.json` via `IAtomicJsonStore`, applies `updater`, writes atomically, updates `Current`, and broadcasts `Changed`.
  - `MainWindow.ShutdownGracefullyAsync`, `SettingsViewModel`, and `AboutSettingsViewModel` use `UpdateAsync` so window bounds, theme/font edits, and update toggles never clobber one another across single or multiple instances.
- **`IUpdateStateStore` (`<DataDirectory>/update-state.json`)**:
  - Stores runtime update bookkeeping (`LastUpdateCheckUtc`, `SkippedUpdateVersion`) via `IAtomicJsonStore` with locked read-modify-write `UpdateAsync`.
  - Sanitizes `SkippedUpdateVersion` via `SemanticVersion.TryParse` and clamps `LastUpdateCheckUtc` (resets values `> now + 1 day` or `< 2020-01-01` to `null`; negative `now - lastCheck` is treated as due).
  - Never fires `IAppSettingsStore.Changed`, so background update checks cause zero ripple across open serial tabs.

### 3.2 Host/Path Policy (`UpdateHostPolicy`) & HTTP Ownership

```csharp
public static class UpdateHostPolicy
{
    public static readonly Uri ManifestUri = new("https://zuixi.github.io/ching-serials/updates/latest.json");
    public static readonly Uri ReleasesPageUri = new("https://github.com/Zuixi/ching-serials/releases");
    public static readonly Uri DocsPageUri = new("https://github.com/Zuixi/ching-serials#readme");
    public static readonly Uri IssuesPageUri = new("https://github.com/Zuixi/ching-serials/issues");

    public static bool IsAllowedManifestUri(Uri? uri);
    public static bool IsAllowedInitialArtifactUri(Uri? uri);
    public static bool IsAllowedRedirectArtifactUri(Uri? uri);
    public static bool IsAllowedReleasePageUri(Uri? uri);
    public static bool IsSafeArtifactFileName(string? fileName, string requiredExtension);
}
```

Rules:
- Security-critical URIs and host allow-lists are compile-time constants inside `UpdateHostPolicy` (not mutable DI options).
- Rejects `null`, relative URIs, non-`https` schemes, embedded `UserInfo`, non-default ports (`!uri.IsDefaultPort`), and IP literals (`uri.HostNameType != UriHostNameType.Dns`).
- `IsAllowedManifestUri`: exact host `zuixi.github.io` and exact path `/ching-serials/updates/latest.json` (ordinal-ignore-case).
- `IsAllowedInitialArtifactUri`: exact host `github.com` and path starting with `/Zuixi/ching-serials/releases/download/` (ordinal-ignore-case).
- `IsAllowedRedirectArtifactUri`: exact host `github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`, or `github-releases.githubusercontent.com`.
- `IsAllowedReleasePageUri`: exact host `github.com` and path starting with `/Zuixi/ching-serials/` (ordinal-ignore-case).
- **DI & `HttpClient` ownership**:
  - `CoreServiceCollectionExtensions` registers `TimeProvider.System` (if not already registered), `UpdateServiceOptions`, `IUpdateStateStore` (`UpdateStateStore`), `IInstallationFlavorDetector`, `ISiblingProcessInspector`, and `IUpdateService` (`UpdateService`) as Root Singletons so `ValidateOnBuild = true` / `ValidateScopes = true` always succeed.
  - Production `UpdateService` constructor creates and owns one `SocketsHttpHandler` (`AllowAutoRedirect = false`, `UseProxy = true`, `PooledConnectionLifetime = TimeSpan.FromMinutes(5)`) + `HttpClient` (`Timeout = Timeout.InfiniteTimeSpan`, stable `User-Agent: ChingSerials/<ver>`, `Accept: application/json`), disposing them in `Dispose()`.
  - An `internal` / test constructor accepts `(HttpMessageHandler handler, bool disposeHandler, TimeProvider timeProvider, UpdateServiceOptions options)` so unit tests inject a fake handler without disposing test-owned handlers and without bypassing `UpdateHostPolicy`.
  - Per-request timeouts use linked `CancellationTokenSource` instances (`ManifestRequestTimeout` for manifest fetch; resettable per-read `DownloadStallTimeout` for streaming body reads), distinguishing user cancellation (`ct.IsCancellationRequested` -> `UpdateErrorKind.Cancelled`) from timeout (`UpdateErrorKind.Timeout`).

### 3.3 In-Memory `ETag` / `304 Not Modified` Rule

- `CheckForUpdatesAsync` attaches `If-None-Match` ONLY when **both** `request.InMemoryManifest is not null` AND `request.InMemoryETag` matches RFC 9110 ETag syntax (`^(W/)?"[\x21\x23-\x7E]*"$`, `<= 128` chars, added safely via `TryAddWithoutValidation`).
- If the server returns `304 Not Modified`, `UpdateService` re-evaluates `request.InMemoryManifest` against the current `request.IncludePreReleases`, `request.CurrentVersion`, and `request.SkippedVersion`, returning `WasNotModified = true` with the freshly evaluated `UpdateCheckStatus` and `AvailableRelease` (never returning an empty release when an update is still available, and naturally supporting `IncludePreReleases` toggles without dropping data).
- On a fresh process launch (`InMemoryManifest == null`), `If-None-Match` is omitted so the full `200 OK` manifest is always retrieved once.

---

## 4. App Layer Contracts, Threading & UI Specifications

### 4.1 `IUpdateCoordinator`, `IUpdateApplyHost` & `IUiDispatcher` Extensions

```csharp
namespace ChingSerials.App.Services;

// Addition to IUiDispatcher (src/ChingSerials.App/Services/UiDispatcher.cs):
// bool TryEnqueueLowPriority(Action action);
// - Returns false without executing inline when DispatcherQueue is not initialized or shutting down.

// Addition to IDialogService (src/ChingSerials.App/Services/DialogService.cs):
// Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog, XamlRoot? targetXamlRoot);
// - Uses targetXamlRoot when supplied (e.g. SettingsWindow), falling back to MainWindow.Content.XamlRoot.
// - Never treats ContentDialogResult.None as user confirmation.

public enum UpdateUiStatus : byte
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    UpdateAvailable = 3,
    Downloading = 4,
    Verifying = 5,
    ReadyToApply = 6,
    Error = 7,
}

public enum UpdateApplyStatus : byte
{
    Launched = 0,
    CancelledByUser = 1,
    BlockedBySiblingProcesses = 2,
    VerificationFailed = 3,
    LaunchFailedOrCancelled = 4,
    AlreadyInProgress = 5,
}

public sealed record UpdateApplyOutcome(
    UpdateApplyStatus Status,
    IReadOnlyList<SiblingProcessInfo>? BlockingSiblings = null,
    int UninspectableProcessCount = 0,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null);

public interface IUpdateApplyHost
{
    Task<bool> ConfirmCloseForUpdateAsync(XamlRoot? dialogHostRoot);
    Task<bool> PrepareForInstallerLaunchAsync(); // Stops open ports/recordings/MCP & flushes settings without exiting yet
    Task CompleteUpdateExitAsync();              // Sets single-shutdown guard, disposes DI provider once, closes windows & exits
}

public sealed record UpdateUiState(
    UpdateUiStatus Status,
    SemanticVersion CurrentVersion,
    InstallationFlavor Flavor,
    UpdateReleaseInfo? AvailableRelease = null,
    UpdateDownloadProgress? DownloadProgress = null,
    string? DownloadedFilePath = null,
    DateTimeOffset? LastCheckedUtc = null,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null,
    bool IsBannerVisible = false,
    bool IsApplying = false);

public interface IUpdateCoordinator : IAsyncDisposable
{
    UpdateUiState CurrentState { get; }
    event EventHandler<UpdateUiState>? StateChanged;

    void ScheduleStartupCheckIfEligible(bool isMinimizedLaunch);
    Task CheckForUpdatesAsync(UpdateCheckTrigger trigger, CancellationToken ct = default);
    Task StartDownloadAsync();
    void CancelDownload();
    Task SkipAvailableVersionAsync();
    void DismissBannerForSession();
    Task<UpdateApplyOutcome> ApplyDownloadedUpdateAsync(XamlRoot? dialogHostRoot);
    void RevealDownloadedFile();
    void OpenReleasePageInBrowser();
}
```

### 4.2 Zero-Interference Progress & State Marshaling Contract (`U1`)

```text
[Background ThreadPool]
  HttpClient stream (80 KiB buffer, ConfigureAwait(false))
    -> FileStream.WriteAsync + IncrementalHash.AppendData
    -> Background throttle: emit only when (elapsed >= 150 ms) OR (stage changed)
    -> Non-capturing SynchronousProgress<UpdateDownloadProgress> (NO Progress<T>!)
    -> UpdateCoordinator.OnBackgroundProgress(progress):
         1. Interlocked.Exchange(ref _pendingProgress, progress)
         2. If Interlocked.CompareExchange(ref _progressDrainScheduled, 1, 0) == 0:
              if (!_dispatcher.TryEnqueueLowPriority(DrainPendingProgress))
                  Interlocked.Exchange(ref _progressDrainScheduled, 0)

[UI Thread (DispatcherQueuePriority.Low)]
  DrainPendingProgress():
    1. If disposed -> return
    2. snapshot = Interlocked.Exchange(ref _pendingProgress, null)
    3. Interlocked.Exchange(ref _progressDrainScheduled, 0)
    4. If snapshot != null -> ApplyAndRaiseStateChanged(snapshot)
    5. If Volatile.Read(ref _pendingProgress) != null && CompareExchange(1, 0) == 0:
         if (!_dispatcher.TryEnqueueLowPriority(DrainPendingProgress))
             Interlocked.Exchange(ref _progressDrainScheduled, 0)
```

Additional concurrency guarantees:
- **Every** non-progress state transition (`Checking`, `UpToDate`, `UpdateAvailable`, `ReadyToApply`, `Error`, `Skipped`, `Dismissed`) marshals through `PublishStateOnUiThread(...)` so subscribers (`MainWindow`, `UpdateBanner`, `AboutSettingsViewModel`) ALWAYS receive `StateChanged` on the UI thread.
- Single-flight guards protect `CheckForUpdatesAsync`, `StartDownloadAsync`, and `ApplyDownloadedUpdateAsync` against double-clicks and concurrent triggers.
- If `AutoCheckUpdates` is toggled off while an automatic check is in flight, its result is ignored cleanly.
- `DisposeAsync()` cancels any in-flight check/download CTS, awaits bounded cleanup (deleting active `.download` temp file), and suppresses any further `StateChanged` broadcasts.
- `InstallationFlavor` is detected asynchronously off the UI thread during coordinator startup initialization (cached once, never blocking the UI thread or `MainWindow` ctor).

### 4.3 Title-Bar Unified Global Menu (`MainWindow.xaml`)

Reuses the existing `∨` button in `ShellTabView.TabStripFooter` (`Grid.Column="0"`), upgraded into the unified Windows Terminal-style global menu:

- **Visual indicator on `∨` button (Preserves `IsIconOnlyContent` & 0-Accent Budget)**:
  - Wrap the `∨` `Button` in a sibling `Grid` inside `Grid.Column="0"`. Place the `6×6` DIP `Ellipse` as a **sibling** overlay (`HorizontalAlignment="Right"`, `VerticalAlignment="Top"`, `Margin="0,5,5,0"`, `IsHitTestVisible="False"`, `Fill="{ThemeResource ReconnectingStatusBrush}"`) — **never** inside `Button.Content`, so `Res.cs` (`IsIconOnlyContent`) preserves `AutomationProperties.Name`.
  - Rename the button's resource key from `MainWindow_NewTabMenuButton` to `MainWindow_AppMenuButton` (localized `"Application menu"` in `en-US` and equivalent localized copy in `zh-CN`, dynamically appended with update status when an update is available/downloading so information is never carried by color alone).
- **Menu items**:
  1. `New Serial Tab` (`KeyboardAcceleratorTextOverride="Ctrl+T"`)
  2. `New Bus Monitor Tab` (`KeyboardAcceleratorTextOverride="Ctrl+Shift+T"`)
  3. `New Window` (`KeyboardAcceleratorTextOverride="Ctrl+Shift+N"`) — launches `Path.Combine(AppContext.BaseDirectory, "ChingSerials.App.exe")` via `ProcessStartInfo` (falling back to `Environment.ProcessPath` only when it is not `dotnet.exe`), never passing `--demo` implicitly.
  4. `---`
  5. `Settings` (`KeyboardAcceleratorTextOverride="Ctrl+,"`)
  6. `Open Data Folder` — creates `IStoragePaths.DataDirectory` if missing, then opens it safely via `ProcessStartInfo` with quoted `ArgumentList`.
  7. `Keyboard Shortcuts` (`KeyboardAcceleratorTextOverride="F1"`)
  8. `---`
  9. **Dynamic Update Item** *(NO `res:Res.Key` attached — formatted in `MainWindow` code-behind via `ILocalizationService` on both `StateChanged` and `LanguageChanged`)*:
     - Default: `Check for Updates...` (opens Settings -> About & Updates and triggers a manual check)
     - `UpdateAvailable`: `Update Available: v{Version}...`
     - `Downloading`: `Downloading v{Version} ({Percent}%)...` (updated only when integer percent changes)
     - `Verifying`: `Verifying v{Version}...`
     - `ReadyToApply`: `Update Ready: v{Version}...`
  10. `Help & Documentation` — opens `UpdateHostPolicy.DocsPageUri`
  11. `Report an Issue` — opens `UpdateHostPolicy.IssuesPageUri`
  12. `About Ching Serials` — calls `ISettingsWindowService.ShowAbout(triggerUpdateCheck: false)`
- **Keyboard accelerators**: Add `Ctrl+Shift+N` on `MainWindow.RootGrid` and add both `Ctrl+,` and `Ctrl+Shift+N` to `Shortcuts_Body` in both `en-US` and `zh-CN`.
- **Existing `⚙` buttons**: Retained in `ConnectionBar` and `BusMonitorBar`.

### 4.4 Non-Blocking `UpdateBanner` (`Controls/UpdateBanner.xaml`)

- State (`IsBannerVisible`, session dismissal) is **window-scoped** inside root singleton `IUpdateCoordinator`; rendering is per-tab inside `WorkbenchHost.xaml` and `BusMonitorHost.xaml` (`Grid.Row="1"`, wrapped in a vertical `StackPanel` alongside the tab's existing error `InfoBar` while keeping `Grid.RowDefinitions` unchanged).
- Hosted via a named `ContentPresenter` slot (`UpdateBannerSlot`) populated from each tab's `IServiceProvider` (DI-resolved `UpdateBanner` receiving `IUpdateCoordinator`, `ISettingsWindowService`, `ILocalizationService` — zero `App.CurrentApp.Services` calls, keeping `ArchitectureGuardTests` 100% green).
- **Binding & lifecycle rules**:
  - `InfoBar.IsOpen` is bound **OneWay** from coordinator state (never `TwoWay`).
  - `InfoBar.CloseButtonClick` (user click only — never `Closed`, preventing programmatic-close reentrancy across sibling tabs) calls `_updateCoordinator.DismissBannerForSession()`.
  - Once dismissed for the session, `IsBannerVisible` stays `false` for the remainder of the session even on subsequent `ReadyToApply` transitions (only a newly discovered higher version or manual re-check re-opens attention via Settings).
  - `Loaded` re-reads `CurrentState` and subscribes `StateChanged` + `LanguageChanged`; `Unloaded` and tab `Dispose` detach subscriptions cleanly.
  - Zero accent buttons in `Controls/UpdateBanner.xaml` (both **View update** and **Skip this version** use standard secondary buttons, preserving 0-accent budget).
  - Formatted `InfoBar.Title` and `InfoBar.Message` are set via `ILocalizationService` in code-behind/VM (never via `res:Res.Key`, since `InfoBar.Title` is not in `Res._propertySuffixes`).

### 4.5 Settings Window -> **About & Updates** (`SettingsSectionKind.About`)

- Added as the last navigation item in `SettingsViewModel.NavItems` with `ShowTopSeparator = true` (Segoe Fluent Icons glyph `\uE946` Info).
- `SettingsView.xaml` wraps the left sidebar navigation `ItemsRepeater` in a vertical `ScrollViewer` (`VerticalScrollBarVisibility="Auto"`, `HorizontalScrollBarVisibility="Disabled"`) so all 6 navigation items remain accessible at the `460 DIP` clamped minimum height and 200% text scaling.
- `ISettingsWindowService` adds `void ShowAbout(bool triggerUpdateCheck = false);`.
- Hosted lazily inside `SettingsView.xaml` (`AboutSectionHost` -> `AboutSettingsView`), registered via DI (`AboutSettingsViewModel` injected with `IUpdateCoordinator`, `IAppSettingsStore`, `ILocalizationService`, `IDialogService`, `IUiDispatcher` — zero `WeakReferenceMessenger.Default` or `App.CurrentApp.Services`):
  1. **Application Identity Header**: App icon, `Ching Serials`, monospace version pill (`v{CurrentVersion}`), installation flavor badge (`Installed` / `Portable`), MIT License summary, and quiet links (`GitHub Repository`, `Documentation`, `Report an Issue`, `Release Notes`).
  2. **Updates Card (`CardBorderStyle`)**:
     - Live localized status row (mapped from `UpdateUiStatus` & `UpdateErrorKind`) + localized last-checked timestamp.
     - **Download Progress Region** (visible during `Downloading` / `Verifying`):
       - Native WinUI `ProgressBar` (`Minimum="0"`, `Maximum="100"`, `IsIndeterminate` during `Connecting` / unknown total / `Verifying`).
       - Monospace telemetry readout (`FontCaption` + `MonospaceFontFamily`): e.g. `45% · 18.2 MB / 40.5 MB · 2.4 MB/s` or localized `Verifying SHA-256...`.
       - Quiet **Cancel** button.
     - **Release Notes Box** (visible when `AvailableRelease != null`): bounded scrollable read-only container (`MaxHeight="220"`) displaying Markdown-cleaned readable text (lightweight heading/bullet normalization).
     - **Action Row** (at most **one** `AccentButtonStyle` primary button — registered as `Blocks/Settings/AboutSettingsView.xaml = 1` in `UiStyleGuardTests._accentBudget`):
       - `Idle` / `UpToDate` / `Error`: **Check for Updates** (secondary) + **Open Releases** link on error.
       - `UpdateAvailable`: primary **Download & Install** (Installed) or **Download Portable ZIP** (Portable) + secondary **Skip this version** + **View on GitHub**.
       - `ReadyToApply`: primary **Install & Restart** (Installed, disabled while `IsApplying`) or **Show in Folder** (Portable) + secondary **View on GitHub** (plus close-and-extract hint for Portable).
  3. **Update Preferences** (standard toggle rows persisted via `IAppSettingsStore.UpdateAsync`):
     - **Automatically check for updates** (`AutoCheckUpdates`).
     - **Include pre-release versions** (`IncludePreReleases`; toggling while on the About page immediately re-evaluates the in-memory manifest or triggers a fresh check).
  4. **Subscription hygiene**: `AboutSettingsView` subscribes in `Loaded` and detaches in `Unloaded` (plus `SettingsWindow.Closed` backstop), so closing `SettingsWindow` stops UI progress rendering while `IUpdateCoordinator` keeps downloading uninterrupted.

---

## 5. Installation Flavor Detection & Upgrade Execution Flows

### 5.1 Installation Flavor Detection (`InstallationFlavorDetector`)

Given `(baseDirectory, isPortableMode)`:
1. If `isPortableMode == true` (`portable.txt` or `portable` exists in `baseDirectory`) -> `InstallationFlavor.Portable`.
2. Canonicalize `baseDirectory` (full path, resolving long path / symlinks via `GetFinalPathNameByHandle` when available, trim trailing directory separators, case-insensitive).
3. Inspect Inno Setup Uninstall registry keys across **all 4 combinations** (`HKCU` & `HKLM` × `RegistryView.Registry64` & `RegistryView.Registry32`):
   - `Software\Microsoft\Windows\CurrentVersion\Uninstall\{B4B7C0A1-6D2F-4C6B-9F2A-3E8D5A1C7B90}_is1`
   - Read `InstallLocation`.
   - If any key's canonicalized `InstallLocation` equals canonicalized `baseDirectory` -> `InstallationFlavor.Installed`.
   - If at least one key exists with a non-empty `InstallLocation` pointing to a **different** directory (e.g., user copied an installed folder elsewhere without `portable.txt`) -> `InstallationFlavor.Portable` (never update the wrong installation directory).
4. Only when **no** Inno Setup Uninstall registry entry exists at all: probe `Directory.EnumerateFiles(baseDirectory, "unins*.exe")` (handling `unins000.exe`, `unins001.exe`, etc.) -> if present, `InstallationFlavor.Installed`.
5. Otherwise -> `InstallationFlavor.Portable`.

### 5.2 Installed Upgrade Flow (Inno Setup)

1. Artifact target: `manifest.Installer` (`ChingSerials-<ver>-win-x64-setup.exe`).
2. Cache directory: `%LOCALAPPDATA%\ChingSerials\Updates\` created with a current-user-only DACL (reusing Core's user-ACL helper) and verified not to be a reparse point or UNC path.
3. Download destination: `<cacheDir>\<fileName>` written via `<cacheDir>\<fileName>.<pid>.<guid>.download`, flushed (`Flush(flushToDisk: true)`), SHA-256 verified via streaming `IncrementalHash`, and atomically moved into place with bounded retry (tolerating Defender/AV scan locks).
   - If `<cacheDir>\<fileName>` already exists and `VerifyArtifactAsync` confirms it matches `artifact.Sha256`, skip re-downloading and transition directly to `ReadyToApply`. If it mismatches, delete it and re-download.
4. When the user clicks **Install & Restart** in `SettingsWindow` (`AboutSettingsView` passes `this.XamlRoot` to `ApplyDownloadedUpdateAsync(XamlRoot)`):
   - **Step A (Off-thread SHA-256 re-verification)**: `await _updateService.VerifyArtifactAsync(path, artifact.Sha256, deleteOnMismatch: true)` off the UI thread while `IsApplying = true`. On failure -> transition to `Error(HashMismatch)` and abort.
   - **Step B (Active-work confirmation on `dialogHostRoot`)**: `await _applyHost.ConfirmCloseForUpdateAsync(dialogHostRoot)`. Only proceeds on explicit `ContentDialogResult.Primary`; `None` / cancel aborts cleanly back to `ReadyToApply`.
   - **Step C (Off-thread sibling process pre-flight)**: `await Task.Run(() => _siblingInspector.FindRunningInDirectory(baseDir, currentPid))`:
     - Uses canonicalized `baseDir` with trailing `Path.DirectorySeparatorChar` (never raw `StartsWith`, preventing `ChingSerials` matching `ChingSerials2`).
     - Queries image paths via `QueryFullProcessImageName` (`PROCESS_QUERY_LIMITED_INFORMATION`) with fallback to `Process.MainModule`, catching per-process `Win32Exception` / `InvalidOperationException` cleanly and incrementing `UninspectableProcessCount`.
     - If `RunningSiblings.Count > 0`: display a localized `ContentDialog` on `dialogHostRoot` listing executable names & PIDs (plus an advisory note if `UninspectableProcessCount > 0`), asking the user to close them and retry. Never force-kills sibling processes.
   - **Step D (Safe handoff & single-shutdown exit)**:
     1. `await _applyHost.PrepareForInstallerLaunchAsync()` — stops active recordings/serial ports/MCP host and flushes settings so file locks are minimal while the app remains alive.
     2. Launch verified installer via `Process.Start(new ProcessStartInfo(verifiedPath) { UseShellExecute = true, Arguments = "/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE" })` while briefly holding a `FileShare.Read` verification guard immediately prior to launch.
     3. If `Process.Start` throws (`Win32Exception` e.g. `ERROR_CANCELLED = 1223` when user declines UAC, or `FileNotFoundException` if AV quarantined the file): catch cleanly, do **NOT** exit, report `LaunchFailedOrCancelled`, and leave the app responsive so the user can retry or open GitHub Releases.
     4. Once `Process.Start` succeeds: `await _applyHost.CompleteUpdateExitAsync()` sets `App`'s single-shutdown guard (preventing double confirmation on `AppWindow.Closing`), disposes `_services` once, and exits cleanly so Inno Setup completes the in-place upgrade and relaunches `ChingSerials.App.exe`.
5. **`packaging/inno/ChingSerials.iss` amendment**:
   - Add `runasoriginaluser` to the existing interactive `[Run]` entry:
     ```iss
     Filename: "{app}\ChingSerials.App.exe"; Description: "{cm:LaunchProgram,Ching Serials}"; Flags: nowait postinstall skipifsilent runasoriginaluser
     ```
   - Add the silent-update relaunch `[Run]` entry:
     ```iss
     Filename: "{app}\ChingSerials.App.exe"; Flags: nowait postinstall runasoriginaluser; Check: ShouldLaunchAfterUpdate
     ```
   - Implement `ShouldLaunchAfterUpdate: Boolean` in `[Code]`: returns `True` iff `WizardSilent()` is `True` AND one of `ParamStr(1..ParamCount)` equals `/LAUNCHAFTERUPDATE` (case-insensitive).

### 5.3 Portable Upgrade Flow (ZIP Archive)

1. Artifact target: `manifest.Portable` (`ChingSerials-<ver>-win-x64-portable.zip`).
2. Download destination directory fallback chain (probed for writability off-thread):
   1. Windows Known Folder `Downloads` (`SHGetKnownFolderPath(FOLDERID_Downloads)` via existing `CsWin32`, fallback `%USERPROFILE%\Downloads`)
   2. `Path.Combine(IStoragePaths.DataDirectory, "updates")`
   3. `%LOCALAPPDATA%\ChingSerials\Updates\`
3. Stream to `<targetDir>\<fileName>.<pid>.<guid>.download`, verify `artifact.Sha256` via `IncrementalHash`, flush, and atomically move to `<targetDir>\<fileName>` with bounded retry.
4. Transition to `ReadyToApply` displaying the verified local path, a concise close-and-extract hint, and primary **Show in Folder** button executing `explorer.exe` with properly quoted `/select,"<zipPath>"` (handling missing files cleanly).

---

## 6. Edge Cases & Defensive Matrix

| Edge Case | Required Handling |
|---|---|
| **Offline / DNS failure / firewall blocks `zuixi.github.io`** | Background check swallows error silently and does **not** write `LastUpdateCheckUtc` (`U5`). Manual check surfaces localized `UpdateErrorKind.Network` message + **Open Releases on GitHub** fallback link. |
| **HTTP redirect points to `http://`, IP literal, or non-allow-listed host** | Manual redirect handler (`AllowAutoRedirect = false`) resolves relative `Location`, rejects untrusted target immediately, deletes `.download` temp file, and reports `UpdateErrorKind.UntrustedHost` (`U2`). |
| **Redirect loop (> 5 hops) or stalled TCP body read (> 30 s)** | Aborts cleanly, deletes `.download`, maps to `UpdateErrorKind.HttpError` / `UpdateErrorKind.Timeout` (never misreported as `Cancelled`). |
| **SHA-256 mismatch, missing hash, or tampered cached `.exe`** | Fails closed (`U3`): deletes `.download` or mismatched final `.exe` immediately, refuses launch/reveal, reports `UpdateErrorKind.HashMismatch`. |
| **Manifest > `1 MiB` or artifact > `512 MiB`** | Aborts while streaming before exhausting memory/disk; reports `UpdateErrorKind.InvalidManifest` / `UpdateErrorKind.SizeLimitExceeded`. |
| **User cancels download mid-way** | Linked CTS aborts read cleanly, closes and deletes `<file>.<pid>.<guid>.download`, returns state to `UpdateAvailable`. |
| **User closes `SettingsWindow` while download is at 40%** | `IUpdateCoordinator` keeps downloading uninterrupted; `AboutSettingsView` detaches UI events cleanly; `∨` menu shows `Downloading vX.Y.Z (40%)...`; re-opening Settings shows live progress immediately. |
| **921600-baud serial flood running during 50 MB/s download** | Non-capturing background progress + `150 ms` throttle + single-slot `Interlocked` coalescing on `IUiDispatcher.TryEnqueueLowPriority` keeps `ReceiveViewport` smooth and serial RX/recording lossless (`U1`). |
| **Two Ching Serials windows download or clean cache concurrently** | Unique `<file>.<pid>.<guid>.download` temp names prevent truncation; `CleanupStaleCacheAsync` skips `< 1 h` `.download` files and `protectedFilePath` and tolerates sharing violations (`U12`). |
| **Process restarts after checking yesterday (`v2.3.0` still available)** | `ETag` is in-memory only, so the new process fetches a full `200 OK` manifest once the 24 h throttle passes (or immediately on manual check) and reliably displays `v2.3.0`. |
| **User clicks `Check for Updates` while `v2.3.0` was previously skipped** | Manual checks ignore `SkippedUpdateVersion`, display `v2.3.0`, and refresh `LastUpdateCheckUtc` on success. |
| **Corrupted future `LastUpdateCheckUtc` (year 9999) or clock rollback** | `UpdateStateStore` clamps future timestamps (`> now + 1 day`) to `null`, and negative `now - lastCheck` is treated as due. |
| **Per-machine install in `Program Files`: user declines UAC on upgrade** | `Process.Start` `Win32Exception (1223)` is caught cleanly; app does **not** exit and surfaces retry guidance (`U6`). If UAC succeeds, `runasoriginaluser` relaunches GUI at medium integrity (`U8`). |
| **Copied install folder (contains `unins000.exe` but registry points elsewhere)** | `InstallationFlavorDetector` detects registry mismatch and classifies as `Portable`, preventing `setup.exe` from overwriting the original install folder (`U7`). |
| **Elevated sibling `ChingSerials.Mcp.exe` or `cserial.exe` running during upgrade** | `SiblingProcessInspector` uses `QueryFullProcessImageName` and tolerates per-process access-denied cleanly without crashing, surfacing running siblings and any uninspectable count (`U6`). |
| **User clicks `Install & Restart` from `SettingsWindow` while `MainWindow` is minimized** | `IUpdateApplyHost` hosts confirmation & sibling dialogs on `SettingsWindow`'s `XamlRoot` (`U6`). |
| **Narrow `720 × 480` window with both error `InfoBar` and `UpdateBanner` open** | Both stack cleanly inside `Grid.Row="1"` `StackPanel` above `ReceiveViewport`; `UpdateBanner` dismisses with one click across all open tabs. |

---

## 7. Test Strategy & Acceptance Criteria

### 7.1 Unit Tests — `tests/ChingSerials.Core.Tests/Updates/` (UI-Free, Runs in `-Fast`)
- `SemanticVersionTests`: 3-part SemVer parsing, 4-part `TryParseAssemblyVersion` fallback (`0.0.5.0` -> `0.0.5`), `+buildMetadata` ignored, overflow-safe numeric prerelease comparison (`rc.2 < rc.10`, huge 30-digit numeric IDs), leading-zero rejection.
- `UpdateHostPolicyTests`: exact manifest URI pinning, initial vs. redirect artifact allow-lists (incl. `github-releases.githubusercontent.com`), release-page case-insensitive path pinning, rejects `http://`, IP literals, userinfo, custom ports, lookalike domains, and Windows reserved/ADS/traversal `fileName`s (`CON.exe`, `evil:stream`, `..\a.exe`).
- `UpdateManifestParserTests`: `schemaVersion: 1`, UTF-8 BOM tolerance, `1 MiB` body cap, invalid SHA-256, oversized/negative `sizeBytes`, untrusted artifact host rejected at parse time, channel selection (`Stable` vs `PreRelease`).
- `UpdateServiceTests` (hand-written fake `HttpMessageHandler` & hand-written `TimeProvider` subclass — zero new packages):
  - Throttle (`< 24 h` -> `Throttled`, `>= 24 h` -> fetches, future/negative clock -> due), `AutoCheckUpdates == false` (`Disabled` on Automatic, fetches on Manual), `SkippedUpdateVersion` (suppresses Automatic only, notifies on newer version, ignored on Manual).
  - In-memory `ETag` / `304 Not Modified` re-evaluation (including switching `IncludePreReleases` without dropping the other channel) and invalid ETag string rejection (never throws `FormatException`).
  - Manual redirect chain (relative `Location`, allowed GitHub -> `objects.githubusercontent.com` / `github-releases.githubusercontent.com`, untrusted host or `http://` fails closed, `> 5` hops fails).
  - Per-read `DownloadStallTimeout` -> `UpdateErrorKind.Timeout` vs. user `CancellationToken` -> `UpdateErrorKind.Cancelled`.
  - Streaming download progress (`>= 150 ms` throttle + stage transitions), SHA-256 match atomic promotion via unique `.pid.guid.download`, SHA-256 mismatch deletes `.download`, `VerifyArtifactAsync` deletes mismatched final file, exceeding `MaxArtifactBytes` aborts & deletes temp file.
  - `CleanupStaleCacheAsync` deletes old versions / stale `.download` (`> 1 h`) / `> 14 d` files while preserving recent `.download` files, `protectedFilePath`, and tolerating sharing violations.
- `UpdateStateStoreTests` & `SettingsAndProfileStoresTests`: atomic `IAppSettingsStore.UpdateAsync` concurrent merge safety; `UpdateStateStore` round-trip, future-clock clamp, invalid version sanitization, and zero `IAppSettingsStore.Changed` fires.
- `InstallationFlavorDetectorTests`: `portable.txt` -> Portable; `HKCU`/`HKLM` × 64/32-bit match -> Installed; registry points to different dir + `unins000.exe` present (copied install) -> Portable; no registry key + `unins001.exe` -> Installed; extracted ZIP without `portable.txt` -> Portable.
- `SiblingProcessInspectorTests`: trailing-separator directory boundary (`ChingSerials` does not match `ChingSerials2`), excludes current PID, handles per-process access-denied (`UninspectableProcessCount`) and mid-scan exit without throwing.

### 7.2 App Wiring Tests — `tests/ChingSerials.App.Tests/Updates/` (Runs in `-Full` & `-Milestone M14`)
- `UpdateCoordinatorTests`:
  - Startup check waits for settings/state load, skips when `isMinimizedLaunch == true` or `AutoCheckUpdates == false`; failed check does not write `LastUpdateCheckUtc`; successful manual check updates `LastUpdateCheckUtc`; toggling `AutoCheckUpdates` off mid-check ignores automatic result.
  - Non-capturing progress + single-slot `TryEnqueueLowPriority` coalescing: burst of 100 updates schedules at most 1 low-priority callback, delivers final snapshot, resets scheduled flag when `TryEnqueueLowPriority` returns `false`, and asserts zero `Normal`-priority progress enqueues.
  - Every `StateChanged` transition fires via the UI dispatcher; `DisposeAsync()` cancels in-flight downloads and suppresses post-dispose broadcasts.
  - `DismissBannerForSession()` hides banner across state transitions (including `ReadyToApply`) while preserving the `∨` indicator; `SkipAvailableVersionAsync()` persists to `UpdateStateStore` and clears both banner and indicator.
  - Download continues cleanly when UI subscribers detach/re-attach (`SettingsWindow` closed and reopened).
  - `ApplyDownloadedUpdateAsync`: re-verifies off-thread, passes `dialogHostRoot`, aborts cleanly on `ConfirmCloseForUpdateAsync == false`, returns `BlockedBySiblingProcesses` without force-killing, survives `Process.Start` UAC cancel (`Win32Exception 1223`) without calling `CompleteUpdateExitAsync`, and runs full handoff (`/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE`) when clear.
- Guard suites (`ArchitectureGuardTests`, `UiStyleGuardTests`, `LocalizationGuardTests`):
  - Zero new NuGet packages; Core free of WinUI; `ChingSerials.Cli` offline; `MainWindow.xaml` & `Controls/UpdateBanner.xaml` at `0` accent budget; `Blocks/Settings/AboutSettingsView.xaml` at `1` accent budget; `Shortcuts_Body` includes `Ctrl+,` and `Ctrl+Shift+N` in both `en-US` and `zh-CN`.

### 7.3 Pre-Release Manual Matrix (Recorded in `M14` Handoff Notes)
1. **GitHub Pages manifest check**: enable GitHub Pages (`gh-pages` branch, deploy from branch) on `Zuixi/ching-serials`, publish a test tag, verify `updates/latest.json` live over HTTPS (`200`, valid `installer`/`portable` SHA-256, real changelog notes, UTF-8 without BOM), and verify `304 Not Modified` on an in-session manual re-check.
2. **Global menu, shortcuts & responsive UI**: verify every item in the title-bar `∨` dropdown (`New Serial Tab`, `New Bus Monitor Tab`, `New Window` + `Ctrl+Shift+N`, `Settings`, `Open Data Folder`, `Shortcuts`, dynamic Update item, `Help & Docs`, `Report Issue`, `About`), `en-US` & `zh-CN` live switching (ensuring dynamic update text hot-swaps cleanly), Light & Dark themes, `720 × 480` minimum window width, and `SettingsWindow` at minimum `460 DIP` height with 200% text scaling.
3. **Non-blocking progress under 921600 flood**: run Demo 921600 loopback flood in a serial tab while downloading an update in `Settings -> About & Updates`; verify smooth viewport scrolling/logging, responsive `Cancel`, and uninterrupted download across closing/reopening `SettingsWindow`.
4. **Installed Inno Setup upgrade (per-user & per-machine)**:
   - Install version `N` via `setup.exe`, trigger in-app upgrade to `N+1` from `SettingsWindow` (including when `MainWindow` is minimized to verify `SettingsWindow` owns dialogs).
   - Confirm open `cserial.exe` / `ChingSerials.Mcp.exe` triggers the non-destructive sibling dialog; after closing them, confirm silent upgrade completes and relaunches `ChingSerials.App.exe` on `N+1` at **medium integrity** (not elevated, even for per-machine `Program Files` install).
   - On a per-machine install, click **No** on UAC and confirm `ChingSerials.App.exe` stays alive with retry guidance.
5. **Unattended `winget` parity check**: run `setup.exe /SILENT` (WITHOUT `/LAUNCHAFTERUPDATE`) and confirm `ChingSerials.App.exe` is NOT auto-launched.
6. **Portable ZIP workflow**: run from an extracted ZIP (with `portable.txt`, without `portable.txt`, and from a copied installed folder), verify flavor badge shows `Portable`, download verifies SHA-256 into `Downloads`, and **Show in Folder** selects the ZIP in Explorer.
