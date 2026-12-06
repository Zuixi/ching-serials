; Ching Serials — Inno Setup installer definition.
; Build (from the repository root, after `pwsh scripts/verify.ps1 -Release`):
;   ISCC.exe /DAppVersion=0.0.6 packaging\inno\ChingSerials.iss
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
;
; v2.2 CLI (M13): `scripts/verify.ps1 -Release` also stages the command-line companion
; `cserial.exe` (plus cserial.dll, cserial.deps.json, and cserial.runtimeconfig.json) beside
; `ChingSerials.App.exe` and `ChingSerials.Mcp.exe` in `publish\win-x64`. The same recursive
; [Files] entry packages it unchanged. The unchecked `addtopath` task below appends `{app}` to
; `Path` ONLY when the user explicitly selects it. The [Code] section performs a safe
; read-modify-write that respects `IsAdminInstallMode()` (per-user `HKCU\Environment` vs all-users
; `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment`), preserves every other
; entry, and broadcasts `WM_SETTINGCHANGE` only when the PATH value actually changed. No
; `[Setup] ChangesEnvironment=yes` directive is used, so installing with the task unticked has
; zero environment side effects (Spec 13 invariant C11).

; v2.3 Auto-Update (M14): In-app upgrades launch the verified setup EXE with
; `/SILENT /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE`. Both `[Run]` entries specify
; `runasoriginaluser` so per-machine elevated upgrades relaunch `ChingSerials.App.exe`
; at medium integrity, while the silent relaunch entry is gated by `ShouldLaunchAfterUpdate`
; (`WizardSilent()` AND `/LAUNCHAFTERUPDATE`) so unattended `winget` `/SILENT` installs
; stay quiet (Spec 14 invariant U8).

#ifndef AppVersion
  #define AppVersion "0.0.6"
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
Name: "addtopath"; Description: "Add cserial to PATH"; GroupDescription: "Command-line companion (cserial):"; Flags: unchecked

[Files]
Source: "{#SourceDirPath}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Ching Serials"; Filename: "{app}\ChingSerials.App.exe"
Name: "{autodesktop}\Ching Serials"; Filename: "{app}\ChingSerials.App.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ChingSerials.App.exe"; Description: "{cm:LaunchProgram,Ching Serials}"; Flags: nowait postinstall skipifsilent runasoriginaluser
Filename: "{app}\ChingSerials.App.exe"; Flags: nowait postinstall runasoriginaluser; Check: ShouldLaunchAfterUpdate

[Code]
const
  CsHwndBroadcast = $FFFF;
  CsWmSettingChange = $001A;
  CsSmtoAbortIfHung = $0002;
  MaxPathLengthGuard = 30000;
  AdvisoryPathLength = 2047;
  UserEnvironmentKey = 'Environment';
  SystemEnvironmentKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';

function SendMessageTimeoutW(
  hWnd: LongWord;
  Msg: LongWord;
  wParam: LongWord;
  lParam: string;
  fuFlags, uTimeout: LongWord;
  var lpdwResult: LongWord): LongWord;
  external 'SendMessageTimeoutW@user32.dll stdcall';

// Trim surrounding whitespace and quotes, strip trailing backslashes, and
// lowercase for a case-insensitive, quote-aware, trailing-"\"
// tolerant comparison (handles the space in "Ching Serials" and both
// {userpf} and "Program Files" install locations).
function NormalizePathEntry(const Entry: string): string;
var
  Value: string;
