; Windows installer. Build with scripts\build-installer.ps1: it publishes the app and the camera source into
; dist\stage and compiles this file with /DAppVersion and /DStageDir.

; ---- Product identity. Renaming the product = edit this block and windows\src\Product.cs ------------------
#define ProductName "Webcam Link"
#define Publisher   "Saiteja Motukuri"
; Never change AppId: an upgrade finds the installed copy by it.
#define AppId       "{{CDCEF0D9-F900-4EE1-9C78-88179A6B63D4}"
; User data folder (%LOCALAPPDATA%) and HKCU Run value: Product.Id in Product.cs.
#define ProductId   "WebcamLink"
; -------------------------------------------------------------------------------------------------------------

; Internal names the app keeps across renames (must match App.xaml.cs and the tray project).
#define AppExe       "IPhoneCam.Tray.exe"
#define InstanceName "Local\IPhoneCam.Tray"
; Value pre-rename builds wrote under HKCU Run (Product.LegacyId).
#define LegacyRunValue "IPhoneCam"

#ifndef StageDir
  #define StageDir "..\dist\stage"
#endif
#ifndef AppVersion
  #define AppVersion GetVersionNumbersString(StageDir + "\app\" + AppExe)
#endif

[Setup]
AppId={#AppId}
AppName={#ProductName}
AppVersion={#AppVersion}
AppVerName={#ProductName} {#AppVersion}
AppPublisher={#Publisher}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#ProductName}
VersionInfoCompany={#Publisher}
; Per-machine: the Frame Server (LOCAL SERVICE) must be able to read the camera source DLL.
PrivilegesRequired=admin
DefaultDirName={autopf}\{#ProductName}
DisableDirPage=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 11: virtual cameras (MFCreateVirtualCamera) need build 22000.
MinVersion=10.0.22000
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=..\dist
OutputBaseFilename={#ProductId}-Setup-{#AppVersion}-x64
SetupIconFile=..\windows\src\IPhoneCam.Tray\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#ProductName}
UsedUserAreasWarning=no

[Tasks]
Name: startatlogin; Description: "Start {#ProductName} when I sign in (the camera is only there while it runs)"

[Files]
Source: "{#StageDir}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\scripts\register-source.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
; The camera source goes in through register-source.ps1 (it copies, grants LOCAL SERVICE, registers, restarts the
; Frame Server, and copes with the old DLL still being loaded on an upgrade), so it is only unpacked to {tmp} here.
Source: "{#StageDir}\source\IPhoneCam.Source.dll"; DestDir: "{tmp}\Source"
Source: "{#StageDir}\source\LICENSE-VCamNetSample.txt"; DestDir: "{tmp}\Source"

[Icons]
Name: "{autoprograms}\{#ProductName}"; Filename: "{app}\{#AppExe}"

[Registry]
; Same value the app's own "Start at login" switch writes.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#ProductId}"; \
    ValueData: """{app}\{#AppExe}"" --minimized"; Tasks: startatlogin; Flags: uninsdeletevalue
; Start-at-login of a pre-rename build: replaced by the value above.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#LegacyRunValue}"; Flags: deletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "Open {#ProductName} now"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallDelete]
Type: filesandordirs; Name: "{app}\Source"

[Code]
const
  EVENT_MODIFY_STATE = $0002;
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  CableUrl = 'https://vb-audio.com/Cable/';

function OpenEvent(Access: Cardinal; Inherit: Integer; Name: String): Cardinal;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: Cardinal): Integer;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: Cardinal): Integer;
  external 'CloseHandle@kernel32.dll stdcall';

var
  CablePage: TOutputMsgWizardPage;

function AppRunning: Boolean;
begin
  Result := CheckForMutexes('{#InstanceName}');
end;

{ Asks the running app to quit (the same event "IPhoneCam.Tray.exe --quit" sets) and waits up to 15 s. }
function QuitApp: Boolean;
var
  H: Cardinal;
  I: Integer;
begin
  H := OpenEvent(EVENT_MODIFY_STATE, 0, '{#InstanceName}.Quit');
  if H <> 0 then
  begin
    SetEvent(H);
    CloseHandle(H);
  end;
  for I := 1 to 60 do
  begin
    if not AppRunning then Break;
    Sleep(250);
  end;
  Result := not AppRunning;
end;

function PowerShell(Params: String): Integer;
begin
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\register-source.ps1') + '" ' + Params,
    '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

{ The tray app plays the phone's mic into the "CABLE Input" render device. }
function CableInstalled: Boolean;
var
  Keys: TArrayOfString;
  I: Integer;
  Root, Name: String;
  State: Cardinal;
begin
  Result := False;
  Root := 'SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render';
  if not RegGetSubkeyNames(HKLM, Root, Keys) then Exit;
  for I := 0 to GetArrayLength(Keys) - 1 do
    if RegQueryDWordValue(HKLM, Root + '\' + Keys[I], 'DeviceState', State) and (State = 1) then
      if RegQueryStringValue(HKLM, Root + '\' + Keys[I] + '\Properties', '{a45c254e-df1c-4efd-8020-67d146a850e0},2', Name) then
        if Pos('CABLE Input', Name) > 0 then
        begin
          Result := True;
          Exit;
        end;
end;

procedure OpenCablePage(Sender: TObject);
var
  Code: Integer;
begin
  ShellExecAsOriginalUser('open', CableUrl, '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

procedure InitializeWizard;
var
  B: TNewButton;
begin
  CablePage := CreateOutputMsgPage(wpSelectTasks, 'The microphone needs VB-CABLE',
    'The camera works without it. The phone''s microphone needs one free extra.',
    '{#ProductName} plays the phone''s microphone into VB-CABLE, a free virtual audio cable from VB-Audio. ' +
    'It is not installed on this PC, and {#ProductName} may not include it.' + #13#10#13#10 +
    'To use the microphone: download VB-CABLE, run its setup as administrator and restart Windows. ' +
    'Then pick "CABLE Output" as the microphone in your apps.' + #13#10#13#10 +
    'You can do this before or after finishing this setup.');
  B := TNewButton.Create(CablePage);
  B.Parent := CablePage.Surface;
  B.Caption := 'Open the VB-CABLE download page';
  B.Width := ScaleX(240);
  B.Height := ScaleY(27);
  B.Top := CablePage.SurfaceHeight - B.Height - ScaleY(8);
  B.OnClick := @OpenCablePage;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (CablePage <> nil) and (PageID = CablePage.ID) and CableInstalled;
end;

{ Upgrade in place: the running app holds its files open, so ask it to quit first. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if AppRunning and not QuitApp then
    Result := '{#ProductName} is still running. Quit it (tray icon, right-click, Quit), then run Setup again.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    WizardForm.StatusLabel.Caption := 'Registering the virtual camera...';
    Code := PowerShell('-From "' + ExpandConstant('{tmp}\Source') + '" -InstallDir "' + ExpandConstant('{app}\Source') + '"');
    if Code <> 0 then
      SuppressibleMsgBox('The virtual camera could not be registered (code ' + IntToStr(Code) + '). ' +
        'The preview and the microphone still work. Running Setup again usually fixes it.' + #13#10#13#10 +
        'Details: ' + ExpandConstant('{%TEMP}') + '\iphonecam-register-source.log', mbError, MB_OK, IDOK);
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := not AppRunning or QuitApp;
  if not Result then
    MsgBox('{#ProductName} is still running. Quit it (tray icon, right-click, Quit), then uninstall again.', mbError, MB_OK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Cmd: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    { while register-source.ps1 is still on disk: unregister, restart the Frame Server, delete the DLL }
    PowerShell('-Unregister -InstallDir "' + ExpandConstant('{app}\Source') + '"');
    { the app's own "Start at login" switch may have written the Run value too: remove it if it points here }
    if RegQueryStringValue(HKCU, RunKey, '{#ProductId}', Cmd) and
       (Pos(Lowercase(ExpandConstant('{app}')), Lowercase(Cmd)) > 0) then
      RegDeleteValue(HKCU, RunKey, '{#ProductId}');
  end;
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    if MsgBox('Also remove your {#ProductName} settings and phone pairings?' + #13#10 +
      'Choose No to keep them for a later reinstall.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{localappdata}\{#ProductId}'), True, True, True);
end;
