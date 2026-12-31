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
#define LauncherHash GetSHA256OfFile(LauncherFile)
#define LauncherFileVersion GetVersionNumbersString(LauncherFile)
#define LauncherProduct GetStringFileInfo(LauncherFile, "ProductVersion")
#define RemoveFile SourceDir + "\Uninstall.exe"
#define RemoveFileVersion GetVersionNumbersString(RemoveFile)
#define RemoveProduct GetStringFileInfo(RemoveFile, "ProductVersion")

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
  #define CompatLauncherHash GetSHA256OfFile(CompatLauncher)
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
#ifndef CompatSourceDir
  #define VerifySingleArgs "-NoProfile -NonInteractive -File .\Verify-CombinedSources.ps1 -DesktopExe """ + ExeFile + """ -DesktopTarget " + HostTarget
  #if Exec("pwsh.exe", VerifySingleArgs, SourcePath, 1, 0) != 0
    #error Single host, launcher or uninstaller verification failed
  #endif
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
Source: "{#SourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: VerifyDestination(0); Check: not UseCompatibilityHost
Source: "{#CompatSourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: VerifyDestination(0); Check: UseCompatibilityHost
Source: "{#SourceDir}\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: VerifyDestination(1); Check: not UseCompatibilityHost
Source: "{#CompatSourceDir}\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: VerifyDestination(1); Check: UseCompatibilityHost
Source: "{#SourceDir}\{#LauncherName}"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall; BeforeInstall: VerifyDestination(2); Check: not UseCompatibilityHost
Source: "{#CompatSourceDir}\{#LauncherName}"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall; BeforeInstall: VerifyDestination(2); Check: UseCompatibilityHost
#else
Source: "{#SourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: VerifyDestination(0)
Source: "{#SourceDir}\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: VerifyDestination(1)
; The uninstall event below removes only the exact launcher supplied by this build.
Source: "{#SourceDir}\{#LauncherName}"; DestDir: "{app}"; Flags: ignoreversion uninsneveruninstall; BeforeInstall: VerifyDestination(2)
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
var
  ApprovedTargets: array[0..2] of String;
#ifdef CompatSourceDir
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
    Result := ExpandConstant('{param:Host|standard}') = 'compat';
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

function ProductLabel(const Dir, Name: String; var ProductVersion: String): String;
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
  if ReadVersionString(Data, LangCp, 'ProductName') = 'L4D2ModManager' then begin
    ProductVersion := ReadVersionString(Data, LangCp, 'ProductVersion');
    Result := ReadVersionString(Data, LangCp, 'FileDescription');
  end;
end;

