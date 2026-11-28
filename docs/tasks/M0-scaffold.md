# Milestone M0: Solution Scaffold & Deployment Smoke Gate

- **Status**: `[x] Completed`
- **Dependencies**: None
- **Required Reading**:
  - [AGENTS.md](../../AGENTS.md)
  - [ADR-0001: WinUI 3 Unpackaged](../adr/0001-winui3-unpackaged.md)
  - [Coding & MVVM Standards](../standards/coding-and-mvvm.md)
  - [Test Strategy](../testing/test-strategy.md)

---

## Tasks

### [x] M0.1 Create Solution & Projects (Using Root Build & CPM Locks)
- **Owned Paths**: `ChingSerials.sln`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `src/*/*.csproj`, `tests/*/*.csproj`
- **Prerequisites Already Present**: `.gitignore`, `.editorconfig`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `scripts/verify.ps1`, `.githooks/`.
- **Deliverables**:
  1. Create `ChingSerials.sln` with 4 projects (omit `Version="..."` on all `<PackageReference>` — Central Package Management is already enabled in `Directory.Packages.props`):
     - `src/ChingSerials.Core/ChingSerials.Core.csproj` (`net11.0-windows10.0.19041.0`, references `RJCP.SerialPortStream`, `Microsoft.Windows.CsWin32`; `System.Text.Encoding.CodePages` & `Microsoft.Extensions.DependencyInjection.Abstractions` are inbox in `.NET 11`) — **ZERO WinUI/WindowsAppSDK/WMI packages**.
     - `src/ChingSerials.App/ChingSerials.App.csproj` (`net11.0-windows10.0.19041.0`, `SupportedOSPlatformVersion=10.0.17763.0`, `Platform=x64`, `RuntimeIdentifiers=win-x64`, `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `EnableMsixTooling=true`, references `Microsoft.WindowsAppSDK`, `CommunityToolkit.Mvvm`, `CommunityToolkit.WinUI.Controls.SettingsControls`, `CommunityToolkit.WinUI.Controls.Sizers`, `CommunityToolkit.WinUI.Converters`, `Microsoft.Extensions.DependencyInjection`, `ChingSerials.Core`).
     - `tests/ChingSerials.Core.Tests/ChingSerials.Core.Tests.csproj` (xUnit + `coverlet.collector`).
     - `tests/ChingSerials.IntegrationTests/ChingSerials.IntegrationTests.csproj` (xUnit).
  2. Add MIT `LICENSE` and initial `THIRD-PARTY-NOTICES.md` (crediting `RJCP.SerialPortStream`, `Microsoft.Windows.CsWin32`, `CommunityToolkit`, `Comrade`, `COMDBG`, `diSerial`).
  3. Add minimal `App.xaml` + empty `MainWindow.xaml` shell with DI bootstrap and `en-US` / `zh-CN` placeholder `Resources.resw`.

### [x] M0.2 Add Architecture Dependency Guard Tests & Verify Self-Contained Publish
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
- **Key files created**: `ChingSerials.sln`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `src/ChingSerials.Core` (`CoreServiceCollectionExtensions.cs`), `src/ChingSerials.App` (`App.xaml/.cs`, `app.manifest`, `Shell/MainWindow.xaml/.cs`, `Strings/{en-US,zh-CN}/Resources.resw`), `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`, `tests/ChingSerials.IntegrationTests/{Com0ComFactAttribute,IntegrationSmokeTests}.cs`.
- **Upgrades & caveats**: Upgraded SDK/target framework to `.NET 11` (`net11.0-windows10.0.19041.0`, user-approved); `System.Text.Encoding.CodePages` and `Microsoft.Extensions.DependencyInjection.Abstractions` are inbox in `.NET 11` (no explicit `PackageReference` needed); `SerialPortStream` 3.x NuGet package ID is `RJCP.SerialPortStream` (`3.0.5`); WinUI 3 Release publish embeds `App.xbf`/`MainWindow.xbf` into `resources.pri`, verified by `scripts/verify.ps1`.
- **Gate status**: `pwsh scripts/verify.ps1 -Doctor` and `pwsh scripts/verify.ps1 -Full` both exited `0` (Docs, CPM, Format, Release x64 build, `Core.Tests`, `IntegrationTests` skipped cleanly without com0com, and self-contained `win-x64` publish + launch smoke verified).
