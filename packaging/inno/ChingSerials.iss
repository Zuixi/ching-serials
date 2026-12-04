; Ching Serials — Inno Setup installer definition.
; Build (from the repository root, after `pwsh scripts/verify.ps1 -Release`):
;   ISCC.exe /DAppVersion=0.0.4 packaging\inno\ChingSerials.iss
; Optional overrides:
;   /DSourceDirPath=..\..\publish\win-x64   /DOutputDir=..\..\dist
; The portable ZIP remains the primary artifact; this installer simply wraps the
; same self-contained publish output and registers an uninstaller.
;
; v2.1 MCP: `scripts/verify.ps1 -Release` stages the AI MCP companion
; `ChingSerials.Mcp.exe` (plus ChingSerials.Mcp.dll, the .deps.json/.runtimeconfig.json, and
; ChingSerials.Mcp.Protocol.dll) beside `ChingSerials.App.exe` in `publish\win-x64`. The recursive
; [Files] entry below packages that staged bundle unchanged, so AI clients that launch
; `ChingSerials.Mcp.exe` over stdio (or `--headless`) find it next to the GUI executable.

#ifndef AppVersion
  #define AppVersion "0.0.4"
#endif

#ifndef SourceDirPath
  #define SourceDirPath "..\..\publish\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\dist"
#endif

[Setup]
AppId={{B4B7C0A1-6D2F-4C6B-9F2A-3E8D5A1C7B90}
AppName=Ching Serials
AppVersion={#AppVersion}
AppPublisher=Ching Serials
AppPublisherURL=https://github.com/Zuixi/ching-serials
AppSupportURL=https://github.com/Zuixi/ching-serials/issues
AppUpdatesURL=https://github.com/Zuixi/ching-serials/releases
LicenseFile=..\..\LICENSE
DefaultDirName={autopf}\Ching Serials
DefaultGroupName=Ching Serials
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=ChingSerials-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\..\src\ChingSerials.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\ChingSerials.App.exe
CloseApplications=yes
RestartApplications=no
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

[Languages]
; Official Inno Setup 6 ships Default.isl (English); unofficial language packs are omitted so stock CI builds reliably.
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDirPath}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Ching Serials"; Filename: "{app}\ChingSerials.App.exe"
Name: "{autodesktop}\Ching Serials"; Filename: "{app}\ChingSerials.App.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ChingSerials.App.exe"; Description: "{cm:LaunchProgram,Ching Serials}"; Flags: nowait postinstall skipifsilent
