# ADR-0015: Microsoft Store MSIX Packaging, Store-Managed Updates & AppExecutionAlias Companion Exposure

- **Status**: Accepted
- **Date**: 2026-12-06
- **Amends**: [ADR-0001](0001-winui3-unpackaged.md) (adds an opt-in MSIX packaged build mode alongside the default unpackaged self-contained builds); [ADR-0014](0014-auto-update-and-global-menu.md) (adds `InstallationFlavor.Store` to disable self-updating inside Microsoft Store packages).

## Context

Ching Serials previously distributed exclusively as unpackaged self-contained `win-x64` artifacts (Portable ZIP + Inno Setup installer + optional `winget` manifest). Publishing to the Microsoft Store unlocks Microsoft-managed Authenticode signing (eliminating Windows SmartScreen warnings for unsigned open-source builds), automatic block-map delta updates, clean uninstalls, and zero-PATH-pollution command-line registration via `AppExecutionAlias`.

However, shipping a multi-executable WinUI 3 hardware workbench (`ChingSerials.App.exe`, `ChingSerials.Mcp.exe`, `cserial.exe`) as an MSIX package introduces five concrete constraints that must be addressed without regressing Portable ZIP, Inno Setup, or `winget` workflows:

1. **Dual-mode build requirement**: `ChingSerials.App.csproj` must remain `WindowsPackageType=None` by default for Portable/Inno builds and existing quality gates, while supporting `WindowsPackageType=MSIX` (`-p:StorePackage=true`) so Windows App SDK compiles in packaged mode with embedded SxS WinRT registrations and full MRT visual-asset indexing.
2. **Microsoft Store update compliance**: Store policies prohibit MSIX packages from downloading or executing external installers outside the Store. When running under package identity, M14's static-manifest checker and installer/portable downloader must be suppressed cleanly.
3. **Versioned `WindowsApps` install paths**: MSIX installs binaries under `C:\Program Files\WindowsApps\<PackageFullName>\`, which changes on every version upgrade. Hard-coding `AppContext.BaseDirectory` into MCP client configurations (Claude Code, Cursor, VS Code, WSL2) breaks integrations on the very first Store update, and `cserial.exe` cannot mutate user `PATH`.
4. **AppData filesystem virtualization (VFS)**: MSIX redirects writes to `%LOCALAPPDATA%\ChingSerials` into `%LOCALAPPDATA%\Packages\<PFN>\LocalCache\Local\ChingSerials`, causing non-packaged `explorer.exe` ("Open Data Folder") to open an empty unvirtualized directory unless the physical backing path is resolved explicitly.
5. **Packaged MCP relay launch & integrity**: When `ChingSerials.Mcp.exe` launches `ChingSerials.App.exe` via Explorer (`IShellDispatch2.ShellExecute`) to escape an AI host's Job Object, invoking the raw binary inside `WindowsApps` may fail or drop package identity. Furthermore, Microsoft Store signs the `.msix` container via `AppxSignature.p7x` rather than guaranteeing identical embedded PE Authenticode certs on every companion binary.

## Decision

1. **Dual-Mode Packaging (`StorePackage=true`)**:
   - Keep `WindowsPackageType=None` as the default in `src/ChingSerials.App/ChingSerials.App.csproj` so `verify.ps1`, Portable ZIP, Inno Setup, and `winget` are unchanged.
   - Add `-p:StorePackage=true` mode switching `WindowsPackageType=MSIX`, including `Assets/Store/**/*.png` (45 multi-scale and `targetsize` / `unplated` / `lightunplated` PNGs generated from canonical `docs/assets/logo.svg`), passing a parameterized `Package.appxmanifest`, and optionally stamping `AssemblyMetadata("StoreProductId", ...)`.
   - Keep `WindowsAppSDKSelfContained=true` by default so self-contained WinRT activation manifests are embedded directly into `ChingSerials.App.exe`, eliminating external Framework Package prerequisites.
   - Declare `EntryPoint="Windows.FullTrustApplication"` with `rescap:Capability Name="runFullTrust"`, `internetClient`, `privateNetworkClientServer`, and both `<Resource Language="en-US" />` and `<Resource Language="zh-CN" />`.
   - Package all three executables (`ChingSerials.App.exe`, `ChingSerials.Mcp.exe`, `cserial.exe`) inside one `.msix` sharing the same `.NET 11` runtime (with `ChingSerials.Core.dll` SHA-256 parity enforced), strip `.pdb` files into `.appxsym`, and assemble a Partner Center `.msixupload` archive via `packaging/msix/build-msix.ps1`.

2. **UI-Free Package Identity Detection (`WindowsPackageIdentity`) & Physical Storage Paths**:
   - Add `ChingSerials.Core/Storage/WindowsPackageIdentity.cs` using pure `kernel32.dll` `[LibraryImport]` calls (`GetCurrentPackageFullName`, `GetCurrentPackageFamilyName`, `GetCurrentPackagePath`) — zero WinRT or Windows App SDK references in `ChingSerials.Core` or `ChingSerials.Cli`.
   - When `StoragePaths` detects a non-empty `PackageFamilyName`, disable Portable mode and resolve `DataDirectory` directly to the physical MSIX VFS backing path `%LOCALAPPDATA%\Packages\<PFN>\LocalCache\Local\ChingSerials`. All three packaged executables and external tools (`explorer.exe`) agree on the exact same real directory without double virtualization.

3. **Store-Compliant Update Isolation (`InstallationFlavor.Store`)**:
   - Extend `InstallationFlavor` with `Store = 2`. `InstallationFlavorDetector` checks `WindowsPackageIdentity.Current.IsPackaged` first and returns `Store`.
   - In `Store` mode, `UpdateCoordinator` performs zero network checks, zero downloads, and zero cache cleanup; `AboutSettingsViewModel` hides GitHub auto-check/prerelease toggles, displays the Microsoft Store badge and managed-update copy, and routes the primary button to `ms-windows-store://pdp/?productid=<id>` (or `ms-windows-store://downloadsandupdates` when no ProductId is embedded); `MainWindow`'s global menu updates its label accordingly.

