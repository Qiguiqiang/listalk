; The Setup for Windows. Installs for the current user, so nobody has to be an administrator, and into the same place
; every time: the firewall rule and "Start on login" name the program by its path. package.py runs this.
;
; For an update the app starts it with /SILENT /NOCANCEL /RELAUNCH=<its own exe> (UpdateInstaller in Update.cs).

[Setup]
AppId={{5E1C4B0A-7D0B-4B7C-9E57-3C0F6A1D8E42}
AppName={cm:Name}
AppVersion={#Version}
AppVerName={cm:Name} {#Version}
AppPublisher=Gray
AppPublisherURL=https://github.com/Qiguiqiang/listalk
AppSupportURL=https://github.com/Qiguiqiang/listalk/issues
AppUpdatesURL=https://github.com/Qiguiqiang/listalk/releases/latest
VersionInfoVersion={#Version}
VersionInfoProductName=LisTalkCam
VersionInfoDescription=LisTalkCam Setup
OutputBaseFilename=LisTalkCam-{#Version}-Windows-Setup
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
DefaultDirName={autopf}\LisTalkCam
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableFinishedPage=yes
ShowLanguageDialog=no
WizardStyle=modern dynamic windows11
WizardSmallImageFile={#Files}\..\logo.png
WizardSmallImageFileDynamicDark={#Files}\..\logo.png
SetupIconFile=..\..\windows-native\LisTalkCam\listalkcam.ico
UninstallDisplayName={cm:Name}
UninstallDisplayIcon={app}\LisTalkCam.exe
Compression=lzma2/ultra64
LZMANumBlockThreads=1
SolidCompression=yes
; Closed by the script below: the app has things to put in order first.
CloseApplications=no

[Languages]
Name: en; MessagesFile: "compiler:Default.isl"
Name: zh; MessagesFile: "compiler:Default.isl,ChineseSimplified.isl"

; There is no page after this one, so its button says what it does (CurPageChanged).
[Messages]
en.SelectTasksLabel2=Select the additional tasks you would like Setup to perform while installing [name], then click Install.
zh.SelectTasksLabel2=选择您想要安装程序在安装 [name] 时执行的附加任务，然后点击“安装”。

[CustomMessages]
en.Name=LisTalkCam
zh.Name=听说看
en.CloseIt=LisTalkCam is running and has to be closed first. Close it now?
zh.CloseIt=听说看正在运行，要先关闭它才能继续。现在关闭吗？
en.StillOpen=LisTalkCam is still running. Quit it from its icon at the right end of the taskbar, then try again.
zh.StillOpen=听说看还在运行。请先从任务栏右下角的图标退出它，再试一次。
en.ForgetAll=Delete the settings and the paired phones as well?%n%nChoose No if you may come back: after the next installation the phones then connect by themselves.
zh.ForgetAll=要同时删除设置和配对过的手机吗？%n%n以后可能还会用的话，请选「否」。重新安装后，手机会自动连上。

[Tasks]
Name: desktop; Description: "{cm:CreateDesktopIcon}"

[Files]
Source: "{#Files}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\{cm:Name}"; Filename: "{app}\LisTalkCam.exe"
; Not again with every update: people take it away.
Name: "{autodesktop}\{cm:Name}"; Filename: "{app}\LisTalkCam.exe"; Tasks: desktop; Check: IsNoUpdate

[Run]
Filename: "{app}\LisTalkCam.exe"; Flags: nowait; Check: OpensAtTheEnd

[UninstallRun]
Filename: "{app}\LisTalkCam.exe"; Parameters: "--clean-up"; RunOnceId: CleanUp

[Code]
function OpenEvent(Access: Cardinal; Inherit: Boolean; Name: String): Longint; external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Event: Longint): Boolean; external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: Longint): Boolean; external 'CloseHandle@kernel32.dll stdcall';

var
  Installed: Boolean;

{ As in Program.cs. }
function InstanceName: String;
begin
  Result := 'SoundRelay-AirBridge-SingleInstance';
  if GetEnv('LISTALK_PROFILE_DIR') <> '' then Result := Result + '-Test';
end;

function IsGone(Wait: Integer): Boolean;
begin
  while CheckForMutexes(InstanceName) and (Wait > 0) do
  begin
    Sleep(200);
    Wait := Wait - 200;
  end;
  Result := not CheckForMutexes(InstanceName);
end;

{ From 3.4.0 on the app quits when it is asked to. An older one is closed, if the user agrees. }
function CloseApp: Boolean;
var
  Event: Longint;
  Code: Integer;
begin
  Result := IsGone(0);
  if Result then Exit;
  Event := OpenEvent($0002 { EVENT_MODIFY_STATE }, False, InstanceName + '-Quit');
  if Event <> 0 then
  begin
    SetEvent(Event);
    CloseHandle(Event);
    Result := IsGone(20000);
    if Result then Exit;
  end;
  if SuppressibleMsgBox(CustomMessage('CloseIt'), mbConfirmation, MB_YESNO, IDNO) <> IDYES then Exit;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM LisTalkCam.exe /IM AirBridge.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := IsGone(5000);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if not CloseApp then Result := CustomMessage('StillOpen');
end;

function Relaunch: String;
begin
  Result := ExpandConstant('{param:RELAUNCH}');
end;

function IsNoUpdate: Boolean;
begin
  Result := Relaunch = '';
end;

function OpensAtTheEnd: Boolean;
begin
  Result := not WizardSilent or not IsNoUpdate;
end;

procedure CurPageChanged(Page: Integer);
begin
  if Page = wpSelectTasks then WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Step = ssPostInstall then Installed := True;
end;

{ An update that came to nothing: go on with the version that has just been closed. }
procedure DeinitializeSetup;
var
  Code: Integer;
begin
  if not Installed and not IsNoUpdate and IsGone(0) then Exec(Relaunch, '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

function InitializeUninstall: Boolean;
begin
  Result := CloseApp;
  if not Result then SuppressibleMsgBox(CustomMessage('StillOpen'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  if (Step = usPostUninstall) and not UninstallSilent and (GetEnv('LISTALK_PROFILE_DIR') = '') then
    if MsgBox(CustomMessage('ForgetAll'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{localappdata}\LisTalkCam'), True, True, True);
end;