begin
  Value := Trim(Entry);
  if (Length(Value) >= 2) and (Value[1] = '"') and (Value[Length(Value)] = '"') then
    Value := Trim(Copy(Value, 2, Length(Value) - 2));
  while (Length(Value) > 0) and (Value[Length(Value)] = '\') do
    Delete(Value, Length(Value), 1);
  Result := Lowercase(Value);
end;

// Remove trailing semicolons (and surrounding whitespace) so a rebuilt PATH
// never gains an empty trailing segment.
function TrimTrailingSemicolons(const Entry: string): string;
var
  Value: string;
begin
  Value := Trim(Entry);
  while (Length(Value) > 0) and (Value[Length(Value)] = ';') do
    Delete(Value, Length(Value), 1);
  Result := Value;
end;

// Return the next ';'-delimited segment and advance Remaining past it,
// tolerating empty segments and a trailing ';'.
function NextPathSegment(var Remaining: string): string;
var
  SeparatorIndex: Integer;
begin
  SeparatorIndex := Pos(';', Remaining);
  if SeparatorIndex > 0 then
  begin
    Result := Copy(Remaining, 1, SeparatorIndex - 1);
    Delete(Remaining, 1, SeparatorIndex);
  end
  else
  begin
    Result := Remaining;
    Remaining := '';
  end;
end;

// Append {app} to the environment PATH selected by IsAdminInstallMode().
// Writes the value and broadcasts WM_SETTINGCHANGE only when it actually
// changed; never fails the installation.
procedure AddAppToPath;
var
  RootKey: Integer;
  SubKeyName, CurrentPath, AppDir, NormalizedApp, NewPath: string;
  Remaining, Segment: string;
  MessageResult: LongWord;
  AlreadyPresent: Boolean;
begin
  if IsAdminInstallMode() then
  begin
    RootKey := HKEY_LOCAL_MACHINE;
    SubKeyName := SystemEnvironmentKey;
  end
  else
  begin
    RootKey := HKEY_CURRENT_USER;
    SubKeyName := UserEnvironmentKey;
  end;

  if not RegQueryStringValue(RootKey, SubKeyName, 'Path', CurrentPath) then
    CurrentPath := '';

  AppDir := ExpandConstant('{app}');
  NormalizedApp := NormalizePathEntry(AppDir);

  // Never write or broadcast when {app} is already present.
  AlreadyPresent := False;
  Remaining := CurrentPath;
  while Remaining <> '' do
  begin
    Segment := NextPathSegment(Remaining);
    if NormalizePathEntry(Segment) = NormalizedApp then
    begin
      AlreadyPresent := True;
      Break;
    end;
  end;

  if AlreadyPresent then
  begin
    Log('addtopath: {app} is already present on PATH; no change was made.');
    Exit;
  end;

  CurrentPath := TrimTrailingSemicolons(CurrentPath);
  if CurrentPath = '' then
    NewPath := AppDir
  else
    NewPath := CurrentPath + ';' + AppDir;

  if Length(NewPath) > MaxPathLengthGuard then
  begin
    Log('addtopath: PATH would grow to ' + IntToStr(Length(NewPath)) +
      ' characters (guard: ' + IntToStr(MaxPathLengthGuard) +
      '); skipping PATH update to avoid truncation.');
    SuppressibleMsgBox('The PATH environment variable is already very long. ' +
      'cserial was not added to PATH to avoid truncating it. You can add the ' +
      'installation folder manually.',
      mbInformation, MB_OK, IDOK);
    Exit;
  end;

  if Length(NewPath) > AdvisoryPathLength then
    Log('addtopath: advisory: PATH is ' + IntToStr(Length(NewPath)) +
      ' characters, which exceeds the traditional 2047-character limit; ' +
      'proceeding anyway.');

  if not RegWriteExpandStringValue(RootKey, SubKeyName, 'Path', NewPath) then
  begin
    Log('addtopath: failed to write the PATH environment variable; no broadcast was sent.');
    Exit;
  end;

  SendMessageTimeoutW(CsHwndBroadcast, CsWmSettingChange, 0, 'Environment',
    CsSmtoAbortIfHung, 5000, MessageResult);
  Log('addtopath: appended {app} to PATH and broadcast WM_SETTINGCHANGE.');
end;

// Remove only the {app} entry on uninstall, preserving the original order,
// casing, and quoting of every other PATH entry. Writes and broadcasts only
// when at least one matching entry was actually removed.
procedure RemoveAppFromPath;
var
  RootKey: Integer;
  SubKeyName, CurrentPath, AppDir, NormalizedApp, NewPath: string;
  Remaining, Segment: string;
  MessageResult: LongWord;
  RemovedAny: Boolean;
begin
  if IsAdminInstallMode() then
  begin
    RootKey := HKEY_LOCAL_MACHINE;
    SubKeyName := SystemEnvironmentKey;
  end
  else
  begin
    RootKey := HKEY_CURRENT_USER;
    SubKeyName := UserEnvironmentKey;
  end;

  if not RegQueryStringValue(RootKey, SubKeyName, 'Path', CurrentPath) then
    Exit;
  if CurrentPath = '' then
    Exit;

  AppDir := ExpandConstant('{app}');
  NormalizedApp := NormalizePathEntry(AppDir);
  NewPath := '';
  RemovedAny := False;

  Remaining := CurrentPath;
  while Remaining <> '' do
  begin
    Segment := NextPathSegment(Remaining);

    if NormalizePathEntry(Segment) = NormalizedApp then
      RemovedAny := True
    else if Segment <> '' then
    begin
      if NewPath = '' then
        NewPath := Segment
      else
        NewPath := NewPath + ';' + Segment;
    end;
  end;

  if not RemovedAny then
  begin
    Log('addtopath: {app} was not present on PATH; no change was made.');
    Exit;
  end;

  if not RegWriteExpandStringValue(RootKey, SubKeyName, 'Path', NewPath) then
  begin
    Log('addtopath: failed to write the PATH environment variable during uninstall.');
    Exit;
  end;

  SendMessageTimeoutW(CsHwndBroadcast, CsWmSettingChange, 0, 'Environment',
    CsSmtoAbortIfHung, 5000, MessageResult);
  Log('addtopath: removed {app} from PATH and broadcast WM_SETTINGCHANGE.');
end;

// Re-launch the GUI only during explicit in-app silent updates (/SILENT /LAUNCHAFTERUPDATE).
// Unattended winget or scripted /SILENT installs without /LAUNCHAFTERUPDATE remain quiet (Spec 14 U8).
function ShouldLaunchAfterUpdate: Boolean;
var
  Index: Integer;
begin
  Result := False;
  if not WizardSilent() then
    Exit;
  for Index := 1 to ParamCount do
  begin
    if CompareText(ParamStr(Index), '/LAUNCHAFTERUPDATE') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
    AddAppToPath;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveAppFromPath;
end;
