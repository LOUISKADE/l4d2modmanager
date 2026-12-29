; Left 4 Dead 2 安全屋 MOD 管理器 - Inno Setup 6 安装包脚本
; 版本号单一来源：直接从 publish-clean\L4D2Mods.Desktop.exe 读取（由 Directory.Build.props 统一控制）
#define MyAppName "L4D2 MOD 管理器"
#define MyAppDisplayName "LEFT 4 DEAD 2 · 安全屋 MOD 管理器"
#define MyAppPublisher "B站：Louizs（永久免费开源）"
#define MyAppExeName "L4D2Mods.Desktop.exe"
#define LauncherName "SafehouseLauncher.exe"
#ifndef SourceDir
  #define SourceDir "..\artifacts\publish-clean"
#endif
#define ExeFile SourceDir + "\" + MyAppExeName
#define LauncherFile SourceDir + "\" + LauncherName
#if GetStringFileInfo(LauncherFile, "ProductName") != "L4D2ModManager"
  #error Missing or unrecognized Safehouse launcher
#endif
#if GetStringFileInfo(LauncherFile, "FileDescription") != "Safehouse Launcher"
  #error Unexpected Safehouse launcher description
#endif
#define LauncherHash GetSHA256OfFile(LauncherFile)

#define HostLabel GetStringFileInfo(ExeFile, "FileDescription")
#if HostLabel == "L4D2Mods.Desktop (Compatibility)"
  #define HostTarget "win-x64-compat"
  #define HostTitle "（旧系统兼容版）"
#elif HostLabel == "L4D2Mods.Desktop"
  #define HostTarget "win-x64"
  #define HostTitle ""
#else
  #error Unexpected desktop host
#endif
#define RawFileVer GetVersionNumbersString(ExeFile)
#define MyAppProductVersion GetStringFileInfo(ExeFile, "ProductVersion")
#if Pos("+", MyAppProductVersion) > 0
  #define MyAppVersion Copy(MyAppProductVersion, 1, Pos("+", MyAppProductVersion) - 1)
#else
  #define MyAppVersion MyAppProductVersion
#endif

