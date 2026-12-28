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
PrivilegesRequired=admin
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
Name: "addtopath"; Description: "Add LLMesh to system PATH so you can run 'llmesh' from any terminal"; GroupDescription: "Integration:"
Name: "initconfig"; Description: "Create starter config.json (if not already present)"; GroupDescription: "Configuration:"
Name: "installservice"; Description: "Install LLMesh as a Windows Service (starts at boot with automatic restart on failure)"; GroupDescription: "Windows Service:"; Flags: unchecked
Name: "service_start"; Description: "Start the LLMesh Windows Service immediately after installation"; GroupDescription: "Windows Service:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\config.sample.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Run]
Filename: "{cmd}"; Parameters: "/k """"{app}\LLMesh.exe"" login"""; WorkingDir: "{app}"; Description: "Sign in to Tailscale now (connects to the running LLMesh Windows Service)"; Flags: postinstall skipifsilent runasoriginaluser; Check: ShouldPromptServiceLogin
Filename: "{cmd}"; Parameters: "/k """"{app}\LLMesh.exe"" up"""; WorkingDir: "{app}"; Description: "Launch LLMesh interactively now (user mode)"; Flags: postinstall skipifsilent unchecked runasoriginaluser; Check: not ShouldPromptServiceLogin

[UninstallRun]
Filename: "{app}\LLMesh.exe"; Parameters: "service uninstall"; RunOnceId: "UninstallSystemService"; Flags: runhidden waituntilterminated

[Code]
const
  SystemEnvKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';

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
  if not RegQueryStringValue(HKLM, SystemEnvKey, 'Path', CurrentPath) then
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
  RegWriteExpandStringValue(HKLM, SystemEnvKey, 'Path', CurrentPath);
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
  if not RegQueryStringValue(HKLM, SystemEnvKey, 'Path', CurrentPath) then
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
    RegWriteExpandStringValue(HKLM, SystemEnvKey, 'Path', NewPath);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExistingExe: String;
  ResultCode: Integer;
begin
  Result := '';
  ExistingExe := ExpandConstant('{app}\LLMesh.exe');
  if FileExists(ExistingExe) then
    Exec(ExistingExe, 'service stop', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function ShouldPromptServiceLogin: Boolean;
begin
  Result := WizardIsTaskSelected('installservice') and WizardIsTaskSelected('service_start');
end;

procedure RunPostInstallAction(const ExePath, Params, ActionLabel: String; const RunElevated: Boolean);
var
  ResultCode: Integer;
  Ok: Boolean;
begin
  if RunElevated then
    Ok := Exec(ExePath, Params, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode)
  else
    Ok := ExecAsOriginalUser(ExePath, Params, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode);

  if ((not Ok) or (ResultCode <> 0)) and (not WizardSilent) then
    MsgBox(ActionLabel + ' failed (exit code ' + IntToStr(ResultCode) + '). You can retry from a terminal by running:' + #13#10 + #13#10 + '  llmesh ' + Params, mbError, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ExePath: String;
  ConfigPath: String;
  StartFlag: String;
begin
  if CurStep <> ssPostInstall then
    Exit;

  ExePath := ExpandConstant('{app}\LLMesh.exe');
  ConfigPath := ExpandConstant('{commonappdata}\LLMesh\config.json');

  if WizardIsTaskSelected('addtopath') then
    AddAppToPath(ExpandConstant('{app}'));

  if WizardIsTaskSelected('installservice') then
  begin
    if WizardIsTaskSelected('service_start') then
      StartFlag := ''
    else
      StartFlag := ' --no-start';

    RunPostInstallAction(ExePath, 'service install --config "' + ConfigPath + '"' + StartFlag, 'Installing LLMesh Windows Service', True);
  end
  else if WizardIsTaskSelected('initconfig') then
  begin
    RunPostInstallAction(ExePath, 'init', 'Creating starter configuration', False);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveAppFromPath(ExpandConstant('{app}'));
end;
