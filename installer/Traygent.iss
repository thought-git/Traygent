; Traygent Windows 11 Installer (Inno Setup 6+)
; Build via: iscc /DAppVersion=1.0.2 /DSourceDir="..\dist\staging\core" /DOutputDir="..\dist" installer\Traygent.iss

#ifndef AppVersion
  #define AppVersion "1.0.2"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\staging\core"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{4B7E2D91-9C4A-4A88-B215-6D3F8A1E7C04}
AppName=Traygent
AppVersion={#AppVersion}
AppPublisher=Traygent Contributors
AppSupportURL=https://github.com/thought-git/Traygent
DefaultDirName={code:GetDefaultInstallDir}
DefaultGroupName=Traygent
AllowNoIcons=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=Traygent-v{#AppVersion}-win-x64-Setup
SetupIconFile=..\ui\Traygent.UI\Assets\Traygent.ico
UninstallDisplayIcon={app}\Traygent.exe
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"; InfoBeforeFile: "NOTICE_ZH.txt"
Name: "english"; MessagesFile: "compiler:Default.isl"; InfoBeforeFile: "NOTICE_EN.txt"

[CustomMessages]
chinesesimplified.AutoStartTask=登录 Windows 时自动启动 Traygent
chinesesimplified.StartupGroup=启动项：
chinesesimplified.LaunchNow=立即启动 Traygent
chinesesimplified.RemoveUserData=是否同时删除 Traygent 的用户数据（已安装的组件、偏好设置、导入字体与历史记录）？
english.AutoStartTask=Launch Traygent automatically when signing in to Windows
english.StartupGroup=Startup:
english.LaunchNow=Launch Traygent now
english.RemoveUserData=Do you also want to delete Traygent user data (installed components, preferences, fonts, and history)?

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:AutoStartTask}"; GroupDescription: "{cm:StartupGroup}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Traygent"; Filename: "{app}\Traygent.exe"
Name: "{group}\Uninstall Traygent"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Traygent"; Filename: "{app}\Traygent.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Traygent"; ValueData: """{app}\Traygent.exe"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\Traygent.exe"; Description: "{cm:LaunchNow}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/F /IM Traygent.exe /T"; Flags: runhidden; RunOnceId: "KillTraygentUI"
Filename: "taskkill.exe"; Parameters: "/F /IM dock-hub.exe /T"; Flags: runhidden; RunOnceId: "KillTraygentHub"

[Code]
const
  UninstallSubKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{4B7E2D91-9C4A-4A88-B215-6D3F8A1E7C04}_is1';

function GetDefaultInstallDir(Param: String): String;
var
  PrevDir: String;
begin
  if RegQueryStringValue(HKLM, UninstallSubKey, 'InstallLocation', PrevDir) and (PrevDir <> '') then
  begin
    Result := RemoveBackslashUnlessRoot(PrevDir);
    exit;
  end;
  if RegQueryStringValue(HKCU, UninstallSubKey, 'InstallLocation', PrevDir) and (PrevDir <> '') then
  begin
    Result := RemoveBackslashUnlessRoot(PrevDir);
    exit;
  end;
  Result := ExpandConstant('{autopf}\Traygent');
end;

procedure KillRunningTraygentProcesses();
var
  ResultCode: Integer;
begin
  Exec('taskkill.exe', '/F /IM Traygent.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /IM dock-hub.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /IM dock-hook.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(600);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillRunningTraygentProcesses();
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    // Clean up legacy per-user (HKCU) uninstall entry from v1.0.0/v1.0.1 so Apps & Features has no duplicate.
    RegDeleteKeyIncludingSubkeys(HKCU, UninstallSubKey);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\Traygent');
    if DirExists(DataDir) then
    begin
      if MsgBox(ExpandConstant('{cm:RemoveUserData}') + #13#10 + DataDir, mbConfirmation, MB_YESNO) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