4. **Store-Compliant Single `<Application>` Manifest & `AppExecutionAlias` Policy**:
   - Microsoft Partner Center rejects any `<Application>` element carrying `AppListEntry="none"` as a "headless app" unless the Store app has a special `HeadlessAppBypass` waiver, and `makeappx.exe` allows at most one `windows.appExecutionAlias` extension per `<Application>`.
   - Therefore, standard Store MSIX packages declare a **single** visible `<Application Id="App">` entry (`ChingSerials.App.exe`) with the `ching-serials.exe` `AppExecutionAlias` (preserving package identity on multi-window launches and avoiding extra Start Menu tiles that flash console windows during Store certification).
   - `AiMcpSettingsViewModel` checks whether `ChingSerials.Mcp.exe` has an active `AppExecutionAlias` (e.g., if a future Store submission obtains the `HeadlessAppBypass` waiver) and otherwise falls back cleanly to the installed path; Store users who want zero-path AI integration can use the built-in loopback HTTP MCP transport (`http://127.0.0.1:11228/mcp`).
   - `MainWindow.LaunchNewWindow()` and `DetachedGuiLauncher`'s Explorer fallback prefer the `ching-serials.exe` execution alias when packaged so spawned GUI windows preserve package identity.
   - `GuiExecutableValidator` trusts sibling `ChingSerials.App.exe` when both the relay and target live inside the current immutable `PackageInstallPath` (still rejecting reparse points and non-`.exe` targets).

5. **Privacy Policy & CI Packaging**:
   - Maintain a local-first privacy policy in `docs/privacy.md` and `packaging/msix/privacy.html`, published to `https://zuixi.github.io/ching-serials/privacy.html` alongside `updates/latest.json` on `gh-pages`, and linked from `Settings -> About`.
   - Add `package-msix-win-x64` to `.github/workflows/release.yml` using optional repository variables (`MSIX_IDENTITY_NAME`, `MSIX_PUBLISHER`, `MSIX_PUBLISHER_DISPLAY_NAME`, `MSIX_STORE_PRODUCT_ID`) to produce Store-ready `.msix` and `.msixupload` workflow artifacts on every release.

## Consequences

- **Positive**: Zero SmartScreen warnings via Microsoft Store signing; automatic delta updates; zero-PATH `cserial` and version-proof MCP configuration via `AppExecutionAlias`; zero regressions to Portable ZIP, Inno Setup, `winget`, Core isolation, or CLI offline guarantees; zero new NuGet packages.
- **Trade-offs**: Uninstalling a Microsoft Store MSIX clears `Packages\<PFN>\LocalCache`; users migrating from unpackaged builds or planning clean uninstalls should back up settings from the Data Folder. Store builds require Partner Center identity values (`MSIX_IDENTITY_NAME`, `MSIX_PUBLISHER`, `MSIX_STORE_PRODUCT_ID`) to be configured once the app name is reserved.

## References

- [ADR-0001](0001-winui3-unpackaged.md) · [ADR-0013](0013-cli-companion-exe-and-terminal-passthrough.md) · [ADR-0014](0014-auto-update-and-global-menu.md)
- [Spec 06: Storage](../specs/06-storage.md) · [Spec 14: Auto-Update & Global Menu](../specs/14-updates.md)
- [Privacy Policy](../privacy.md) · [Packaging Guide](../../packaging/README.md)
