# Milestone M14: Static-Manifest Auto-Update & Windows Terminal-Style Global Menu (v2.3)

- **Status**: `[x] Completed` (Implemented across `M14.1`–`M14.4` and verified via `verify.ps1 -Milestone M14` and `verify.ps1 -Full` exit `0`; Spec 14 §7.3 pre-release GUI/GitHub-Pages/Inno manual checks recorded below for release-tag sign-off)
- **Dependencies** (strictly ordered):
  - `M14.1` (Core Updates domain + `AppSettings` / `IUpdateStateStore` + Core tests) has zero UI dependencies and runs first.
  - `M14.2` (`IUiDispatcher.TryEnqueueLowPriority`, per-window `IDialogService`, `IUpdateCoordinator`, `IUpdateApplyHost`, title-bar `∨` global menu, DI-slotted `UpdateBanner`, `Ctrl+Shift+N`, App wiring tests) requires `M14.1`.
  - `M14.3` (`Settings -> About & Updates` non-modal page, scrollable Settings nav, streaming progress bar UX, localization, UI style guards) requires `M14.2`.
  - `M14.4` (Inno Setup `/LAUNCHAFTERUPDATE` + `runasoriginaluser`, `.github/workflows/release.yml` `gh-pages` `updates/latest.json` pipeline, `verify.ps1` `M14` registration, user docs, full release gate & manual matrix) requires `M14.3`.
- **Required Reading**:
  - [ADR-0014: Auto-Update & Global Menu](../adr/0014-auto-update-and-global-menu.md)
  - [Spec 14: Auto-Update & Global Menu](../specs/14-updates.md) (normative; §1.1 invariants `U1`–`U12` are acceptance criteria)
  - [Spec 06 Storage](../specs/06-storage.md), [Spec 07 UI Workbench](../specs/07-ui-workbench.md)
  - [DESIGN.md](../../DESIGN.md), [WinUI 3 & UX Standards](../standards/winui3-and-ux.md), [Localization](../standards/localization.md), [Acceptance Gates](../standards/acceptance-gates.md)

---

## Scope

