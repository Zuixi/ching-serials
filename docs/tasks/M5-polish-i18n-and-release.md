# Milestone M5: Polish, Localization Audit, CI & v1.0 Release

- **Status**: `[ ] Not Started`
- **Dependencies**: `M4` complete
- **Required Reading**:
  - [Localization Standards](../standards/localization.md)
  - [WinUI 3 & UX Standards](../standards/winui3-and-ux.md)
  - [Test Strategy](../testing/test-strategy.md)

---

## Tasks

### [ ] M5.1 Complete `zh-CN` / `en-US` Localization Parity & Settings Dialog
- **Owned Paths**: `src/ChingSerials.App/Strings/**`, `src/ChingSerials.App/Blocks/Settings/**`, `tests/ChingSerials.Core.Tests/LocalizationParityTests.cs`
- **Deliverables**:
  - Audit every XAML and ViewModel file for zero hardcoded user-facing strings.
  - Automated parity test verifying `en-US/Resources.resw` and `zh-CN/Resources.resw` contain the exact same set of non-empty keys.
  - Settings view supporting System / English / Simplified Chinese switching, Theme (System / Light / Dark), Font Size, Enter-to-Send preference, Buffer Cap, and Portable Mode status + "Open Data Folder" button.

### [ ] M5.2 UX Polish, Cold-Start Audit & Accessibility
- **Owned Paths**: `src/ChingSerials.App/**`
- **Deliverables**:
  - Verify minimum window size (`720 × 480`), high-DPI scaling (`100%`, `125%`, `150%`, `200%`), Light/Dark theme contrast, and Win10 fallback backdrop.
  - Verify cold startup budget (`< 600 ms` warm / `< 1200 ms` cold) and lazy `IToolPanel` instantiation.
  - Verify every shortcut in [WinUI 3 & UX Standards §3](../standards/winui3-and-ux.md#3-keyboard-first-shortcuts-mandatory-v10-map).

### [ ] M5.3 GitHub Actions CI, Release Packaging & Final Verification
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
```

## Handoff Notes
*(To be filled by executing agent upon completion.)*
