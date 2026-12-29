; Left 4 Dead 2 安全屋 MOD 管理器 - Inno Setup 6 安装包脚本
; 安装包沿用主程序版本。原生启动器单独核对版本与接口。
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
#define LauncherVer0 0
#define LauncherVer1 0
#define LauncherVer2 0
#define LauncherVer3 0
#expr ParseVersion(LauncherFile, LauncherVer0, LauncherVer1, LauncherVer2, LauncherVer3)
#ifndef CompatSourceDir
  #define VerifyLauncherArgs "-NoProfile -NonInteractive -File ..\tools\Get-LauncherVersion.ps1 -LauncherExe """ + LauncherFile + """"
  #if Exec("pwsh.exe", VerifyLauncherArgs, SourcePath, 1, 0) != 0
    #error Launcher image failed the build identity check
  #endif
#endif

#define HostLabel GetStringFileInfo(ExeFile, "FileDescription")
#ifdef CompatSourceDir
  ; Optional combined build. Retain the two original signed-update identities.
  #define CompatExe CompatSourceDir + "\" + MyAppExeName
  #define CompatLauncher CompatSourceDir + "\" + LauncherName
  #if HostLabel != "L4D2Mods.Desktop"
    #error SourceDir must be the standard win-x64 publish directory
  #endif
  #if GetStringFileInfo(CompatExe, "FileDescription") != "L4D2Mods.Desktop (Compatibility)"
    #error CompatSourceDir must be the compatibility publish directory
  #endif
  #if GetStringFileInfo(CompatExe, "ProductVersion") != GetStringFileInfo(ExeFile, "ProductVersion")
    #error Both desktop hosts must be from the same version and revision
  #endif
  #define VerifyPairArgs "-NoProfile -NonInteractive -File .\Verify-CombinedSources.ps1 -StandardExe """ + ExeFile + """ -CompatibilityExe """ + CompatExe + """"
  #if Exec("pwsh.exe", VerifyPairArgs, SourcePath, 1, 0) != 0
    #error Combined source checks failed. Run installer\Verify-CombinedSources.ps1 to inspect the two hosts
  #endif
  ; [Files] entries with a runtime Check are excluded from the initial estimate.
  ; Only one complete set is installed, so account for the larger of the two.
  #define StandardBytes FileSize(ExeFile) + FileSize(LauncherFile) + FileSize(SourceDir + "\Uninstall.exe")
  #define CompatibilityBytes FileSize(CompatExe) + FileSize(CompatLauncher) + FileSize(CompatSourceDir + "\Uninstall.exe")
  #define HostTarget "win-x64-combined"
  #define HostTitle "（普通版和旧系统兼容版二选一）"
#elif HostLabel == "L4D2Mods.Desktop (Compatibility)"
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
#ifdef CompatSourceDir
  #if StandardBytes >= CompatibilityBytes
