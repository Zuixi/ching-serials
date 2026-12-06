# ADR-0014: Static-Manifest Auto-Update Check, Verified In-App Download & Windows Terminal-Style Global Menu

- **Status**: Accepted (Design reviewed & locked; scheduled for milestone `M14`)
- **Date**: 2026-12-06
- **Milestone**: `M14` ([task plan](../tasks/M14-updates-and-global-menu.md), [Spec 14](../specs/14-updates.md))
- **Supersedes**: Deferred status of `auto-update` in `AGENTS.md`, [architecture.md](../architecture.md), and [competitive-survey.md](../competitive/competitive-survey.md); extends the title-bar `TabView` footer dropdown in [ADR-0008](0008-multi-tab-per-session-di-scope.md) into the unified global application menu.

## Context

Ching Serials distributes self-contained Windows `win-x64` builds on GitHub Releases as both an Inno Setup installer (`ChingSerials-<ver>-win-x64-setup.exe`) and a portable ZIP archive (`ChingSerials-<ver>-win-x64-portable.zip`), accompanied by `SHA256SUMS.txt` and an optional `winget` manifest. Two user-facing gaps remain:

1. **No in-app update awareness or guided upgrade flow.** Users only see a static version string in the bottom-left corner of Settings. Discovering a new release, checking release notes, downloading the artifact matching their installation flavor (Installed vs. Portable), and verifying its SHA-256 checksum are entirely manual.
2. **Discoverability gap for global actions.** Following [DESIGN.md](../../DESIGN.md) and [ADR-0008](0008-multi-tab-per-session-di-scope.md), the main window deliberately omits a classic Win32 `MenuBar` to preserve vertical space for the receive viewport and integrate `TabView` into the title bar. However, the title-bar `∨` dropdown beside `+` exposes only three entries (New Serial Tab, New Bus Monitor Tab, Keyboard Shortcuts), and Settings lacks a dedicated **About & Updates** section.

At the same time, introducing updates into a hardware bench debugging tool carries strict engineering constraints:

- **Zero disruption to active serial work.** Network I/O, disk writes, SHA-256 hashing, flavor/process inspection, and download progress UI updates MUST NOT stall the background serial read pipeline or starve `ReceiveViewport`'s 33 ms `DispatcherQueueTimer` batch pump.
- **No GitHub API rate-limit traps.** Corporate NATs frequently exhaust GitHub's unauthenticated 60 req/hr API quota; polling `api.github.com` directly degrades reliability for bench engineers.
- **Offline and air-gapped friendliness.** Background checks must fail silently when offline or blocked, never pop up startup modals, never suppress future checks for 24 h after a transient offline failure, and remain toggleable off.
- **Install-flavor accuracy, privilege preservation & multi-process safety.** Users who extract the portable ZIP without creating `portable.txt` have `IsPortableMode == false` yet are not Inno Setup installations; conversely, copying an installed folder elsewhere leaves a stale `unins000.exe` that must not target the original installation. Multiple `ChingSerials.App.exe` windows, `ChingSerials.Mcp.exe`, and `cserial.exe` may run concurrently from the same directory, and a per-machine install in `Program Files` must never relaunch the GUI elevated after UAC (which breaks MCP integrity and Explorer drag-and-drop).
- **Preserve `winget` unattended installs and `ADR-0013` CLI isolation.** Updating `ChingSerials.iss` for in-app silent upgrades must not cause `winget install --silent` to pop open the GUI unexpectedly, and `cserial.exe` must stay strictly offline with zero network code.

## Decision

1. **Windows Terminal-Style Global Menu & Non-Modal About Page (No `MenuBar`).**
   - Keep the compact, `MenuBar`-free workbench layout defined in [DESIGN.md](../../DESIGN.md) and [ADR-0008](0008-multi-tab-per-session-di-scope.md).
   - Expand the existing title-bar `∨` dropdown button next to `+` in `MainWindow.xaml` into the unified global menu:
     - **Tabs & Windows**: New Serial Tab (`Ctrl+T`), New Bus Monitor Tab (`Ctrl+Shift+T`), New Window (`Ctrl+Shift+N`).
     - **App & Workspace**: Settings (`Ctrl+,`), Open Data Folder, Keyboard Shortcuts (`F1`).
     - **Updates & Help**: Check for Updates (dynamically updated as *Update available: vX.Y.Z...* or *Downloading update vX.Y.Z (NN%)...*), Help & Documentation, Report an Issue, About Ching Serials.
   - Retain the existing `⚙` Settings shortcut button in `ConnectionBar` and `BusMonitorBar`.
   - Add a dedicated **About & Updates** (`SettingsSectionKind.About`) section inside the existing non-modal `SettingsWindow` (with a vertically scrollable left nav sidebar so all 6 entries remain reachable at minimum window height and 200% text scaling) so release notes, download progress, and cancellation never block interaction with open serial tabs.