[Setup]
#ifdef IsolatedSmoke
AppId=SafehouseLocalFixture
CreateUninstallRegKey=no
UsePreviousAppDir=no
UsePreviousTasks=no
UsePreviousGroup=no
#else
AppId={{8E9D4F2A-4D2B-4B5A-9C3E-71F6A8C5D402}
#endif
AppName={#MyAppDisplayName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppDisplayName} v{#MyAppVersion}{#HostTitle}
MinVersion=10.0
#ifndef IsolatedSmoke
UsePreviousPrivileges=yes
UsePreviousAppDir=yes
#endif
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#RawFileVer}
VersionInfoProductName={#MyAppDisplayName}
VersionInfoProductVersion={#RawFileVer}
; The full git suffix exceeds the 50-character product-text field. The installed app retains the full commit.
VersionInfoProductTextVersion={#MyAppVersion}
DefaultDirName={autopf}\L4D2ModManager
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
#ifndef IsolatedSmoke
PrivilegesRequiredOverridesAllowed=dialog
#endif
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#ifdef IsolatedSmoke
OutputDir=..\artifacts\smoke\v{#MyAppVersion}
OutputBaseFilename=L4D2ModManager-Setup-v{#MyAppVersion}-{#HostTarget}-smoke
#else
OutputDir=..\artifacts\release\v{#MyAppVersion}
OutputBaseFilename=L4D2ModManager-Setup-v{#MyAppVersion}-{#HostTarget}
#endif
SetupIconFile=..\src\L4D2Mods.Desktop\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppDisplayName}
#ifdef IsolatedSmoke
Compression=none
#else
Compression=lzma2/fast
#endif
SolidCompression=yes
WizardStyle=modern
#ifdef IsolatedSmoke
CloseApplications=no
#else
CloseApplications=yes
#endif
RestartApplications=no

[Languages]
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Messages]
WelcomeLabel2=本向导将在你的电脑上安装 {#MyAppDisplayName} v{#MyAppVersion}{#HostTitle}。%n%n· 本软件由 B站：Louizs 永久免费开源发布，绝无付费版或卡密，如系付费购买请立即退款！%n· 不注入游戏进程，本地管理 Steam 创意工坊与本地 VPK，支持实时中英双语与自定义字体缩放%n· 16 套结构级独立设计风格主题、跨主题自定义背景、窗口自适应排版与分 P 地图折叠%n· 支持配装方案一键切换、3 方冲突混搭无损补丁、僵尸进程免疫与联机分享包

[CustomMessages]
CreateDesktopIcon=创建桌面快捷方式（推荐）
LaunchProgram=安装完成后立即启动 {#MyAppName}

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion
; The uninstall event below removes only the exact launcher supplied by this build.
Source: "{#SourceDir}\{#LauncherName}"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall; BeforeInstall: VerifyLauncherDestination
Source: "..\LICENSE"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: onlyifdoesntexist
#ifdef IncludeSteamRuntime
Source: "{#SourceDir}\steam_api64.dll"; DestDir: "{app}"; Flags: onlyifdoesntexist
#endif

#ifndef IsolatedSmoke
[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#LauncherName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Comment: "Left 4 Dead 2 安全屋 MOD 管理器"
Name: "{group}\{#MyAppName} · 安全启动"; Filename: "{app}\{#LauncherName}"; Parameters: "--safe-mode"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Comment: "使用安全模式启动安全屋"
Name: "{group}\{#MyAppName} · 启动诊断"; Filename: "{app}\{#LauncherName}"; Parameters: "--diagnose"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Comment: "检查安全屋启动环境"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{app}\Uninstall.exe"; Comment: "安全卸载 {#MyAppName}（绝不删除同目录无关文件）"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#LauncherName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; Comment: "Left 4 Dead 2 安全屋 MOD 管理器"

[Run]
Filename: "{app}\{#LauncherName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram}"; Flags: nowait postinstall skipifsilent
#endif

[Code]
{ Read file properties without executing an existing program. Missing metadata
  must not turn a foreign Uninstall.exe into a Safehouse upgrade target. }
function ProductLabel(const Dir, Name: String): String;
var
  Shell, Folder, Item: Variant;
begin
  Result := '';
  try
    Shell := CreateOleObject('Shell.Application');
    Folder := Shell.NameSpace(Dir);
    Item := Folder.ParseName(Name);
    if Item.ExtendedProperty('System.Software.ProductName') = 'L4D2ModManager' then
      Result := Item.ExtendedProperty('System.FileDescription');
  except
    Log('Could not verify existing product metadata for ' + Name);
  end;
end;

function LauncherAttributes(const Name: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function LauncherDestinationAllowed(const Dir: String): Boolean;
var
  Attr, ErrorCode: LongWord;
begin
  Result := False;
  Attr := LauncherAttributes(AddBackslash(Dir) + '{#LauncherName}');
  if Attr = $FFFFFFFF then begin
    ErrorCode := DLLGetLastError;
    { Only file or directory absence is valid for an upgrade from a pre-launcher version. }
    Result := (ErrorCode = 2) or (ErrorCode = 3);
    exit;
  end;
  if (Attr and $410) <> 0 then exit;  { directory or reparse point }
  Result := ProductLabel(Dir, '{#LauncherName}') = 'Safehouse Launcher';
end;

procedure VerifyLauncherDestination;
begin
  if not LauncherDestinationAllowed(ExpandConstant('{app}')) then
    RaiseException('启动器目标发生变化。请保留原文件，核对安装目录后重试。');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Launcher: String;
  Attr: LongWord;
begin
  if CurUninstallStep <> usPostUninstall then exit;
  Launcher := ExpandConstant('{app}\{#LauncherName}');
  Attr := LauncherAttributes(Launcher);
  if (Attr and $410) <> 0 then exit;
  try
    if CompareText(GetSHA256OfFile(Launcher), '{#LauncherHash}') = 0 then
      DeleteFile(Launcher);
  except
    Log('Could not verify the installed launcher. Preserving it.');
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Dir, LabelText, Notice: String;
  HasHost: Boolean;
begin
  Dir := ExpandConstant('{app}');
  Result := '目标目录有无法确认归属的同名程序。已保留原文件，请选择其他目录。';
  if not LauncherDestinationAllowed(Dir) then exit;
  HasHost := FileExists(AddBackslash(Dir) + '{#MyAppExeName}');
  LabelText := '';
  if HasHost then begin
    LabelText := ProductLabel(Dir, '{#MyAppExeName}');
    if (LabelText <> 'L4D2Mods.Desktop') and (LabelText <> 'L4D2Mods.Desktop (Compatibility)') then exit;
  end;
  if FileExists(AddBackslash(Dir) + 'Uninstall.exe') then begin
    if ProductLabel(Dir, 'Uninstall.exe') <> 'L4D2 安全屋 MOD 管理器 卸载程序' then exit;
  end;

  Result := '';
  Notice := '';
#if HostTarget == "win-x64-compat"
  Notice := '这是旧系统兼容版。仅在普通版启动失败且无法更新 Windows 时选用。此程序不启用 CET 硬件栈保护，不改变系统设置。';
#else
  if LabelText = 'L4D2Mods.Desktop (Compatibility)' then
    Notice := '此前安装了兼容版。本次将恢复普通版的 CET 硬件栈保护。如果旧系统尚未更新，程序可能无法启动。';
#endif
  if Notice = '' then exit;
  if WizardSilent then begin
    if ExpandConstant('{param:ConfirmHostChange|0}') <> '1' then
      Result := Notice + ' 请使用交互式安装确认。';
  end else if MsgBox(Notice + #13#10 + '确认继续安装吗？', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then
    Result := '已保留当前安装。请确认所选版本。';
end;
