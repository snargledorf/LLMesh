#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\artifacts\installer"
#endif

[Setup]
AppId={{8E6B9C4F-2D7A-4A5E-9F3B-6C1E2D8A7B40}
AppName=LLMesh
AppVersion={#AppVersion}
AppVerName=LLMesh {#AppVersion}
AppPublisher=LLMesh
DefaultDirName={autopf}\LLMesh
DefaultGroupName=LLMesh
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=LLMesh-Setup-{#AppVersion}-win-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ChangesEnvironment=yes
UninstallDisplayIcon={app}\LLMesh.exe

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "addtopath"; Description: "Add LLMesh to PATH so you can run 'llmesh' from any terminal"; GroupDescription: "Integration:"
Name: "initconfig"; Description: "Create starter config.json in %APPDATA%\llmesh (if not already present)"; GroupDescription: "Configuration:"
Name: "service_none"; Description: "Do not install as a background service (run 'llmesh up' manually)"; GroupDescription: "Background service:"; Flags: exclusive
Name: "service_user"; Description: "Install as a user background service (Task Scheduler at logon, no admin required)"; GroupDescription: "Background service:"; Flags: exclusive unchecked
Name: "service_system"; Description: "Install as a system Windows Service (starts at boot via SCM, requires all-users install)"; GroupDescription: "Background service:"; Flags: exclusive unchecked; Check: IsAdminInstallMode
Name: "service_start"; Description: "Start the background service immediately after installation"; GroupDescription: "Background service:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\config.sample.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\LLMesh (Start Interactive)"; Filename: "{cmd}"; Parameters: "/k """"{app}\LLMesh.exe"" up"""; WorkingDir: "{app}"; Comment: "Start LLMesh interactively (use for first-time Tailscale login)"

[Run]
Filename: "{app}\LLMesh.exe"; Parameters: "init"; WorkingDir: "{app}"; StatusMsg: "Initializing starter configuration..."; Flags: runhidden waituntilterminated; Tasks: initconfig
Filename: "{app}\LLMesh.exe"; Parameters: "service install"; WorkingDir: "{app}"; StatusMsg: "Installing and starting LLMesh user background service..."; Flags: runhidden waituntilterminated; Tasks: service_user and service_start
Filename: "{app}\LLMesh.exe"; Parameters: "service install --no-start"; WorkingDir: "{app}"; StatusMsg: "Installing LLMesh user background service..."; Flags: runhidden waituntilterminated; Tasks: service_user and not service_start
Filename: "{app}\LLMesh.exe"; Parameters: "service install --system"; WorkingDir: "{app}"; StatusMsg: "Installing and starting LLMesh Windows Service..."; Flags: runhidden waituntilterminated; Check: IsAdminInstallMode; Tasks: service_system and service_start
Filename: "{app}\LLMesh.exe"; Parameters: "service install --system --no-start"; WorkingDir: "{app}"; StatusMsg: "Installing LLMesh Windows Service..."; Flags: runhidden waituntilterminated; Check: IsAdminInstallMode; Tasks: service_system and not service_start
Filename: "{cmd}"; Parameters: "/k """"{app}\LLMesh.exe"" up"""; WorkingDir: "{app}"; Description: "Launch LLMesh interactively now (recommended for first-time Tailscale browser login)"; Flags: postinstall skipifsilent unchecked

[UninstallRun]
Filename: "{app}\LLMesh.exe"; Parameters: "service uninstall"; RunOnceId: "UninstallUserService"; Flags: runhidden waituntilterminated
Filename: "{app}\LLMesh.exe"; Parameters: "service uninstall --system"; RunOnceId: "UninstallSystemService"; Check: IsAdminInstallMode; Flags: runhidden waituntilterminated

[Code]
const
  UserEnvKey = 'Environment';
  SystemEnvKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';

function GetEnvRootKey: Integer;
begin
  if IsAdminInstallMode then
    Result := HKLM
  else
    Result := HKCU;
end;

function GetEnvSubKey: String;
begin
  if IsAdminInstallMode then
    Result := SystemEnvKey
  else
    Result := UserEnvKey;
end;

function NormalizePathEntry(const PathValue: String): String;
begin
  Result := Lowercase(Trim(RemoveBackslashUnlessRoot(PathValue)));
end;

procedure AddAppToPath(const DirPath: String);
var
  CurrentPath: String;
  Remaining: String;
  Entry: String;
  NormalizedTarget: String;
  SemiPos: Integer;
begin
  if not RegQueryStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', CurrentPath) then
    CurrentPath := '';

  NormalizedTarget := NormalizePathEntry(DirPath);
  Remaining := CurrentPath;
  while Remaining <> '' do
  begin
    SemiPos := Pos(';', Remaining);
    if SemiPos > 0 then
    begin
      Entry := Copy(Remaining, 1, SemiPos - 1);
      Delete(Remaining, 1, SemiPos);
    end
    else
    begin
      Entry := Remaining;
      Remaining := '';
    end;

    if NormalizePathEntry(Entry) = NormalizedTarget then
      Exit;
  end;

  if (CurrentPath <> '') and (CurrentPath[Length(CurrentPath)] <> ';') then
    CurrentPath := CurrentPath + ';';

  CurrentPath := CurrentPath + DirPath;
  RegWriteExpandStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', CurrentPath);
end;

procedure RemoveAppFromPath(const DirPath: String);
var
  CurrentPath: String;
  Remaining: String;
  NewPath: String;
  Entry: String;
  NormalizedTarget: String;
  SemiPos: Integer;
  Changed: Boolean;
begin
  if not RegQueryStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', CurrentPath) then
    Exit;

  NormalizedTarget := NormalizePathEntry(DirPath);
  Remaining := CurrentPath;
  NewPath := '';
  Changed := False;

  while Remaining <> '' do
  begin
    SemiPos := Pos(';', Remaining);
    if SemiPos > 0 then
    begin
      Entry := Copy(Remaining, 1, SemiPos - 1);
      Delete(Remaining, 1, SemiPos);
    end
    else
    begin
      Entry := Remaining;
      Remaining := '';
    end;

    if NormalizePathEntry(Entry) = NormalizedTarget then
    begin
      Changed := True;
    end
    else if Entry <> '' then
    begin
      if NewPath <> '' then
        NewPath := NewPath + ';';
      NewPath := NewPath + Entry;
    end;
  end;

  if Changed then
    RegWriteExpandStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', NewPath);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExistingExe: String;
  ResultCode: Integer;
begin
  Result := '';
  ExistingExe := ExpandConstant('{app}\LLMesh.exe');
  if FileExists(ExistingExe) then
  begin
    Exec(ExistingExe, 'service stop', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if IsAdminInstallMode then
      Exec(ExistingExe, 'service stop --system', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
    AddAppToPath(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveAppFromPath(ExpandConstant('{app}'));
end;
