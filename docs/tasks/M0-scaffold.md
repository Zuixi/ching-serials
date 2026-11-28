# Milestone M0: Solution Scaffold & Deployment Smoke Gate

- **Status**: `[ ] Not Started`
- **Dependencies**: None
- **Required Reading**:
  - [AGENTS.md](../../AGENTS.md)
  - [ADR-0001: WinUI 3 Unpackaged](../adr/0001-winui3-unpackaged.md)
  - [Coding & MVVM Standards](../standards/coding-and-mvvm.md)
  - [Test Strategy](../testing/test-strategy.md)

---

## Tasks

### [ ] M0.1 Create Solution & Projects (Using Root Build & CPM Locks)
- **Owned Paths**: `ChingSerials.sln`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `src/*/*.csproj`, `tests/*/*.csproj`
- **Prerequisites Already Present**: `.gitignore`, `.editorconfig`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `scripts/verify.ps1`, `.githooks/`.
- **Deliverables**:
  1. Create `ChingSerials.sln` with 4 projects (omit `Version="..."` on all `<PackageReference>` — Central Package Management is already enabled in `Directory.Packages.props`):
     - `src/ChingSerials.Core/ChingSerials.Core.csproj` (`net10.0-windows10.0.19041.0`, references `SerialPortStream`, `System.Text.Encoding.CodePages`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Windows.CsWin32`) — **ZERO WinUI/WindowsAppSDK/WMI packages**.
     - `src/ChingSerials.App/ChingSerials.App.csproj` (`net10.0-windows10.0.19041.0`, `SupportedOSPlatformVersion=10.0.17763.0`, `Platform=x64`, `RuntimeIdentifiers=win-x64`, `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `EnableMsixTooling=true`, references `Microsoft.WindowsAppSDK`, `CommunityToolkit.Mvvm`, `CommunityToolkit.WinUI.Controls.SettingsControls`, `CommunityToolkit.WinUI.Controls.Sizers`, `CommunityToolkit.WinUI.Converters`, `Microsoft.Extensions.DependencyInjection`, `ChingSerials.Core`).
     - `tests/ChingSerials.Core.Tests/ChingSerials.Core.Tests.csproj` (xUnit + `coverlet.collector`).
     - `tests/ChingSerials.IntegrationTests/ChingSerials.IntegrationTests.csproj` (xUnit).
  2. Add MIT `LICENSE` and initial `THIRD-PARTY-NOTICES.md` (crediting `SerialPortStream`, `Microsoft.Windows.CsWin32`, `CommunityToolkit`, `Comrade`, `COMDBG`, `diSerial`).
  3. Add minimal `App.xaml` + empty `MainWindow.xaml` shell with DI bootstrap and `en-US` / `zh-CN` placeholder `Resources.resw`.

### [ ] M0.2 Add Architecture Dependency Guard Tests & Verify Self-Contained Publish
- **Owned Paths**: `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`, `AGENTS.md` (Build & Run section)
- **Deliverables**:
  1. `ArchitectureGuardTests` verifying `ChingSerials.Core` does NOT reference `Microsoft.WindowsAppSDK`, `Microsoft.UI.*`, `System.Management`, or `System.IO.Ports`.
  2. Run `pwsh scripts/verify.ps1 -Full` and confirm exit code `0` (includes Release build, `Core.Tests`, and self-contained publish check asserting `.exe`, `resources.pri`, and `.xbf` assets).
  3. Update the `Build & run` section of `AGENTS.md` with exact verified commands.

---

## Verification Commands
```powershell
pwsh scripts/verify.ps1 -Doctor
pwsh scripts/verify.ps1 -Full
```

## Handoff Notes
*(To be filled by executing agent upon completion.)*
