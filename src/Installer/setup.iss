#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef Stage
  #define Stage "..\..\cache\setup-1.0.0"
#endif
#ifndef OutDir
  #define OutDir "..\..\release\1.0.0"
#endif
#define AppExe "AntigravityCleaner.exe"

[Setup]
AppId=confizhou666.AntigravityCleaner
AppName=Antigravity Cleaner
AppVersion={#AppVersion}
AppPublisher=confizhou666
AppPublisherURL=https://github.com/confizhou666/antigravity-cleaner
AppSupportURL=https://github.com/confizhou666/antigravity-cleaner/issues
AppUpdatesURL=https://github.com/confizhou666/antigravity-cleaner/releases
AppCopyright=Copyright (c) 2026 confizhou666
VersionInfoVersion={#AppVersion}.0
VersionInfoProductVersion={#AppVersion}
VersionInfoCompany=confizhou666
VersionInfoCopyright=Copyright (c) 2026 confizhou666
UninstallDisplayName=Antigravity Cleaner {#AppVersion}
AppMutex=Local\AntigravityCleaner-Apply
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={localappdata}\Programs\Antigravity Cleaner
DefaultGroupName=Antigravity Cleaner
DisableProgramGroupPage=yes
DisableDirPage=no
DisableWelcomePage=no
ShowLanguageDialog=auto
SetupIconFile=..\app.ico
UninstallDisplayIcon={app}\{#AppExe}
WizardStyle=modern dynamic
WizardImageFile={#Stage}\welcome.png
WizardSmallImageFile={#Stage}\logo.png
OutputDir={#OutDir}
OutputBaseFilename=AntigravityCleaner-{#AppVersion}-Setup
; The embedded EXE already uses EnableCompressionInSingleFile=true so installed size stays ~63 MB.
Compression=zip

[Languages]
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Messages]
zh.WelcomeLabel2=将为当前用户安装 [name/ver]，无需另装 .NET。%n%n首次启动只扫描，不删除文件。自动清理默认关闭。%n%n卸载时会保留设置、白名单和备份。
en.WelcomeLabel2=Install [name/ver] for your account. The .NET runtime is included.%n%nThe first scan is read-only. Automatic cleanup is off by default.%n%nUninstalling keeps your settings, keep list and backups.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"

[Files]
Source: "{#Stage}\app\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\installer-docs\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\installer-docs\docs\QUICKSTART.md"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "{#Stage}\installer-docs\docs\QUICKSTART.zh-CN.md"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\Antigravity Cleaner"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,Antigravity Cleaner}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\Antigravity Cleaner"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,Antigravity Cleaner}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Clean transient parse cache on uninstall while preserving keep_ids.txt, ui_prefs.json, backups, logs, and state.json.
Type: filesandordirs; Name: "{app}\cache"

[Code]
function StripOuterQuotes(const S: String): String;
begin
  Result := Trim(S);
  if (Length(Result) >= 2) and (Result[1] = '"') and (Result[Length(Result)] = '"') then
    Result := Trim(Copy(Result, 2, Length(Result) - 2));
end;

function IsDirOrAncestorWritable(Dir: String): Boolean;
var
  ProbeDir, ProbeFile: String;
begin
  Result := False;
  ProbeDir := RemoveBackslashUnlessRoot(Trim(Dir));
  while (ProbeDir <> '') and (not DirExists(ProbeDir)) do
  begin
    if ExtractFileDir(ProbeDir) = ProbeDir then Exit;
    ProbeDir := ExtractFileDir(ProbeDir);
  end;
  if not DirExists(ProbeDir) then Exit;
  ProbeFile := AddBackslash(ProbeDir) + '.agc-setup-probe-' + GetDateTimeString('yyyymmddhhnnss', #0, #0) + '.tmp';
  if SaveStringToFile(ProbeFile, 'ok', False) then
  begin
    DeleteFile(ProbeFile);
    Result := True;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Msg: String;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    if not IsDirOrAncestorWritable(WizardDirValue) then
    begin
      if ActiveLanguage = 'zh' then
        Msg := '所选安装目录当前账号无法写入（例如 Program Files）。' + #13#10 +
               'Antigravity Cleaner 需要在程序目录保存保护名单、设置与索引备份，请选择当前用户可写的目录（推荐默认路径）。'
      else
        Msg := 'The selected folder is not writable by your user account (for example, Program Files).' + #13#10 +
               'Antigravity Cleaner stores your keep list, settings, and index backups beside the app. Please choose a user-writable folder.';
      MsgBox(Msg, mbError, MB_OK);
      Result := False;
    end;
  end;
end;

// The portable copy may own the same task. Remove only our installed action.
procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Service, Folder, Actions, Action: Variant;
  TaskExe, TaskArgs: String;
begin
  if Step <> usUninstall then Exit;
  try
    Service := CreateOleObject('Schedule.Service');
    Service.Connect();
    Folder := Service.GetFolder('\');
    Actions := Folder.GetTask('AntigravityAutoCleaner').Definition.Actions;
    if Actions.Count <> 1 then Exit;
    Action := Actions.Item(1);
    TaskExe := '';
    if (not VarIsNull(Action.Path)) and (not VarIsEmpty(Action.Path)) then
      TaskExe := StripOuterQuotes(Action.Path);
    TaskArgs := '';
    if (not VarIsNull(Action.Arguments)) and (not VarIsEmpty(Action.Arguments)) then
      TaskArgs := Trim(Action.Arguments);
    if (CompareText(TaskExe, ExpandConstant('{app}\{#AppExe}')) = 0) and
       ((Pos('--auto ', TaskArgs) = 1) or (CompareText(TaskArgs, '--auto') = 0)) then
      Folder.DeleteTask('AntigravityAutoCleaner', 0);
  except
    Log('Scheduled task absent or unavailable: ' + GetExceptionMessage);
  end;
end;
