# Packaging & Distribution

Ching Serials ships three artifacts from the same verified `publish/win-x64` output:

| Artifact | Produced by | Notes |
|---|---|---|
| Portable ZIP | `pwsh scripts/verify.ps1 -Release` | Primary, no-install artifact (`dist/ChingSerials-<ver>-win-x64-portable.zip`) |
| Installer EXE | `ISCC.exe /DAppVersion=<ver> packaging/inno/ChingSerials.iss` | Per-user Inno Setup wrapper, registers an uninstaller (`dist/ChingSerials-<ver>-win-x64-setup.exe`) |
| Checksums | `verify.ps1 -Release` + `release.yml` | `dist/SHA256SUMS.txt` covers the portable ZIP locally and both the portable ZIP and setup EXE in CI |
| winget manifest | `release.yml` `publish-winget` job | Submits the installer EXE to `microsoft/winget-pkgs` |

## Installer

Requires [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`ISCC.exe`, pre-installed on GitHub
`windows-latest`). Build after a release publish:

```powershell
pwsh scripts/verify.ps1 -Release -Version 0.0.1-alpha.1
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DAppVersion=0.0.1-alpha.1 packaging\inno\ChingSerials.iss
```

Output: `dist/ChingSerials-<ver>-win-x64-setup.exe`. The installer is per-user by default
(`PrivilegesRequired=lowest`), matching the unpackaged WinUI 3 model, and closes any running
instance cleanly during upgrades (`CloseApplications=yes`). Only the built-in English wizard
language (`compiler:Default.isl`) is declared so stock Inno Setup 6 installations compile without
requiring unofficial `.isl` language packs.

## winget automation

The `Release` workflow's `publish-winget` job is **opt-in** and only runs when both are configured
in the repository:

1. **Secret** `WINGET_TOKEN` — a classic PAT with `public_repo` scope for the `winget-pkgs` fork.
2. **Variable** `WINGET_PUBLISH` — set to `true` to enable submission.
3. **Variable** `WINGET_PACKAGE_IDENTIFIER` — manifest id (default `Zuixi.ChingSerials`); must match
   the publisher identity reserved on `winget-pkgs`.

The job submits stable (non-prerelease) releases' `ChingSerials-*-setup.exe` and tags the manifest with the
release version. If the variables are unset or the release is a pre-release (`0.x` or `-alpha`/`-beta`/`-rc`), the job is skipped.
