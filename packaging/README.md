# Packaging & Distribution

Ching Serials ships three artifacts from the same verified `publish/win-x64` output. That folder
contains the GUI (`ChingSerials.App.exe`), the MCP companion (`ChingSerials.Mcp.exe`), and the
command-line companion (`cserial.exe`, with `cserial.dll`, `cserial.deps.json`, and
`cserial.runtimeconfig.json`), so both the portable ZIP and the installer EXE include all three
executables.

The three artifacts are:

| Artifact | Produced by | Notes |
|---|---|---|
| Portable ZIP | `pwsh scripts/verify.ps1 -Release` | Primary, no-install artifact (`dist/ChingSerials-<ver>-win-x64-portable.zip`) |
| Installer EXE | `ISCC.exe /DAppVersion=<ver> packaging/inno/ChingSerials.iss` | Per-user Inno Setup wrapper, registers an uninstaller (`dist/ChingSerials-<ver>-win-x64-setup.exe`) |
| Microsoft Store MSIX | `pwsh packaging/msix/build-msix.ps1 -Version <ver>` | Packaged MSIX (`dist/ChingSerials-<ver>-win-x64.msix`) + Partner Center upload bundle (`dist/ChingSerials-<ver>-win-x64.msixupload` containing `.msix` + `.appxsym`) |
| Checksums | `verify.ps1 -Release` + `release.yml` | `dist/SHA256SUMS.txt` covers the portable ZIP locally and both the portable ZIP and setup EXE in CI |
| winget manifest | `release.yml` `publish-winget` job | Submits the installer EXE to `microsoft/winget-pkgs` |

## Installer

Requires [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`ISCC.exe`, pre-installed on GitHub
`windows-latest`). Build after a release publish:

```powershell
pwsh scripts/verify.ps1 -Release -Version 0.0.7
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DAppVersion=0.0.7 packaging\inno\ChingSerials.iss
```

Output: `dist/ChingSerials-<ver>-win-x64-setup.exe`. The installer is per-user by default
(`PrivilegesRequired=lowest`), matching the unpackaged WinUI 3 model, and closes any running
instance cleanly during upgrades (`CloseApplications=yes`). Only the built-in English wizard
language (`compiler:Default.isl`) is declared so stock Inno Setup 6 installations compile without
requiring unofficial `.isl` language packs.

## Command-line companion (`cserial.exe`) and PATH

`cserial.exe` is staged beside the GUI and MCP executables, so both the portable ZIP and the
installer contain it. Portable ZIP users run it by full path (for example
`.\ChingSerials-0.0.7-win-x64\cserial.exe ls`) or add the extracted folder to `PATH` manually.

The installer exposes an **unchecked** task, "Add cserial to PATH" (task name `addtopath`), under
the "Command-line companion (cserial):" group. It is off by default and changes nothing unless the
user selects it. When selected:

- **Per-user install** (`PrivilegesRequired=lowest`, the default) appends `{app}` to
  `HKCU\Environment\Path`.
- **All-users install** (chosen through `PrivilegesRequiredOverridesAllowed=dialog`) appends `{app}`
  to `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment\Path`, so an over-the-shoulder
  elevation never writes into an administrator account's `HKCU`.
- The current value is read and rewritten with `RegWriteExpandStringValue`. Existing entries retain
  their order, casing, and quoting; a missing or empty `Path` is handled without introducing a
  leading `;`; matching is case-insensitive, quote-aware, and tolerant of trailing `\` and `;`.
- `WM_SETTINGCHANGE` is broadcast with `SendMessageTimeoutW` **only when the PATH value actually
  changed** (already present = no write and no broadcast; a PATH would exceed 30,000 characters =
  non-fatal skip with a notice). The header `[Setup]` section deliberately does **not** use
  `ChangesEnvironment=yes`, so installing with the task unticked has zero environment side effects.
- Uninstall removes only the `{app}` entry (again broadcasting only when something was removed),
  preserving every other `Path` entry.

For unattended installs, opt in explicitly; omitting the task leaves PATH untouched:

```powershell
# Fresh silent install with PATH opt-in
ChingSerials-0.0.7-win-x64-setup.exe /SILENT /TASKS="addtopath"

# Upgrade or modify an existing install, merging the task with the user's earlier choices
ChingSerials-0.0.7-win-x64-setup.exe /SILENT /MERGETASKS="addtopath"
```

## In-app silent upgrades (`/LAUNCHAFTERUPDATE`)

Installed builds perform in-app upgrades by downloading and verifying the SHA-256 of
`ChingSerials-<ver>-win-x64-setup.exe` into `%LOCALAPPDATA%\ChingSerials\Updates\`, closing active
sessions cleanly, and launching:

```powershell
ChingSerials-<ver>-win-x64-setup.exe /SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE
```

- Both `[Run]` entries in `packaging/inno/ChingSerials.iss` use `runasoriginaluser` so per-machine
  upgrades never relaunch `ChingSerials.App.exe` elevated.
- The silent relaunch `[Run]` entry is guarded by `Check: ShouldLaunchAfterUpdate` (requiring both
  `WizardSilent()` and `/LAUNCHAFTERUPDATE`), so unattended `winget` or scripted `/SILENT` /
  `/VERYSILENT` installs do **not** auto-launch the GUI.

## Static update manifest & GitHub Pages setup

On every `v*` tag push, the `Release` workflow's `publish-update-manifest` job computes artifact
sizes and SHA-256 digests from the verified release bundle and publishes
`updates/latest.json` to the repository's `gh-pages` branch (creating an orphan `gh-pages` branch
with `.nojekyll` on the first run).

One-time repository setup to serve `https://zuixi.github.io/ching-serials/updates/latest.json`:

1. Ensure GitHub Actions `GITHUB_TOKEN` has **Read and write permissions** (or job-level
   `contents: write`, already declared on `publish-update-manifest`).
2. After the first tag push creates the `gh-pages` branch, open **Settings -> Pages**, select
   **Deploy from a branch**, choose branch **`gh-pages`** and folder **`/ (root)`**, and save.
3. Verify `https://zuixi.github.io/ching-serials/updates/latest.json` returns HTTP `200` with
   `schemaVersion: 1` and valid 64-character lowercase SHA-256 digests for both `installer` and
   `portable`.

## winget automation

The `Release` workflow's `publish-winget` job is **opt-in** and only runs when both are configured
in the repository:

1. **Secret** `WINGET_TOKEN` — a classic PAT with `public_repo` scope for the `winget-pkgs` fork.
2. **Variable** `WINGET_PUBLISH` — set to `true` to enable submission.
3. **Variable** `WINGET_PACKAGE_IDENTIFIER` — manifest id (default `Zuixi.ChingSerials`); must match
   the publisher identity reserved on `winget-pkgs`.

The job submits stable (non-prerelease) releases' `ChingSerials-*-setup.exe` and tags the manifest with the
release version. If the variables are unset or the release is a pre-release (`-alpha`/`-beta`/`-rc`), the job is skipped.

## Microsoft Store MSIX packaging

Ching Serials supports an opt-in packaged MSIX build mode (`-p:StorePackage=true`, see
[ADR-0015](../docs/adr/0015-microsoft-store-msix-packaging.md)) that bundles `ChingSerials.App.exe`,
`ChingSerials.Mcp.exe`, and `cserial.exe` into a single `runFullTrust` `.msix` package alongside a
Partner Center `.msixupload` archive (containing `.msix` + `.appxsym` PDB symbols).

### Visual assets

All 45 MSIX scale/targetsize PNG icons (`src/ChingSerials.App/Assets/Store/`) and the Partner
Center listing logos (`packaging/msix/store-listing/StoreListingLogo-300x300.png` and
`AppIcon-1024x1024.png`) are generated from the canonical vector brand mark (`docs/assets/logo.svg`):

```powershell
pwsh packaging/msix/generate-store-assets.ps1
```

### Local MSIX build & sideload verification

```powershell
# Build unsigned MSIX + .msixupload ready for Microsoft Partner Center
pwsh packaging/msix/build-msix.ps1 -Version 2.3.0

# Build and self-sign for local sideload testing (Add-AppxPackage)
pwsh packaging/msix/build-msix.ps1 -Version 2.3.0 -SelfSign
```

When installed from an MSIX package:
- **Single-Application Store Manifest** declares `<Application Id="App">` (`ChingSerials.App.exe`)
  with `AppExecutionAlias` `ching-serials.exe` and zero `AppListEntry="none"` entries (Partner
  Center rejects `AppListEntry="none"` as a headless app without a `HeadlessAppBypass` waiver).
  Store users can connect AI assistants directly via the built-in loopback HTTP MCP server
  (`http://127.0.0.1:11228/mcp`), while full `cserial` PATH / stdio MCP workflows remain available
  via the Inno Setup installer, `winget`, and Portable ZIP.
- **Store-managed updates** (`InstallationFlavor.Store`) disable external GitHub update checks and
  downloads cleanly, routing users to Microsoft Store instead.
- **Physical data folder** resolves to `%LOCALAPPDATA%\Packages\<PFN>\LocalCache\Local\ChingSerials`
  so Explorer ("Open Data Folder") and the packaged app access the exact same directory.

### Partner Center & GitHub Actions configuration

After reserving the app name in Microsoft Partner Center, configure these optional repository
variables so `.github/workflows/release.yml`'s `package-msix-win-x64` job stamps your exact Store
identity into every release's `.msixupload` artifact:

1. `MSIX_IDENTITY_NAME` — Package/Identity/Name from Partner Center (default `wenqing-zhong.Ching-Serials`).
2. `MSIX_PUBLISHER` — Package/Identity/Publisher `CN=...` from Partner Center (default `CN=2EF60133-655B-499D-A464-F12173D60CF1`).
3. `MSIX_PUBLISHER_DISPLAY_NAME` — Package/Properties/PublisherDisplayName (default `wenqing-zhong`).
4. `MSIX_DISPLAY_NAME` — Reserved app DisplayName in Partner Center (default `Ching-Serials`).
5. `MSIX_STORE_PRODUCT_ID` — 12-character Store Product ID (default `9P1MBJD6RSV5`) so "Open Microsoft Store"
   opens the app's exact Store product page instead of Downloads & Updates.

Privacy Policy URL for Partner Center submission (published automatically to `gh-pages` from
`packaging/msix/privacy.html`): `https://zuixi.github.io/ching-serials/privacy.html`.