2. **Static Update Manifest Hosted on GitHub Pages (Zero Client-Side GitHub API Calls).**
   - The client queries a single static JSON manifest at `https://zuixi.github.io/ching-serials/updates/latest.json` using a single process-owned `HttpClient` / `SocketsHttpHandler` (`PooledConnectionLifetime = 5 min`, OS proxy enabled) and **in-memory** conditional `ETag` / `If-None-Match` caching paired with the full parsed `UpdateManifest`.
   - `ETag` is intentionally **not** persisted to disk, avoiding cross-restart `304 Not Modified` empty-body blind spots and invalid-header parse failures while still supporting cheap re-checks within a running session.
   - `.github/workflows/release.yml` generates and publishes `updates/latest.json` to the orphan `gh-pages` branch via a concurrency-serialized job (`publish-update-manifest`) on `refs/tags/v*` only, preserving newer `stable` and `prerelease` slots via SemVer comparison, serializing deterministic UTF-8 without BOM (`ConvertTo-Json -Depth 10`), and capturing genuine generated release notes alongside `SHA256SUMS.txt` hashes.

3. **Strict HTTPS & Redirect-Validated Host Allow-List + Mandatory Fail-Closed SHA-256 Verification.**
   - Every HTTP request (manifest fetch, artifact download, and **every** HTTP redirect hop via manual redirect handling with `AllowAutoRedirect = false`, relative-`Location` resolution, and max 5 hops) MUST use `https://`, DNS hostnames only, default ports, and no embedded credentials:
     - Manifest URI pinned to `https://zuixi.github.io/ching-serials/updates/latest.json` (body capped at `1 MiB`).
     - Initial artifact URI pinned to `https://github.com/Zuixi/ching-serials/releases/download/...`; redirect hosts allow-listed to `github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`, and `github-releases.githubusercontent.com`.
   - Downloads stream to per-download unique temp files (`<file>.<pid>.<guid>.download`) while computing SHA-256 via `IncrementalHash`, enforcing a `512 MiB` safety cap and per-read stall timeout. Missing, malformed, or mismatched digests fail closed: the temp/cached file is deleted immediately and execution/finalization is refused.
   - **Trust model**: SHA-256 digests in `latest.json` protect against transport/CDN corruption and redirect tampering; they do not defend against a compromised GitHub Pages origin (cryptographic manifest signing / Authenticode remains a separate future decision).

4. **Separated Persistent Update State, Atomic Settings Writes & Auto-Check Policy.**
   - User preferences (`AutoCheckUpdates = true`, `IncludePreReleases = false`) live in `AppSettings` ([Spec 06](../specs/06-storage.md)), and `IAppSettingsStore` adds atomic read-modify-write `UpdateAsync(Func<AppSettings, AppSettings>)` so concurrent UI/shutdown saves never clobber each other.
   - Runtime update bookkeeping (`LastUpdateCheckUtc`, `SkippedUpdateVersion`) lives in a dedicated `update-state.json` (`IUpdateStateStore`) under `DataDirectory`, preventing background update checks from broadcasting `AppSettingsStore.Changed` to all open serial tabs or racing with window-close layout writes.
   - Startup auto-check runs ONLY after `IAppSettingsStore.LoadAsync()` and `IUpdateStateStore.LoadAsync()` complete plus a `5 s` delay (preserving the `< 600 ms` startup paint budget), respects a `24 h` throttle with future-clock sanitization, is skipped when `AutoCheckUpdates == false` or launched with `--minimized`, fails completely silently when offline (without updating `LastUpdateCheckUtc` so transient offline launches retry cleanly), and refreshes `LastUpdateCheckUtc` on successful manual checks.
   - Skipping a version suppresses automatic notifications for that exact SemVer only, still notifies on newer releases, and never blocks manual **Check for Updates**.

