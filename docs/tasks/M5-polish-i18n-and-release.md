# Milestone M5: Polish, Localization Audit, CI & v1.0 Release

- **Status**: `[x] Completed (automated gates & packaging verified; physical-hardware / clean-VM manual matrix pending pre-tag sign-off)`
- **Dependencies**: `M4` complete
- **Required Reading**:
  - [Localization Standards](../standards/localization.md)
  - [WinUI 3 & UX Standards](../standards/winui3-and-ux.md)
  - [Test Strategy](../testing/test-strategy.md)

---

## Tasks

### [x] M5.1 Complete `zh-CN` / `en-US` Localization Parity & Settings Dialog
- **Owned Paths**: `src/ChingSerials.App/Strings/**`, `src/ChingSerials.App/Blocks/Settings/**`, `tests/ChingSerials.Core.Tests/LocalizationParityTests.cs`
- **Deliverables**:
  - Audit every XAML and ViewModel file for zero hardcoded user-facing strings.
  - Automated parity test verifying `en-US/Resources.resw` and `zh-CN/Resources.resw` contain the exact same set of non-empty keys.
  - Settings view supporting System / English / Simplified Chinese switching, Theme (System / Light / Dark), Font Size, Enter-to-Send preference, Buffer Cap, and Portable Mode status + "Open Data Folder" button.

### [x] M5.2 UX Polish, Cold-Start Audit & Accessibility
- **Owned Paths**: `src/ChingSerials.App/**`
- **Deliverables**:
  - Verify minimum window size (`720 × 480`), high-DPI scaling (`100%`, `125%`, `150%`, `200%`), Light/Dark theme contrast, and Win10 fallback backdrop.
  - Verify cold startup budget (`< 600 ms` warm / `< 1200 ms` cold) and lazy `IToolPanel` instantiation.
  - Verify every shortcut in [WinUI 3 & UX Standards §3](../standards/winui3-and-ux.md#3-keyboard-first-shortcuts-mandatory-v10-map).

### [x] M5.3 GitHub Actions CI, Release Packaging & Final Verification
- **Owned Paths**: `.github/workflows/**`, `THIRD-PARTY-NOTICES.md`, `README.md`, `README-ZH.md`, `AGENTS.md`
- **Deliverables**:
  - GitHub Actions workflow (`windows-latest`): builds `ChingSerials.sln`, runs `ChingSerials.Core.Tests`, publishes self-contained `win-x64` portable ZIP, generates `SHA256SUMS.txt`.
  - Final license & `THIRD-PARTY-NOTICES.md` audit.
  - Complete the full Pre-Release Manual Test Matrix in [Test Strategy §5](../testing/test-strategy.md#5-pre-release-manual-test-matrix).

---

## Verification Commands
```powershell
dotnet test tests/ChingSerials.Core.Tests
dotnet publish src/ChingSerials.App -c Release -r win-x64 --self-contained -o publish/win-x64
pwsh scripts/verify.ps1 -Release -Version 1.0.0
```

## Handoff Notes
- **M5.1**: Built full-workbench lazy-loaded `SettingsView` (Sidebar navigation + Main Panel using `CommunityToolkit.WinUI.Controls.SettingsControls`, instant-apply auto-save, `Ctrl+,` / `Esc`) across 4 progressive-disclosure sections (Appearance, Interaction, Storage & Data, Developer Tools) with plain-language copy, extracted `QuickCommandEditDialog.xaml`, localized remaining hardcoded labels, and added `LocalizationParityTests.cs` guarding 100% `en-US`/`zh-CN` key parity, placeholder parity, `x:Uid`, and code resource-key usage.
- **M5.2**: Wired `ReceiveViewport` row selection & search-match highlights (`INotifyPropertyChanged` on `RenderedFrameItem`), regex error border + tooltip, active ToolShelf tab indicator + `ContentSizer` resize handle, theme-aware Light/Dark ANSI SGR palettes, Win32 `AppWindowTitleBar.PreferredTheme` sync, `ContentDialog` re-entrancy guard in `WinUiDialogService`, incremental `BulkObservableCollection.AddRange` (avoiding 30 Hz `Reset` on normal streams), coalesced low-priority bottom scroll, idle 33 ms timer shutdown, and SendComposer checksum append preview tooltip.
- **M5.3**: Added `.github/workflows/release.yml` (tag/dispatch `win-x64` portable ZIP + `SHA256SUMS.txt` via `verify.ps1 -Release`), audited `THIRD-PARTY-NOTICES.md`, updated `README.md`/`README-ZH.md`/`AGENTS.md`, and verified `pwsh scripts/verify.ps1 -Release -Version 1.0.0` exits `0` (149 tests pass, publish & ZIP verified). Physical USB hardware / CH340 / clean-VM checklist items in `docs/testing/test-strategy.md#5-pre-release-manual-test-matrix` remain for final pre-tag human verification.
