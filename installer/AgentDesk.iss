; AgentDesk 安装器（Inno Setup）
; 构建走 tools\build-installer.ps1，它会传 /DMyAppVersion 和 /DStageDir
; 这里只描述"装什么、装到哪、装完做什么"，不碰业务逻辑。

#define MyAppName "AgentDesk"
#ifndef MyAppVersion
  #define MyAppVersion "0.1.1"
#endif
#ifndef StageDir
  #define StageDir "..\artifacts\stage-setup"
#endif
#define MyAppPublisher "AgentDesk"
#define MyAppURL "https://github.com/XLNC-L/AgentDesk"
#define MyAppExeName "AgentDesk.exe"

[Setup]
AppId={{B6D2A5C1-7F1E-4C8B-9A62-2E7C4A1D9E35}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} 安装程序
DefaultDirName={localappdata}\AgentDesk
DefaultGroupName=AgentDesk
DisableProgramGroupPage=yes
DisableDirPage=no
; 默认个人安装：装到 %LOCALAPPDATA%，不弹权限对话框、不弹 UAC。
; 确实要给所有用户装，用 setup.exe /ALLUSERS（会请求提权）。
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
OutputDir=..\dist
OutputBaseFilename=AgentDesk-{#MyAppVersion}-setup
SetupIconFile=..\src\AgentDesk.Desktop\Assets\AgentDesk.ico
UninstallDisplayIcon={app}\app\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=no
RestartApplications=no
AllowNoIcons=yes

[Languages]
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: checkedonce
Name: "startupicon"; Description: "开机自动启动（只启动控制台，不会自己建会话）"; GroupDescription: "启动："; Flags: unchecked

[Files]
Source: "{#StageDir}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\README.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\CHANGELOG.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\revert-rules.ps1"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\AgentDesk"; Filename: "{app}\app\{#MyAppExeName}"; WorkingDir: "{app}\app"; IconFilename: "{app}\app\{#MyAppExeName}"
Name: "{autodesktop}\AgentDesk"; Filename: "{app}\app\{#MyAppExeName}"; WorkingDir: "{app}\app"; IconFilename: "{app}\app\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AgentDesk"; ValueData: """{app}\app\{#MyAppExeName}"""; Tasks: startupicon; Flags: uninsdeletevalue

[Run]
Filename: "{app}\app\{#MyAppExeName}"; Description: "现在启动 AgentDesk"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im AgentDesk.exe /im AgentDesk.Host.exe /im AgentDesk.Agent.exe /im agentdesk-mcp.exe"; Flags: runhidden; RunOnceId: "killapp"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\bin"
Type: filesandordirs; Name: "{app}\app"

[Code]
procedure KillRunningProcesses;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'),
    '/f /im AgentDesk.exe /im AgentDesk.Host.exe /im AgentDesk.Agent.exe /im agentdesk-mcp.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1500);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillRunningProcesses;
  Result := '';
end;

procedure WriteShim(const Stem: string);
var
  Path: string;
begin
  Path := ExpandConstant('{app}\bin\' + Stem + '.cmd');
  SaveStringToFile(Path,
    '@echo off' + #13#10 + '"%~dp0..\app\' + Stem + '.exe" %*', False);
end;

procedure CreateBinShims;
begin
  ForceDirectories(ExpandConstant('{app}\bin'));
  WriteShim('agentdesk-cli');
  WriteShim('agentdesk-mcp');
end;

procedure AddToUserPath;
var
  BinDir, OldPath: string;
begin
  BinDir := ExpandConstant('{app}\bin');
  if not RegQueryStringValue(HKCU, 'Environment', 'Path', OldPath) then
    OldPath := '';
  if Pos(Lowercase(BinDir), Lowercase(OldPath)) = 0 then
  begin
    if (OldPath <> '') and (OldPath[Length(OldPath)] = ';') then
      OldPath := OldPath + BinDir
    else if OldPath = '' then
      OldPath := BinDir
    else
      OldPath := OldPath + ';' + BinDir;
    RegWriteExpandStringValue(HKCU, 'Environment', 'Path', OldPath);
  end;
end;

procedure RemoveFromUserPath;
var
  BinDir, OldPath, NewPath, Item: string;
begin
  BinDir := ExpandConstant('{app}\bin');
  if not RegQueryStringValue(HKCU, 'Environment', 'Path', OldPath) then exit;
  NewPath := '';
  OldPath := OldPath + ';';
  while Pos(';', OldPath) > 0 do
  begin
    Item := Copy(OldPath, 1, Pos(';', OldPath) - 1);
    Delete(OldPath, 1, Pos(';', OldPath));
    if (Item <> '') and (CompareText(Item, BinDir) <> 0) then
    begin
      if NewPath = '' then
        NewPath := Item
      else
        NewPath := NewPath + ';' + Item;
    end;
  end;
  RegWriteExpandStringValue(HKCU, 'Environment', 'Path', NewPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    CreateBinShims;
    AddToUserPath;
  end;
end;

var
  RemoveUserData: Boolean;

procedure RevertRuleFiles;
var
  ListPath, ScriptPath: string;
  ResultCode: Integer;
begin
  ListPath := ExpandConstant('{app}\rules-targets.txt');
  if not FileExists(ListPath) then exit;

  ScriptPath := ExpandConstant('{app}\revert-rules.ps1');
  if not FileExists(ScriptPath) then exit;

  // 交给随包安装的 revert-rules.ps1 做：Pascal 的 AnsiString 只能按 ASCII 找标记，
  // UTF-16 文件里标记是双字节编码，会漏掉；切割后的空行清理也要跟程序端一致。
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '" -List "' + ListPath + '"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure DeleteScheduledTasks;
var
  ResultCode: Integer;
begin
  // 登录任务：不删的话，卸载完下次开机会尝试拉起一个已经不存在的程序。
  Exec(ExpandConstant('{sys}\schtasks.exe'),
    '/Delete /TN "AgentDesk-Background" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  // AgentDesk-Launch-<hash>：每建一个子会话就临时注册一个，名字带随机 hash，只能按前缀扫。
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -Command "Get-ScheduledTask -TaskName ''AgentDesk-*'' ' +
    '-ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure DeleteAppRegistry;
begin
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\AgentDesk');
end;

function InitializeUninstall(): Boolean;
begin
  RemoveUserData := False;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    // 顺序讲究：向导的"确定要卸载吗"在这一步之前已经问过了，
    // 所以"要不要连个人数据一起删"放在这里问，不会抢在确认卸载前面。
    if not UninstallSilent then
    begin
      if MsgBox('要不要连个人数据一起删掉？' + #13#10 + #13#10 +
                '会删：日志、截图、会话记录、界面配置、保存的登录密码。' + #13#10 +
                '选「否」：只卸程序，这些留在 ' + ExpandConstant('{app}') + '。' + #13#10 + #13#10 +
                '计划任务、注册表项、PATH 条目，以及写进 agent 规则文件里的 AgentDesk 段落，' +
                '不管选哪个都会清掉。',
                mbConfirmation, MB_YESNO) = IDYES then
        RemoveUserData := True;
    end;

    KillRunningProcesses;

    // 下面这些是"程序留下的痕迹"，不算个人数据：留着会让下次开机跑一个不存在的程序。
    RevertRuleFiles;
    DeleteScheduledTasks;
    DeleteAppRegistry;
    RemoveFromUserPath;
  end;
  if (CurUninstallStep = usPostUninstall) and RemoveUserData then
  begin
    DelTree(ExpandConstant('{app}\logs'), True, True, True);
    DelTree(ExpandConstant('{app}\shots'), True, True, True);
    DelTree(ExpandConstant('{app}\agent'), True, True, True);
    DelTree(ExpandConstant('{app}\backup'), True, True, True);
    DeleteFile(ExpandConstant('{app}\ui.json'));
    DeleteFile(ExpandConstant('{app}\rules-targets.txt'));
    DeleteFile(ExpandConstant('{app}\mcp-caller.txt'));
    DeleteFile(ExpandConstant('{app}\agent.endpoint'));
    DeleteFile(ExpandConstant('{app}\host.endpoint'));
    DeleteFile(ExpandConstant('{app}\http.endpoint'));
    DeleteFile(ExpandConstant('{app}\child.session'));
    // 删完数据后把安装目录本身也收掉：目录是 setup 建的、不在文件清单里，
    // 不显式删就会留下一个空文件夹。
    RemoveDir(ExpandConstant('{app}'));
  end;
end;

function InitializeSetup(): Boolean;
var
  Edition: string;
  Msg: string;
begin
  Result := True;
  if RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\Windows NT\CurrentVersion', 'EditionID', Edition) then
  begin
    if (Pos('Core', Edition) > 0) or (Pos('Home', Edition) > 0) then
    begin
      Msg := '检测到 Windows 家庭版（' + Edition + '）。' + #13#10 +
             '家庭版没有子会话能力：程序能装，但建不出桌面分身。' + #13#10 + #13#10 +
             '仍然继续安装吗？';
      if MsgBox(Msg, mbConfirmation, MB_YESNO) = IDNO then
        Result := False;
    end;
  end;
end;