5. **Non-Blocking Main-Window Notification UX.**
   - When an update is available or active, a sibling `6×6` DIP overlay `Ellipse` (outside `Button.Content` so `Res.cs` preserves the button's icon-only accessible name) sits on the title-bar `∨` button using `ReconnectingStatusBrush` (amber/caution, avoiding semantic ambiguity with green per-tab `ConnectedStatusBrush` dots and keeping `MainWindow.xaml` at 0 accent budget) paired with an updated localized tooltip/accessible name.
   - Open tabs host a DI-resolved non-blocking `UpdateBanner` (`Controls/UpdateBanner.xaml`, 0 accent budget) directly below `ConnectionBar` / `BusMonitorBar` via a `ContentPresenter` slot, using one-way `IsOpen` + `CloseButtonClick` so session dismissal is synchronized across all open tabs without programmatic-close reentrancy.

6. **Zero-Interference Download Progress & Threading Architecture.**
   - All HTTP streaming, disk writes, SHA-256 verification (`VerifyArtifactAsync`), registry flavor probing, and sibling process scanning execute strictly off the UI thread (`ConfigureAwait(false)`, `HttpCompletionOption.ResponseHeadersRead`, `80 KiB` chunks).
   - Progress reporting MUST NOT use a UI-thread-constructed `Progress<T>` (which captures WinUI's `SynchronizationContext` at `Normal` priority). Instead, `UpdateService` invokes a synchronous non-capturing `IProgress<UpdateDownloadProgress>` throttled to `>= 150 ms` (or stage change) on the background thread.
   - `IUiDispatcher` adds `bool TryEnqueueLowPriority(Action)` (returning `false` when uninitialized, never running inline on background threads). `UpdateCoordinator` (`IAsyncDisposable`, Root Singleton) coalesces progress via a single-slot `Interlocked` buffer scheduled on `TryEnqueueLowPriority`, resetting its scheduled flag if enqueue fails, and marshals **every** `StateChanged` transition onto the UI thread.
   - Closing `SettingsWindow` detaches UI subscriptions without cancelling active downloads; the `∨` menu reflects live percentage and re-opens the About page on click.

7. **Flavor-Accurate Upgrade Flows, Per-Window Dialog Ownership & Safe Shutdown Handoff.**
   - **Installation flavor detection (`IInstallationFlavorDetector`)**: returns `Portable` when `IsPortableMode == true`; otherwise inspects Inno Setup Uninstall registry keys (`{B4B7C0A1-6D2F-4C6B-9F2A-3E8D5A1C7B90}_is1`) across both `HKCU` and `HKLM` and both `RegistryView.Registry64` and `RegistryView.Registry32` using normalized long-path directory equality. If a registry entry matches `baseDirectory` -> `Installed`; if a registry entry exists pointing to a *different* folder (copied install) -> `Portable`; only when no registry entry exists does an adjacent `unins*.exe` file classify as `Installed`.
   - **Installed cache & upgrade handoff**: verified `setup.exe` is cached under `%LOCALAPPDATA%\ChingSerials\Updates\` (per-user private directory with current-user-only DACL and reparse-point check, avoiding shared `%TEMP%` hijacking and UNC paths). Clicking **Install & Restart** inside `SettingsWindow` runs through `IUpdateApplyHost` (implemented by `App`/`MainWindow`), which:
     1. Re-verifies SHA-256 asynchronously off the UI thread (`IUpdateService.VerifyArtifactAsync`);
     2. Hosts confirmation and sibling-process dialogs on the **invoking window's `XamlRoot`** (`IDialogService.ShowContentDialogAsync(dialog, XamlRoot?)`) and never treats `ContentDialogResult.None` as consent;
     3. Runs off-thread `ISiblingProcessInspector` using trailing-separator directory matching and `QueryFullProcessImageName` / per-process access-denied tolerance (reporting any uninspectable/elevated siblings cleanly without crashing or force-killing);
     4. Gracefully stops active sessions/MCP and flushes stores, launches `setup.exe /SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE` (`UseShellExecute = true`) — keeping the app alive with retry guidance if launch fails or UAC is cancelled (`Win32Exception 1223`) — and only after launch succeeds enters `App`'s single-shutdown exit path (`_isShuttingDown`, `_services.DisposeAsync()`, `Exit()`).
   - **Inno Setup unattended & medium-integrity preservation**: `packaging/inno/ChingSerials.iss` adds `runasoriginaluser` to both `[Run]` entries (preventing elevated GUI relaunch on per-machine installs) and guards the silent relaunch entry with `Check: ShouldLaunchAfterUpdate` (`WizardSilent()` AND `/LAUNCHAFTERUPDATE`), leaving `winget`'s `/SILENT` / `/VERYSILENT` unattended installs untouched.
   - **Portable flow**: downloads and verifies `portable.zip` to the user's `Downloads` folder (falling back to `<DataDirectory>\updates`, then `%LOCALAPPDATA%\ChingSerials\Updates\`), then offers **Show in Folder** (`explorer.exe /select,"<zipPath>"`) and close-and-extract guidance.

8. **Module Boundaries & Zero New Packages.**
   - Pure update domain logic lives in UI-free `ChingSerials.Core/Updates/` using .NET 11 BCL primitives and existing build-time `Microsoft.Windows.CsWin32` only — zero new NuGet packages in `Directory.Packages.props` and zero changes to `THIRD-PARTY-NOTICES.md`.
   - Core reports typed `UpdateErrorKind` values (never UI display copy); App maps them to localized `res:Res.Key` resources.
   - `ChingSerials.Cli` (`cserial.exe`) remains strictly offline with zero update checks or network I/O ([ADR-0013](0013-cli-companion-exe-and-terminal-passthrough.md) invariants `C1`–`C11` untouched).

## Alternatives Considered

| Alternative | Rejected because |
|---|---|
| **Direct GitHub Releases API (`api.github.com`)** | Subject to 60 req/hr unauthenticated IP rate limits behind corporate NATs and requires multiple requests to gather prereleases and `SHA256SUMS.txt`. |
| **Persist `ETag` in `AppSettings` without persisting manifest body** | Causes cross-restart `304 Not Modified` empty responses to suppress still-available update banners and complicates channel switches. In-memory manifest + `ETag` avoids all stale-304 traps cleanly. |
| **Store `LastUpdateCheckUtc` / `SkippedUpdateVersion` inside `AppSettings`** | Fires `AppSettingsStore.Changed` to all open tabs during background checks and widens multi-instance clobber windows. A dedicated `update-state.json` isolates runtime update bookkeeping cleanly while `IAppSettingsStore.UpdateAsync` protects user preferences. |
| **Cache `setup.exe` in shared `%TEMP%`** | `%TEMP%` can be redirected to UNC or shared across lower-integrity processes. `%LOCALAPPDATA%\ChingSerials\Updates\` with a current-user-only DACL is strictly private and local. |
| **Classic Win32 `MenuBar` row (File / View / Tools / Help)** | Consumes ~32–40 DIP of permanent vertical height and clashes with the title-bar `TabView` ([ADR-0008](0008-multi-tab-per-session-di-scope.md)) and [DESIGN.md](../../DESIGN.md) 90% Rule. |
| **External updater script auto-overwriting Portable ZIP in place** | Fragile across file locks (`ChingSerials.Mcp.exe`, `cserial.exe`, secondary GUI instances) and AV heuristics on unsigned self-replacing scripts. |
| **Force-kill sibling processes before launching `setup.exe`** | Could abruptly terminate an active capture, `cserial` shell, or MCP session in another window. Listing siblings and letting the user close them preserves hardware safety. |
| **Add `cserial update-check` subcommand** | Violates `ADR-0013` decision 12 (zero network I/O from the CLI companion). |

## Consequences

- **Zero regressions for active bench sessions**: startup paint stays well under `< 600 ms`; offline environments see zero errors; 921600-baud logging is never starved by progress bar updates.
- **Additive storage contracts**: 2 user preference fields added to `AppSettings` (`AutoCheckUpdates`, `IncludePreReleases`), atomic `IAppSettingsStore.UpdateAsync`, and isolated `update-state.json` (`IUpdateStateStore`); `mcp.json` remains strictly untouched (`ADR-0010`).
- **One-time repository configuration required**: the maintainer must enable GitHub Pages on `Zuixi/ching-serials` targeting the `gh-pages` branch once (deploy from branch, with `GITHUB_TOKEN` push allowed) so `https://zuixi.github.io/ching-serials/updates/latest.json` serves live after the first `v*` release using the updated `release.yml`.
- **UI & architecture guard alignment**: `UiStyleGuardTests._accentBudget` gains `Blocks/Settings/AboutSettingsView.xaml = 1`; `MainWindow.xaml` and `Controls/UpdateBanner.xaml` stay at `0`; `DESIGN.md` and `winui3-and-ux.md` are synced to `ADR-0008`'s title-bar `TabView`.
- **Test & release gate expansion**: adds `ChingSerials.Core.Tests/Updates/**`, `ChingSerials.App.Tests/Updates/**`, `M14` registration across `scripts/verify.ps1`, and pre-release manual verification for Inno Setup `/SILENT /LAUNCHAFTERUPDATE`, per-machine `runasoriginaluser`, and `gh-pages` publication.

## References

- [Spec 14: Auto-Update & Global Menu](../specs/14-updates.md) · [M14 task plan](../tasks/M14-updates-and-global-menu.md)
- [Spec 06: Storage](../specs/06-storage.md) · [Spec 07: WinUI 3 Workbench Shell](../specs/07-ui-workbench.md)
- [ADR-0008: Title-Bar Multi-Tab Shell](0008-multi-tab-per-session-di-scope.md) · [ADR-0013: CLI Companion](0013-cli-companion-exe-and-terminal-passthrough.md)
- [DESIGN.md](../../DESIGN.md) · [WinUI 3 & UX Standards](../standards/winui3-and-ux.md)