function PathAttributes(const Name: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function MissingPath: Boolean;
var
  Err: LongWord;
begin
  Err := DLLGetLastError;
  Result := (Err = 2) or (Err = 3);
end;

function PlainDirectoryChain(Dir: String): Boolean;
var
  Attr: LongWord;
  Parent: String;
begin
  Result := False;
  while Dir <> '' do begin
    Attr := PathAttributes(Dir);
    if Attr = $FFFFFFFF then begin
      if not MissingPath then exit;
    end else if (Attr and $410) <> $10 then exit;
    Parent := ExtractFileDir(Dir);
    if Parent = Dir then break;
    Dir := Parent;
  end;
  Result := True;
end;

{ Build metadata does not affect precedence. A stable release outranks any RC
  with the same four version fields. Parse RC numbers numerically, including 10+. }
function RcNumber(Version: String): Integer;
var
  Sep: Integer;
begin
  Sep := Pos('+', Version);
  if Sep > 0 then Delete(Version, Sep, Length(Version));
  Sep := Pos('-', Version);
  if Sep = 0 then begin
    Result := 0;
    exit;
  end;
  Result := -1;
  if Copy(Version, Sep, 4) <> '-rc.' then exit;
  Version := Copy(Version, Sep + 4, Length(Version));
  Result := StrToIntDef(Version, -1);
  if (Result <= 0) or (IntToStr(Result) <> Version) then Result := -1;
end;

function IsDowngrade(Installed, Incoming: Int64; InstalledText, IncomingText: String): Boolean;
var
  Order, OldRc, NewRc: Integer;
begin
  NewRc := RcNumber(IncomingText);
  Result := True;
  if NewRc < 0 then exit;
  Order := ComparePackedVersion(Installed, Incoming);
  Result := Order > 0;
  if Order <> 0 then exit;
  OldRc := RcNumber(InstalledText);
  Result := (NewRc > 0) and ((OldRc <= 0) or (OldRc > NewRc));
end;

#ifdef IsolatedSmoke
{ Exercise the real comparison in every isolated installer run, before any writes. }
procedure CheckDowngradePolicy;
var
  Current, Older: Int64;
begin
  if not StrToVersion('3.5.4.0', Current) or not StrToVersion('3.5.3.0', Older) then
    RaiseException('Invalid version fixture');
  if not IsDowngrade(Current, Current, '3.5.4', '3.5.4-rc.0') or
     not IsDowngrade(Current, Current, '3.5.4', '3.5.4-beta') or
     not IsDowngrade(Older, Current, '3.5.3', '3.5.4-alpha') or
     not IsDowngrade(Current, Current, '3.5.4+build', '3.5.4-rc.1') or
     not IsDowngrade(Current, Current, '3.5.4-rc.10+rev', '3.5.4-rc.2') or
     not IsDowngrade(Current, Older, '3.5.4-rc.1', '3.5.3') or
     IsDowngrade(Current, Current, '3.5.4-rc.1', '3.5.4') or
     IsDowngrade(Current, Current, '3.5.4-rc.2', '3.5.4-rc.10') or
     IsDowngrade(Current, Current, '3.5.4+rev1', '3.5.4+rev2') or
     IsDowngrade(Older, Current, '3.5.3', '3.5.4-rc.1') then
    RaiseException('Component downgrade policy failed');
end;
#endif

{ Inno cannot restore previously overwritten binaries after a late sharing
  violation. Probe delete access after applications close, before the first
  component is replaced. OPEN_EXISTING never creates or truncates the target. }
function OpenForReplacement(Path: String; Access, Share, Security, Disposition,
  Flags, TemplateFile: DWORD): THandle;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseProbe(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function CanReplace(const Path: String; Attr: LongWord): Boolean;
var
  Probe: THandle;
begin
  Result := False;
  if (Attr and 1) <> 0 then exit;
  { DELETE, share read/write/delete, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT. }
  Probe := OpenForReplacement(Path, $10000, 7, 0, 3, $200000, 0);
  if Probe = $FFFFFFFF then exit;
  Result := CloseProbe(Probe);
end;

function InspectDestination(const Dir: String; Component: Integer;
  var LabelText, Stamp, Downgrades: String; CheckAccess: Boolean): Boolean;
var
  Name, TargetVersion, TargetProduct, Path, Product: String;
  Attr: LongWord;
  Installed, Incoming: Int64;
begin
  Result := False;
  LabelText := '';
  Stamp := '';
  case Component of
    0: begin
      Name := '{#MyAppExeName}';
      TargetVersion := '{#RawFileVer}';
      TargetProduct := '{#MyAppVersion}';
    end;
    1: begin
      Name := 'Uninstall.exe';
      TargetVersion := '{#RemoveFileVersion}';
      TargetProduct := '{#RemoveProduct}';
    end;
    2: begin
      Name := '{#LauncherName}';
      TargetVersion := '{#LauncherFileVersion}';
      TargetProduct := '{#LauncherProduct}';
    end;
  else
    exit;
  end;
  Path := AddBackslash(Dir) + Name;
  Attr := PathAttributes(Path);
  if Attr = $FFFFFFFF then begin
    Result := MissingPath;
    exit;
  end;
  if (Attr and $410) <> 0 then exit;
  LabelText := ProductLabel(Dir, Name, Product);
  case Component of
    0: if (LabelText <> 'L4D2Mods.Desktop') and (LabelText <> 'L4D2Mods.Desktop (Compatibility)') then exit;
    1: if LabelText <> 'L4D2 安全屋 MOD 管理器 卸载程序' then exit;
    2: if LabelText <> 'Safehouse Launcher' then exit;
  end;
  if not GetPackedVersion(Path, Installed) or not StrToVersion(TargetVersion, Incoming) then exit;
  if CheckAccess and not CanReplace(Path, Attr) then exit;
  Stamp := LabelText + '|' + VersionToStr(Installed) + '|' + Product;
  if IsDowngrade(Installed, Incoming, Product, TargetProduct) then begin
    if Product = '' then Product := VersionToStr(Installed);
    Downgrades := Downgrades + #13#10 + Name + '  ' + Product + ' → ' + TargetProduct;
  end;
  Result := True;
end;

function TargetStillValid(const Dir: String; Component: Integer): Boolean;
var
  LabelText, Stamp, Notice: String;
begin
  Result := InspectDestination(Dir, Component, LabelText, Stamp, Notice, True)
    and (Stamp = ApprovedTargets[Component]);
end;

{ BeforeInstall exceptions alone do not stop a suppressed Inno installation.
  Recheck the entire set at the last cancellable step before the first write. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Dir: String;
  I: Integer;
begin
  if CurStep <> ssInstall then exit;
  Dir := ExpandConstant('{app}');
  for I := 0 to 2 do
    if not PlainDirectoryChain(Dir) or not TargetStillValid(Dir, I) then begin
      Log('Installation canceled before replacing a changed, read-only or busy component.');
      if not WizardSilent then
        MsgBox('安装目标已变化、为只读或正被占用。请退出相关程序并核对文件后重试。', mbError, MB_OK);
      Abort;
    end;
end;

procedure VerifyDestination(Component: Integer);
var
  Dir: String;
begin
  Dir := ExpandConstant('{app}');
  if not PlainDirectoryChain(Dir) or not TargetStillValid(Dir, Component) then
    RaiseException('安装目标已变化，请核对目录、文件归属和版本后重试。');
end;

function InitializeUninstall: Boolean;
var
  Dir, LabelText, Stamp, Notice: String;
begin
  { Desktop-only updates can change the version. Check the product identity
    before Inno deletes files by name, but allow newer and missing images. }
  Dir := ExpandConstant('{app}');
  Result := PlainDirectoryChain(Dir)
    and InspectDestination(Dir, 0, LabelText, Stamp, Notice, False)
    and InspectDestination(Dir, 1, LabelText, Stamp, Notice, False);
  if not Result and not UninstallSilent then
    MsgBox('无法核对主程序或卸载程序的归属，请先移走同名外部文件或修复安装后重试。', mbError, MB_OK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Launcher, FileHash: String;
  Attr: LongWord;
begin
  if CurUninstallStep <> usPostUninstall then exit;
  Launcher := ExpandConstant('{app}\{#LauncherName}');
  if not PlainDirectoryChain(ExpandConstant('{app}')) then exit;
  Attr := PathAttributes(Launcher);
  if (Attr = $FFFFFFFF) or ((Attr and $410) <> 0) then exit;
  try
    FileHash := GetSHA256OfFile(Launcher);
    if (CompareText(FileHash, '{#LauncherHash}') = 0)
#ifdef CompatSourceDir
       or (CompareText(FileHash, '{#CompatLauncherHash}') = 0)
#endif
       then begin
      if DeleteFile(Launcher) then begin
        { Never remove residual user files. RemoveDir only succeeds for an empty directory. }
        if PlainDirectoryChain(ExpandConstant('{app}')) then
          RemoveDir(ExpandConstant('{app}'));
      end else begin
        Log('Could not delete verified SafehouseLauncher.exe (possibly in use); preserving it.');
        if not UninstallSilent then
          MsgBox('未能移除 SafehouseLauncher.exe（文件可能正在使用中），其余组件已卸载。请关闭相关程序后手动删除该文件。', mbInformation, MB_OK);
      end;
    end;
  except
    Log('Could not verify the installed launcher. Preserving it.');
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Dir, LabelText, OtherLabel, Notice, Downgrades: String;
begin
#ifdef IsolatedSmoke
  CheckDowngradePolicy;
#endif
  Dir := ExpandConstant('{app}');
  Result := '目标目录有重定向、同名占位或归属和版本无法确认的文件。已保留原件，请核对后重试。';
  if not PlainDirectoryChain(Dir) then exit;
  Downgrades := '';
  if not InspectDestination(Dir, 0, LabelText, ApprovedTargets[0], Downgrades, False) then exit;
  if not InspectDestination(Dir, 1, OtherLabel, ApprovedTargets[1], Downgrades, False) then exit;
  if not InspectDestination(Dir, 2, OtherLabel, ApprovedTargets[2], Downgrades, False) then exit;
  if Downgrades <> '' then begin
    Result := '已安装的组件版本较新，已取消降级。请使用新版安装包。' + Downgrades;
    if WizardSilent then exit;
    if MsgBox('以下组件将降级，旧版本可能无法读取新版设置。' + Downgrades + #13#10 +
      '确认继续降级吗？', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then exit;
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
