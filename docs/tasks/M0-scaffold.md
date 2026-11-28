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

### [ ] M0.1 Create Solution, Projects & `Directory.Build.props`
- **Owned Paths**: `ChingSerials.sln`, `Directory.Build.props`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `.gitignore`, `src/*/*.csproj`, `tests/*/*.csproj`
- **Deliverables**:
  1. Populate `.gitignore` for .NET / WinUI 3 (`bin/`, `obj/`, `.vs/`, `publish/`, `*.user`).
  2. Create `Directory.Build.props` enforcing `Nullable=enable`, `ImplicitUsings=enable`, `LangVersion=latest`, `AnalysisLevel=latest-recommended`.
  3. Create `ChingSerials.sln` with 4 projects:
     - `src/ChingSerials.Core/ChingSerials.Core.csproj` (`net10.0-windows10.0.19041.0`, references `SerialPortStream` `>= 3.0.5`, `System.Text.Encoding.CodePages`, `Microsoft.Extensions.DependencyInjection.Abstractions`) — **ZERO WinUI/WindowsAppSDK/WMI packages**.
     - `src/ChingSerials.App/ChingSerials.App.csproj` (`net10.0-windows10.0.19041.0`, `SupportedOSPlatformVersion=10.0.17763.0`, `Platform=x64`, `RuntimeIdentifiers=win-x64`, `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `EnableMsixTooling=true`, references `Microsoft.WindowsAppSDK`, `CommunityToolkit.Mvvm`, `Microsoft.Extensions.DependencyInjection`, `ChingSerials.Core`).
     - `tests/ChingSerials.Core.Tests/ChingSerials.Core.Tests.csproj` (xUnit).
     - `tests/ChingSerials.IntegrationTests/ChingSerials.IntegrationTests.csproj` (xUnit).
  4. Add MIT `LICENSE` and initial `THIRD-PARTY-NOTICES.md` (crediting `SerialPortStream`, `Comrade`, `COMDBG`, `diSerial`).
  5. Add minimal `App.xaml` + empty `MainWindow.xaml` shell with DI bootstrap and `en-US` / `zh-CN` placeholder `Resources.resw`.

### [ ] M0.2 Add Architecture Dependency Guard Tests & Verify Self-Contained Publish
- **Owned Paths**: `tests/ChingSerials.Core.Tests/ArchitectureGuardTests.cs`, `AGENTS.md` (Build & Run section)
- **Deliverables**:
  1. `ArchitectureGuardTests` verifying `ChingSerials.Core` does NOT reference `Microsoft.WindowsAppSDK`, `Microsoft.UI.*`, `System.Management`, or `System.IO.Ports`.
  2. Verify `dotnet publish src/ChingSerials.App -c Release -r win-x64 --self-contained` succeeds and produces `.pri` / `.xbf` assets alongside `ChingSerials.App.exe`.
  3. Update the `Build & run` section of `AGENTS.md` with exact verified commands.

---

## Verification Commands
```powershell
dotnet build ChingSerials.sln -c Release -p:Platform=x64
dotnet test tests/ChingSerials.Core.Tests
dotnet publish src/ChingSerials.App -c Release -r win-x64 --self-contained
```

## Handoff Notes
*(To be filled by executing agent upon completion.)*