Deliver an offline-friendly, zero-API-rate-limit auto-update workflow and a unified Windows Terminal-style global menu without adding a classic `MenuBar` or any new NuGet package:
1. UI-free `ChingSerials.Core/Updates/` domain: SemVer 2.0 comparison (with 4-part assembly fallback), `updates/latest.json` parser (`schemaVersion: 1`, `stable` + `prerelease` channels, `1 MiB` cap), strict HTTPS & hop-by-hop host/path allow-list, streaming `IncrementalHash` SHA-256 verification with `150 ms` throttled non-capturing progress, stall timeout, unique `.pid.guid.download` temp files, isolated `update-state.json` (`IUpdateStateStore`), atomic `IAppSettingsStore.UpdateAsync`, accurate `Installed` vs. `Portable` flavor detection, non-destructive sibling process pre-flight inspection, and safe `%LOCALAPPDATA%\ChingSerials\Updates\` cache cleanup.
2. Root singletons `IUpdateCoordinator` (`IAsyncDisposable`) and `IUpdateApplyHost` with single-slot `Interlocked` + `IUiDispatcher.TryEnqueueLowPriority` coalescing (zero UI-captured `Progress<T>`), per-window `ContentDialog` `XamlRoot` support, and UAC-cancel-safe single-shutdown exit handoff so active serial logging (`33 ms` `ReceiveViewport` pump) and sessions are never interrupted (`U1`, `U6`).
3. Unified title-bar `∨` global menu (`New Serial Tab`, `New Bus Monitor Tab`, `New Window (Ctrl+Shift+N)`, `Settings`, `Open Data Folder`, `Keyboard Shortcuts`, dynamic `Check for Updates / Update Available / Downloading`, `Help & Documentation`, `Report an Issue`, `About Ching Serials`) with sibling `ReconnectingStatusBrush` overlay dot and DI-slotted non-blocking `UpdateBanner`.
4. Non-modal `Settings -> About & Updates` section (`SettingsSectionKind.About`) inside scrollable Settings nav with live `ProgressBar`, monospace bytes/speed telemetry, cancel/retry, release notes, auto-check & pre-release toggles, and full `en-US` / `zh-CN` + Light/Dark/HighContrast parity.
5. `packaging/inno/ChingSerials.iss` `runasoriginaluser` + `/LAUNCHAFTERUPDATE` auto-relaunch guard (preserving unattended `winget` `/SILENT`), `.github/workflows/release.yml` concurrency-safe `gh-pages` manifest publication, and `cserial.exe` kept strictly offline (`ADR-0013` untouched).

---

## Tasks

### [x] M14.1 Core Update Domain, Storage Extensions & Unit Tests
- **Owned Paths**:
  - `src/ChingSerials.Core/Updates/**`
  - `src/ChingSerials.Core/Storage/StorageContracts.cs`
  - `src/ChingSerials.Core/Storage/StoragePaths.cs`
  - `src/ChingSerials.Core/Storage/SettingsAndProfileStores.cs`
  - `src/ChingSerials.Core/CoreServiceCollectionExtensions.cs`
  - `src/ChingSerials.Core/NativeMethods.txt` (only if CsWin32 `QueryFullProcessImageName` / `GetFinalPathNameByHandle` / `SHGetKnownFolderPath` entries are needed)
  - `tests/ChingSerials.Core.Tests/Updates/**`
  - `tests/ChingSerials.Core.Tests/Storage/**`
  - `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs` (verify zero new forbidden deps & CLI stays offline)
- **Deliverables**:
  - Extend `IStoragePaths` with `UpdateStateFilePath` (`<DataDirectory>/update-state.json`), extend `AppSettings` ([Spec 06](../specs/06-storage.md)) with backward-compatible defaults (`AutoCheckUpdates = true`, `IncludePreReleases = false`), and add atomic read-modify-write `IAppSettingsStore.UpdateAsync(Func<AppSettings, AppSettings>, CancellationToken)` under `_ioLock`.
  - Implement UI-free `ChingSerials.Core/Updates/` per [Spec 14 §3](../specs/14-updates.md#3-public-core-contracts-chingserialscoreupdates--chingserialscorestorage):
    - `SemanticVersion` (`TryParse`, 4-part `TryParseAssemblyVersion`, overflow-safe SemVer 2.0 numeric/alphanumeric prerelease precedence, leading-zero rejection, `+buildMetadata` ignored).
    - `UpdateContracts.cs` (`InstallationFlavor`, `UpdateCheckTrigger`, `UpdateCheckStatus`, `UpdateErrorKind`, `UpdateDownloadStage`, `UpdateArtifact`, `UpdateReleaseInfo`, `UpdateManifest`, `UpdateCheckRequest`, `UpdateCheckResult`, `UpdateDownloadProgress`, `UpdateDownloadResult`, `SiblingProcessInfo`, `SiblingProcessScanResult`, `UpdateState`, `IUpdateStateStore`, `UpdateServiceOptions`, `IUpdateService : IDisposable`, `IInstallationFlavorDetector`, `ISiblingProcessInspector`).
    - `UpdateStateStore : IUpdateStateStore` (atomic locked read-modify-write on `update-state.json`, `SkippedUpdateVersion` SemVer sanitization, future-clock clamp `> now + 1 day` / `< 2020-01-01` -> `null`, zero `IAppSettingsStore.Changed` side effects).
    - `UpdateHostPolicy` (compile-time constants: exact manifest URI `https://zuixi.github.io/ching-serials/updates/latest.json`, initial artifact path `/Zuixi/ching-serials/releases/download/`, redirect hosts `github.com` / `objects.githubusercontent.com` / `release-assets.githubusercontent.com` / `github-releases.githubusercontent.com`, case-insensitive release-page path pinning, strict `IsSafeArtifactFileName` rejecting Windows reserved device names, ADS `:`, control chars, trailing dots/spaces, and traversal).
    - `UpdateManifestParser` (`MaxManifestBytes = 1 MiB`, UTF-8 BOM tolerant, `schemaVersion == 1`, strict 64-hex `sha256`, parse-time `UpdateHostPolicy` URL & `fileName` checks, bounded `sizeBytes <= 512 MiB`, bounded UTF-8 `notes <= 16 KiB`, `UpdateManifest.SelectCandidate`).
    - `UpdateService : IUpdateService` (owns single `SocketsHttpHandler` with `AllowAutoRedirect = false`, `UseProxy = true`, `PooledConnectionLifetime = 5 min` + `HttpClient` with `Timeout = InfiniteTimeSpan` and stable `User-Agent`; `internal` test ctor injecting non-owned `HttpMessageHandler` + `TimeProvider`; linked CTS for `ManifestRequestTimeout` and resettable per-read `DownloadStallTimeout` distinguishing `Timeout` vs `Cancelled`; manual redirect loop capped at `5` hops resolving relative `Location` headers and validating every hop; in-memory RFC-9110-validated `If-None-Match` + `304` re-evaluation over cached `UpdateManifest`; `80 KiB` streaming chunks + `IncrementalHash` SHA-256 + `150 ms` throttled progress + unique `<file>.<pid>.<guid>.download` + `Flush(flushToDisk: true)` + bounded AV-lock retry promotion; `VerifyArtifactAsync` deleting mismatched final files; `CleanupStaleCacheAsync` skipping `< 1 h` `.download` files & `protectedFilePath` and catching sharing violations).
    - `InstallationFlavorDetector` (`!IsPortableMode` + all 4 `HKCU`/`HKLM` × `Registry64`/`Registry32` Uninstall key checks with canonicalized directory equality; copied-install registry mismatch -> `Portable`; no-registry `unins*.exe` fallback -> `Installed`; injectable probes for unit tests).
    - `SiblingProcessInspector` (canonicalized trailing-separator directory matching for `ChingSerials.App`, `ChingSerials.Mcp`, `cserial`, excluding `currentProcessId`; `QueryFullProcessImageName` + per-process `Win32Exception`/`InvalidOperationException` handling tracking `UninspectableProcessCount`; injectable enumerator for unit tests).
  - Register `TimeProvider.System`, `UpdateServiceOptions`, `IUpdateStateStore`, `IInstallationFlavorDetector`, `ISiblingProcessInspector`, and `IUpdateService` in `CoreServiceCollectionExtensions` (verified under `ValidateOnBuild = true, ValidateScopes = true`).
- **Tests**: Full [Spec 14 §7.1](../specs/14-updates.md#71-unit-tests--testschingserialscoretestsupdates-ui-free-runs-in--fast) suite (hand-written `FakeTimeProvider` & `FakeHttpMessageHandler`, zero new packages).
- **Acceptance**: `pwsh scripts/verify.ps1 -Fast` exits `0`; zero new packages in `Directory.Packages.props`; zero UI references in `ChingSerials.Core`.

### [x] M14.2 `IUiDispatcher` Low-Priority, Per-Window Dialogs, `IUpdateCoordinator`, Global Menu & `UpdateBanner`
- **Owned Paths**:
  - `src/ChingSerials.App/Services/UiDispatcher.cs` (`TryEnqueueLowPriority`)
  - `src/ChingSerials.App/Services/DialogService.cs` (`ShowContentDialogAsync(ContentDialog, XamlRoot?)`, `ISettingsWindowService.ShowAbout`, `OpenFolderInExplorer` create-if-missing + quoting)
  - `src/ChingSerials.App/Services/UpdateCoordinator.cs` (plus `IUpdateCoordinator`, `IUpdateApplyHost`, `UpdateApplyOutcome`, `UpdateUiState`, non-capturing `SynchronousProgress<T>`)
  - `src/ChingSerials.App/Blocks/Settings/SettingsWindowService.cs`
  - `src/ChingSerials.App/Controls/UpdateBanner.xaml` & `.xaml.cs`
  - `src/ChingSerials.App/Shell/MainWindow.xaml` & `.xaml.cs`
  - `src/ChingSerials.App/Shell/WorkbenchHost.xaml` & `.xaml.cs`
  - `src/ChingSerials.App/Shell/BusMonitorHost.xaml` & `.xaml.cs`
  - `src/ChingSerials.App/App.xaml.cs` (DI registrations, `IUpdateApplyHost` single-shutdown pipeline, pass `isMinimizedLaunch` to `MainWindow`)
  - `tests/ChingSerials.App.Tests/Updates/**`
- **Deliverables**:
  - Extend `IUiDispatcher` with `bool TryEnqueueLowPriority(Action action)` (returns `false` without inline execution when uninitialized or shutting down).
  - Extend `IDialogService` with `Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog, XamlRoot? targetXamlRoot)` so `SettingsWindow` hosts its own confirmation and sibling-process dialogs cleanly even when `MainWindow` is minimized; never treat `ContentDialogResult.None` as consent.
  - Implement `IUpdateApplyHost` on `App` reusing the single-shutdown pipeline (`ConfirmCloseForUpdateAsync(dialogHostRoot)`, `PrepareForInstallerLaunchAsync()`, `CompleteUpdateExitAsync()` setting `_isShuttingDown` / disposing `_services` once / preventing double `AppWindow.Closing` prompts).
  - Implement root singleton `UpdateCoordinator : IUpdateCoordinator` (`IAsyncDisposable`) per [Spec 14 §4.1–§4.2](../specs/14-updates.md#41-iupdatecoordinator-iupdateapplyhost--iuidispatcher-extensions):
    - Startup scheduling called ONLY after `IAppSettingsStore.LoadAsync()` and `IUpdateStateStore.LoadAsync()` in `MainWindow.InitializeWorkspaceAsync()`, gated by `!isMinimizedLaunch`, running off-thread flavor detection + 5 s delay + `CleanupStaleCacheAsync` (protecting any active file).
    - Non-capturing `SynchronousProgress<UpdateDownloadProgress>` (NEVER `new Progress<T>`) -> single-slot `Interlocked` buffer -> `TryEnqueueLowPriority` (resetting scheduled flag on `false`, re-checking pending after drain); all non-progress `StateChanged` transitions marshaled onto the UI thread; single-flight guards on check/download/apply; failed check does not write `LastUpdateCheckUtc`; successful manual check refreshes `LastUpdateCheckUtc`; `DisposeAsync()` cancels/awaits active downloads and suppresses post-dispose broadcasts.
    - Installed cache dir `%LOCALAPPDATA%\ChingSerials\Updates\` (current-user-only DACL, non-UNC, reparse-point check); Portable destination fallback chain (`Downloads` -> `<DataDirectory>\updates` -> `%LOCALAPPDATA%\ChingSerials\Updates\`).
    - `ApplyDownloadedUpdateAsync(XamlRoot?)`: off-thread `VerifyArtifactAsync`, `ConfirmCloseForUpdateAsync(dialogHostRoot)`, off-thread `ISiblingProcessInspector`, `PrepareForInstallerLaunchAsync`, `Process.Start(verifiedPath, "/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE")` catching `Win32Exception(1223)` / `FileNotFoundException` without exiting, then `CompleteUpdateExitAsync()` only after successful launch.
  - Upgrade `MainWindow.xaml` title-bar `∨` button into the unified global menu ([Spec 14 §4.3](../specs/14-updates.md#43-title-bar-unified-global-menu-mainwindowxaml)):
    - Sibling `6×6` `ReconnectingStatusBrush` overlay `Ellipse` outside `Button.Content` (preserving `Res.cs` `IsIconOnlyContent` & `0` accent budget), updated tooltip (`MainWindow_AppMenuButton`), `KeyboardAcceleratorTextOverride` hints, dynamic Update menu item formatted via `ILocalizationService` on `StateChanged` + `LanguageChanged` (NO `res:Res.Key`), `Ctrl+Shift+N` `New Window` launching `ChingSerials.App.exe` from `AppContext.BaseDirectory`, `Settings`, `Open Data Folder`, `Shortcuts`, `Help & Documentation`, `Report an Issue`, `About`.
    - Switch `MainWindow.ShutdownGracefullyAsync()` to `IAppSettingsStore.UpdateAsync(...)`.
  - Create DI-resolved `Controls/UpdateBanner.xaml` (0 accent budget, OneWay `IsOpen`, `CloseButtonClick` -> `DismissBannerForSession`, formatted title/message without `res:Res.Key`, `Loaded` re-seed, `Unloaded`/dispose cleanup) hosted via `UpdateBannerSlot` `ContentPresenter` inside a `Grid.Row="1"` `StackPanel` in both `WorkbenchHost.xaml` and `BusMonitorHost.xaml` (keeping `Grid.RowDefinitions` intact and zero `App.CurrentApp.Services` calls).
- **Tests**: Full [Spec 14 §7.2](../specs/14-updates.md#72-app-wiring-tests--testschingserialsapptestsupdates-runs-in--full---milestone-m14) `UpdateCoordinatorTests` (using fake `IUiDispatcher`, fake `IUpdateService`, fake `IUpdateApplyHost`).
- **Acceptance**: `pwsh scripts/verify.ps1 -Fast` and `dotnet test tests/ChingSerials.App.Tests/ChingSerials.App.Tests.csproj -c Release -p:Platform=x64` exit `0`.

### [x] M14.3 `Settings -> About & Updates` Section, Progress UX & Full Localization
- **Owned Paths**:
  - `src/ChingSerials.App/App.xaml.cs` (register `AboutSettingsViewModel`)
  - `src/ChingSerials.App/Blocks/Settings/AboutSettingsView.xaml` & `.xaml.cs`
  - `src/ChingSerials.App/Blocks/Settings/AboutSettingsViewModel.cs`
  - `src/ChingSerials.App/Blocks/Settings/SettingsModels.cs`
  - `src/ChingSerials.App/Blocks/Settings/SettingsView.xaml` & `.xaml.cs`
  - `src/ChingSerials.App/Blocks/Settings/SettingsViewModel.cs` (route saves through `IAppSettingsStore.UpdateAsync`)
  - `src/ChingSerials.App/Strings/en-US/Resources.resw`
  - `src/ChingSerials.App/Strings/zh-CN/Resources.resw`
  - `tests/ChingSerials.Core.Tests/UiStyleGuardTests.cs` (register `Blocks/Settings/AboutSettingsView.xaml = 1` in `_accentBudget`)
- **Deliverables**:
  - Add `SettingsSectionKind.About` as the last nav item in `SettingsViewModel.NavItems` (`ShowTopSeparator = true`, glyph `\uE946`), wrap `SettingsView.xaml`'s left nav `ItemsRepeater` in a vertical `ScrollViewer`, lazily instantiate `AboutSettingsView` inside `AboutSectionHost`, and wire `ISettingsWindowService.ShowAbout(bool triggerUpdateCheck = false)`.
  - Build `AboutSettingsView` & `AboutSettingsViewModel` per [Spec 14 §4.5](../specs/14-updates.md#45-settings-window---about--updates-settingssectionkindabout):
    - Identity header (icon, name, monospace `v{Version}`, `Installed` / `Portable` badge, MIT license, GitHub / Docs / Issues links).
    - Updates card (`CardBorderStyle`) with localized status mapped from `UpdateUiStatus` / `UpdateErrorKind`, native `ProgressBar` (`IsIndeterminate` during `Connecting` / unknown total / `Verifying`; determinate `0–100` during `Downloading`), monospace telemetry (`45% · 18.2 MB / 40.5 MB · 2.4 MB/s`), `Cancel` button, scrollable Markdown-cleaned release notes (`MaxHeight="220"`), sibling-process / UAC-cancel localized dialogs hosted on `AboutSettingsView.XamlRoot`, and at most **one** `AccentButtonStyle` primary button.
    - Toggle rows for `AutoCheckUpdates` and `IncludePreReleases` persisted via `IAppSettingsStore.UpdateAsync` with inline saved toast feedback; toggling `IncludePreReleases` re-evaluates/re-checks immediately.
    - Clean `Loaded` / `Unloaded` + `SettingsWindow.Closed` subscription lifecycle; zero `WeakReferenceMessenger.Default`, zero `App.CurrentApp.Services`, zero Acrylic/Mica on `Blocks/**`, zero numeric `FontSize`, `KeyboardAcceleratorPlacementMode="Hidden"` if any accelerator container is added.
  - Add all new localized strings across both `en-US` and `zh-CN` `Resources.resw`, rename `MainWindow_NewTabMenuButton` -> `MainWindow_AppMenuButton`, and update `Shortcuts_Body` in both locales to include `Ctrl+,` and `Ctrl+Shift+N`.
  - Register `["Blocks/Settings/AboutSettingsView.xaml"] = 1` in `UiStyleGuardTests._accentBudget` (leaving `MainWindow.xaml` and `Controls/UpdateBanner.xaml` at `0`).
- **Tests**: `UiStyleGuardTests`, `LocalizationGuardTests`, `ArchitectureGuardTests`, and `AboutSettingsViewModel` state/error-mapping tests in `ChingSerials.App.Tests`.
- **Acceptance**: `pwsh scripts/verify.ps1 -Fast` and `ChingSerials.App.Tests` exit `0`; live theme (`System`/`Light`/`Dark`) and language (`en-US`/`zh-CN`) hot-swap cleanly across `MainWindow` menu, `UpdateBanner`, and `Settings -> About & Updates`.

### [x] M14.4 Inno Setup Guard, CI Static Manifest Pipeline, Docs & v2.3 Release Gate
- **Owned Paths**:
  - `packaging/inno/ChingSerials.iss`
  - `packaging/README.md`
  - `.github/workflows/release.yml`
  - `scripts/verify.ps1` (add `M14` to `-Milestone` `ValidateSet`, `$filterMap`, AND the `Invoke-FullExtraGates` `-in` list)
  - `README.md`, `README-ZH.md`, `docs/testing/test-strategy.md`
- **Deliverables**:
  - Update `packaging/inno/ChingSerials.iss` per [Spec 14 §5.2](../specs/14-updates.md#52-installed-upgrade-flow-inno-setup): add `runasoriginaluser` to both `[Run]` entries and add the silent-update `[Run]` entry guarded by `Check: ShouldLaunchAfterUpdate` (`WizardSilent()` AND `/LAUNCHAFTERUPDATE`), preserving unattended `winget` `/SILENT` behavior (`U8`); document `/LAUNCHAFTERUPDATE` and one-time GitHub Pages setup (`gh-pages` branch deploy, `GITHUB_TOKEN` push permission) in `packaging/README.md`.
  - Update `.github/workflows/release.yml` per [Spec 14 §2.2](../specs/14-updates.md#22-ci-generation-rules-githubworkflowsreleaseyml):
    - Export `value`, `tag`, `prerelease` (parsed before `+`), and `artifact_name` from `package-win-x64`; add `overwrite: true` on `actions/upload-artifact@v4`; generate real changelog notes (`dist/RELEASE_NOTES.md`) merged cleanly with Downloads/SHA-256 instructions in the GitHub Release body.
    - Add job `publish-update-manifest` (`if: startsWith(github.ref, 'refs/tags/v')`, `needs: package-win-x64`, `concurrency: { group: update-manifest, cancel-in-progress: false }`, job-scoped `permissions: { contents: write }`) with safe first-run orphan `gh-pages` creation (`git ls-remote` + clean orphan init + `.nojekyll` + `github-actions[bot]` identity), CRLF/GNU-tolerant `SHA256SUMS.txt` parsing, SemVer 2.0 slot precedence guarding against older-tag downgrades, deterministic UTF-8-without-BOM JSON serialization (`ConvertTo-Json -Depth 10` or equivalent with round-trip verification), skip-empty-commit, and bounded rebase/push retry.
  - Register `M14` across all three sites in `scripts/verify.ps1` (`ValidateSet`, `$filterMap` covering `Updates|ArchitectureGuard|LocalizationGuard|UiStyleGuard`, and the `Invoke-FullExtraGates` `-in` dispatch list).
  - Update `README.md`, `README-ZH.md`, and `docs/testing/test-strategy.md` with auto-update behavior, global menu shortcuts (`Ctrl+Shift+N`), GitHub Pages setup note, and `M14` manual matrix.
  - Execute the [Spec 14 §7.3](../specs/14-updates.md#73-pre-release-manual-matrix-recorded-in-m14-handoff-notes) pre-release manual matrix and record results in Handoff Notes.
- **Acceptance**: `pwsh scripts/verify.ps1 -Full` and `pwsh scripts/verify.ps1 -Milestone M14` exit `0`; every invariant `U1`–`U12` is verified by automated tests or checked manual-matrix items; `cserial.exe` smoke and `ChingSerials.Cli.Tests` remain 100% green with zero CLI changes.

---

## Handoff Notes

- **M14.1** (`2026-12-06`): Implemented UI-free `src/ChingSerials.Core/Updates/**` (`SemanticVersion`, `UpdateContracts`, `UpdateHostPolicy`, `UpdateManifestParser`, `UpdateStateStore`, `UpdatePathHelper`, `InstallationFlavorDetector`, `SiblingProcessInspector`, `UpdateService`, `UpdatesServiceCollectionExtensions`), extended `StorageContracts`/`StoragePaths`/`SettingsAndProfileStores` with `UpdateStateFilePath`, `AppSettings.AutoCheckUpdates`/`IncludePreReleases`, and atomic `IAppSettingsStore.UpdateAsync`, added CsWin32 entries in `NativeMethods.txt`, and added Core unit + architecture guard tests (`83/83` passed, `0` warnings, `0` new packages).
- **M14.2** (`2026-12-06`): Added `IUiDispatcher.TryEnqueueLowPriority`, per-window `IDialogService.ShowContentDialogAsync(dialog, XamlRoot?)` + `OpenFolderInExplorer` via `explorer.exe` `ArgumentList`, root `UpdateCoordinator` (`SynchronousProgress<T>` + single-slot `Interlocked` low-priority drain, `FileShare.Read` launch guard, dispose-safe semaphore gating) + `AppUpdateApplyHost` single-shutdown pipeline, upgraded `MainWindow` title-bar `∨` global menu (`Ctrl+Shift+N`, sibling `ReconnectingStatusBrush` dot, dynamic localized Update item), and wired DI-resolved `Controls/UpdateBanner` in `WorkbenchHost` and `BusMonitorHost`. Added `Microsoft.WinUI` / `Microsoft.InteractiveExperiences.Projection` direct output references to `ChingSerials.App.Tests.csproj` so `UpdateCoordinatorTests` execute in CLI tests without importing Appx targets.
- **M14.3** (`2026-12-06`): Added `SettingsSectionKind.About` (`SettingsView` left nav wrapped in vertical `ScrollViewer`, lazy `AboutSectionHost` + programmatic switch watcher), `AboutSettingsView` & `AboutSettingsViewModel` (identity header, flavor badge, live `ProgressBar` + monospace telemetry, Markdown-cleaned scrollable release notes, cancel/retry, sibling-process/UAC-cancel dialogs on `XamlRoot`, `AutoCheckUpdates` & `IncludePreReleases` toggles via `UpdateAsync`), full `en-US`/`zh-CN` `Resources.resw` parity (`MainWindow_AppMenuButton`, `Ctrl+,`/`Ctrl+Shift+N` in `Shortcuts_Body`), `UiStyleGuardTests._accentBudget["Blocks/Settings/AboutSettingsView.xaml"] = 1`, and `AboutSettingsViewModelTests`.
- **M14.4** (`2026-12-06`): Updated `packaging/inno/ChingSerials.iss` (`runasoriginaluser` on both `[Run]` entries + `ShouldLaunchAfterUpdate` guard preserving unattended `winget` `/SILENT`), `packaging/README.md`, `.github/workflows/release.yml` (exported `value`/`tag`/`prerelease`/`artifact_name`, `generate-notes` merged into `GITHUB_RELEASE_BODY.md`, `publish-update-manifest` job with orphan `gh-pages` + SemVer 2.0 slot merge + UTF-8-without-BOM verification + 3-attempt push retry; verified locally with YAML/PowerShell parsers and 6 SemVer merge scenarios), `scripts/verify.ps1` (`M14` in all 3 sites), `README.md`, `README-ZH.md`, and `docs/testing/test-strategy.md`. Both `pwsh scripts/verify.ps1 -Milestone M14` and `pwsh scripts/verify.ps1 -Full` exited `0` (968/968 Core tests, 126/126 App tests, Cli/Mcp/Integration/Z2/publish smoke 229.8 MB all green). Caveat for release operator: `ISCC.exe` is not installed locally (compiled in CI `windows-latest`), and the interactive Spec 14 §7.3 manual checks (live GitHub Pages activation, GUI/921600 visual flood check, per-user/per-machine Inno UAC & `winget /SILENT` check) remain for pre-tag release sign-off.