ExtraDiskSpaceRequired={#StandardBytes}
  #else
ExtraDiskSpaceRequired={#CompatibilityBytes}
  #endif
#endif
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
#ifdef CompatSourceDir
Source: "{#SourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; Check: not UseCompatibilityHost
Source: "{#CompatSourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; Check: UseCompatibilityHost
Source: "{#SourceDir}\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion; Check: not UseCompatibilityHost
Source: "{#CompatSourceDir}\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion; Check: UseCompatibilityHost
Source: "{#SourceDir}\{#LauncherName}"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall; BeforeInstall: VerifyLauncherDestination; Check: (not UseCompatibilityHost) and ShouldInstallLauncher
Source: "{#CompatSourceDir}\{#LauncherName}"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall; BeforeInstall: VerifyLauncherDestination; Check: UseCompatibilityHost and ShouldInstallLauncher
#else
Source: "{#SourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion
; The uninstall event below removes a verified Safehouse launcher (including newer synced builds).
Source: "{#SourceDir}\{#LauncherName}"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall; BeforeInstall: VerifyLauncherDestination; Check: ShouldInstallLauncher
#endif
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
#ifdef CompatSourceDir
var
  HostPage: TInputOptionWizardPage;

procedure InitializeWizard;
begin
  HostPage := CreateInputOptionPage(wpSelectDir, '选择启动版本',
    '默认推荐普通版。安装时只会写入你选中的版本。',
    '两种版本共用配置。兼容版仅供已确认存在旧版 Windows 启动问题的电脑使用。' +
    '它会关闭本程序的 CET 硬件栈保护，不改变 Windows 设置。', True, False);
  HostPage.Add('普通版（推荐） · 保留 CET 硬件栈保护');
  HostPage.Add('旧系统兼容版 · 关闭本程序的 CET 硬件栈保护');
  HostPage.SelectedValueIndex := 0;
end;

function UseCompatibilityHost: Boolean;
begin
  Result := False;
  if WizardSilent then begin
#ifdef IsolatedSmoke
    Result := ExpandConstant('{param:Host|standard}') = 'compat';
#endif
    exit;
  end;
  if HostPage <> nil then Result := HostPage.SelectedValueIndex = 1;
end;
#endif

{ Read PE version resources directly via version.dll without executing the file
  or depending on Shell.Application COM. Missing metadata must never turn a
  foreign Uninstall.exe or launcher into a Safehouse upgrade target. }
function GetFileVersionInfoSizeW(FileName: String; var Handle: DWORD): DWORD;
  external 'GetFileVersionInfoSizeW@version.dll stdcall';
function GetFileVersionInfoW(FileName: String; Handle, Len: DWORD; Data: AnsiString): Boolean;
  external 'GetFileVersionInfoW@version.dll stdcall';
function VerQueryValueW(Block: AnsiString; SubBlock: String; var BufferPtr: DWORD; var Len: Cardinal): Boolean;
  external 'VerQueryValueW@version.dll stdcall';
procedure CopyMemoryWord(var Dest: Word; Source: DWORD; Len: DWORD);
  external 'RtlMoveMemory@kernel32.dll stdcall';
procedure CopyMemoryStr(Dest: String; Source: DWORD; Len: DWORD);
  external 'RtlMoveMemory@kernel32.dll stdcall';

function ReadVersionString(const Data: AnsiString; const LangCp, Key: String): String;
var
  Ptr: DWORD;
  Len: Cardinal;
  Buf: String;
begin
  Result := '';
  if not VerQueryValueW(Data, '\StringFileInfo\' + LangCp + '\' + Key, Ptr, Len) then exit;
  if (Ptr = 0) or (Len = 0) or (Len > 512) then exit;
  SetLength(Buf, Len);
  CopyMemoryStr(Buf, Ptr, Len * 2);
  while (Length(Buf) > 0) and (Buf[Length(Buf)] = #0) do
    Delete(Buf, Length(Buf), 1);
  Result := Buf;
end;

function ProductLabel(const Dir, Name: String): String;
var
  FullPath, LangCp: String;
  Handle, Size, TransPtr: DWORD;
  TransLen: Cardinal;
  Data: AnsiString;
  LangId, CodePage: Word;
begin
  Result := '';
  FullPath := AddBackslash(Dir) + Name;
  Handle := 0;
  Size := GetFileVersionInfoSizeW(FullPath, Handle);
  if (Size = 0) or (Size > 1048576) then exit;
  SetLength(Data, Size);
  if not GetFileVersionInfoW(FullPath, 0, Size, Data) then exit;
  LangCp := '040904b0';
  TransPtr := 0;
  TransLen := 0;
  if VerQueryValueW(Data, '\VarFileInfo\Translation', TransPtr, TransLen) and (TransPtr <> 0) and (TransLen >= 4) then begin
    LangId := 0;
    CodePage := 0;
    CopyMemoryWord(LangId, TransPtr, 2);
    CopyMemoryWord(CodePage, TransPtr + 2, 2);
    LangCp := Format('%.4x%.4x', [LangId, CodePage]);
  end;
  if ReadVersionString(Data, LangCp, 'ProductName') = 'L4D2ModManager' then
    Result := ReadVersionString(Data, LangCp, 'FileDescription');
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

function ShouldInstallLauncher: Boolean;
var
  Dir, Launcher: String;
  Attr: LongWord;
  ExistingVer, BundledVer: Int64;
begin
  Result := True;
  Dir := ExpandConstant('{app}');
  Launcher := AddBackslash(Dir) + '{#LauncherName}';
  Attr := LauncherAttributes(Launcher);
  if (Attr = $FFFFFFFF) or ((Attr and $410) <> 0) then exit;
  if ProductLabel(Dir, '{#LauncherName}') <> 'Safehouse Launcher' then exit;
  if not GetPackedVersion(Launcher, ExistingVer) then exit;
  BundledVer := PackVersionComponents({#LauncherVer0}, {#LauncherVer1}, {#LauncherVer2}, {#LauncherVer3});
  { Upgrade or repair equal/older builds; never silently downgrade a newer synced launcher. }
  Result := ComparePackedVersion(ExistingVer, BundledVer) <= 0;
end;

procedure VerifyLauncherDestination;
begin
  if not LauncherDestinationAllowed(ExpandConstant('{app}')) then
    RaiseException('启动器目标发生变化。请保留原文件，核对安装目录后重试。');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Dir, Launcher: String;
  Attr: LongWord;
begin
  if CurUninstallStep <> usPostUninstall then exit;
  Dir := ExpandConstant('{app}');
  Launcher := AddBackslash(Dir) + '{#LauncherName}';
  Attr := LauncherAttributes(Launcher);
  if (Attr = $FFFFFFFF) or ((Attr and $410) <> 0) then exit;
  if ProductLabel(Dir, '{#LauncherName}') = 'Safehouse Launcher' then
    DeleteFile(Launcher);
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
#ifdef CompatSourceDir
  if WizardSilent and (ExpandConstant('{param:Host|standard}') <> 'standard') then begin
    if not UseCompatibilityHost then begin
      Result := '静默安装参数无效。请选择交互式安装，核对启动版本。';
      exit;
    end;
  end;
  if UseCompatibilityHost then
    Notice := '你选择了旧系统兼容版。本程序将不启用 CET 硬件栈保护。建议优先更新 Windows 并使用普通版。'
  else if LabelText = 'L4D2Mods.Desktop (Compatibility)' then
    Notice := '此前安装了兼容版。本次将恢复普通版的 CET 硬件栈保护。如果旧系统尚未更新，程序可能无法启动。';
#elif HostTarget == "win-x64-compat"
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
