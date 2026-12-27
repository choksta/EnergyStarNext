; EnergyStar Next Inno Setup script (per-user install, no admin required).
; Build: "C:\Users\<you>\AppData\Local\Programs\Inno Setup 6\ISCC.exe" installer\EnergyStarNext.iss
; Update MyAppVersion together with EnergyStarNext.WinUI.csproj <Version> on each release.

#define MyAppName "EnergyStar Next"
#define MyAppVersion "0.14.1"
#define MyAppExeName "EnergyStarNext.exe"
#define MyAppPublisher "EnergyStar Next (GPL-3.0)"

[Setup]
AppId={{B7C1E6B2-9DE2-4E7F-9E5C-2A6D9F0E4C11}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\EnergyStar Next
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
MinVersion=10.0.17763
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\release
OutputBaseFilename=EnergyStarNext-Setup-{#MyAppVersion}
SetupIconFile=..\EnergyStarNext.WinUI\Assets\app.ico
UninstallDisplayIcon={app}\Assets\app.ico
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
; 注意：不要设 AppMutex。Inno 的 AppMutex 检查发生在 PrepareToInstall 之前，会让静默安装直接中止（退出码 1）。
; 关闭正在运行的实例改由下面 [Code] 的 PrepareToInstall -> StopRunningApp 处理（调用 EnergyStarNext.exe --exit 优雅退出）。

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\EnergyStarNext.WinUI\dist\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "install.ps1,uninstall.ps1,install.cmd"
; 运行时检测/补装脚本只在安装期间释放到临时目录，不装进程序目录
Source: "runtime_check.ps1"; Flags: dontcopy
Source: "runtime_bootstrap.ps1"; Flags: dontcopy

[InstallDelete]
; 升级时先清空旧文件：v0.6 及更早是 Windows App SDK 自包含版（246MB），不清理会残留 200MB 旧 DLL
Type: filesandordirs; Name: "{app}\*"

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; Tasks: desktopicon

[UninstallDelete]
Type: filesandordirs; Name: "{app}\*"
Type: dirifempty; Name: "{app}"

[UninstallRun]
; 卸载/覆盖升级前先让正在运行的实例优雅退出（还原被节流进程与刷新率，清理状态文件），再删文件
Filename: "{app}\{#MyAppExeName}"; Parameters: "--exit"; Flags: runhidden; RunOnceId: "StopRunningAppBeforeUninstall"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[Code]
function RunHidden(FileName, Params: String): Integer;
var
  ResultCode: Integer;
begin
  Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := ResultCode;
end;

function AppMutexExists(): Boolean;
begin
  Result := CheckForMutexes('Local\EnergyStarNext.SingleInstance');
end;

// 升级/重装前先让正在运行的 EnergyStar Next 优雅退出（会还原节流与刷新率）
procedure StopRunningApp();
var
  ResultCode, I: Integer;
  Exe: String;
begin
  if not AppMutexExists() then exit;
  Exe := ExpandConstant('{app}\EnergyStarNext.exe');
  if FileExists(Exe) then
    Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode); // 新版自己会等旧实例退出
  // 旧版本（v0.6 及以前）不认识 --exit，只能兜底强杀；刷新率记录在 display.json，下次启动会还原
  for I := 1 to 20 do
  begin
    if not AppMutexExists() then exit;
    Sleep(200);
  end;
  Exec('taskkill.exe', '/F /IM EnergyStarNext.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(600);
end;

// 真正的安装开始前（此时 {app} 已确定）先让正在运行的实例优雅退出；放 InitializeSetup 会因 {app} 未初始化报错
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningApp();
  Result := '';
end;

function InitializeSetup(): Boolean;
var
  Code, Ans: Integer;
  What, Script, Params: String;
begin
  Result := True;

  // 0=都齐 1=缺 .NET 10 桌面运行时 2=缺 Windows App Runtime 2.7 3=都缺
  ExtractTemporaryFile('runtime_check.ps1');
  Script := ExpandConstant('{tmp}\runtime_check.ps1');
  Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Script + '"';
  Code := RunHidden('powershell.exe', Params);
  if Code = 0 then exit;

  if Code = 1 then
  begin
    What := 'dotnet';
    Ans := MsgBox('EnergyStar Next 需要 .NET 10 桌面运行时（微软官方，约 58MB），当前系统还没有安装。' + #13#10#13#10 +
                  '是否现在自动下载并安装？', mbConfirmation, MB_YESNO);
  end
  else if Code = 2 then
  begin
    What := 'winapp';
    Ans := MsgBox('EnergyStar Next 需要 Windows App Runtime 2.7（微软官方，约 120MB），当前系统还没有安装。' + #13#10#13#10 +
                  '是否现在自动下载并安装？', mbConfirmation, MB_YESNO);
  end
  else
  begin
    What := 'all';
    Ans := MsgBox('EnergyStar Next 需要两个微软运行时：Windows App Runtime 2.7（约 120MB）和 .NET 10 桌面运行时（约 58MB），当前系统还没有安装。' + #13#10#13#10 +
                  '是否现在自动下载并安装？', mbConfirmation, MB_YESNO);
  end;

  if Ans = IDNO then
  begin
    if MsgBox('缺少运行时的话，程序装好后将无法启动。' + #13#10 + '仍然继续安装吗？（之后可以重新运行本安装包来自动补装）', mbError, MB_YESNO) = IDNO then
      Result := False;
    exit;
  end;

  ExtractTemporaryFile('runtime_bootstrap.ps1');
  Script := ExpandConstant('{tmp}\runtime_bootstrap.ps1');
  Params := '-NoProfile -ExecutionPolicy Bypass -File "' + Script + '" -What ' + What;
  // 开一个可见控制台窗口显示下载/安装进度
  Exec('powershell.exe', Params, '', SW_SHOWNORMAL, ewWaitUntilTerminated, Ans);
  if Ans <> 0 then
  begin
    if MsgBox('运行时自动安装没有成功（退出码 ' + IntToStr(Ans) + '）。' + #13#10#13#10 +
              '可以手动安装后再重新运行本安装包：' + #13#10 +
              '  Windows App Runtime：https://aka.ms/windowsappsdk/2.7/latest/windowsappruntimeinstall-x64.exe' + #13#10 +
              '  .NET 10 桌面运行时：https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe' + #13#10#13#10 +
              '仍然继续安装 EnergyStar Next 吗？', mbError, MB_YESNO) = IDNO then
      Result := False;
  end;
end;
