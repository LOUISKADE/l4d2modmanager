; Left 4 Dead 2 安全屋 MOD 管理器 - Inno Setup 6 安装包脚本
; 版本号单一来源：直接从 publish-clean\L4D2Mods.Desktop.exe 读取（由 Directory.Build.props 统一控制）
#define MyAppName "L4D2 MOD 管理器"
#define MyAppDisplayName "LEFT 4 DEAD 2 · 安全屋 MOD 管理器"
#define MyAppPublisher "B站：Louizs（永久免费开源）"
#define MyAppExeName "L4D2Mods.Desktop.exe"
#define SourceDir "..\artifacts\publish-clean"
#define ExeFile SourceDir + "\" + MyAppExeName

#define RawFileVer GetVersionNumbersString(ExeFile)
#define MyAppVersion Copy(RawFileVer, 1, RPos(".", RawFileVer) - 1)
#define MyAppProductVersion GetStringFileInfo(ExeFile, "ProductVersion")

[Setup]
AppId={{8E9D4F2A-4D2B-4B5A-9C3E-71F6A8C5D402}
AppName={#MyAppDisplayName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppDisplayName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#RawFileVer}
VersionInfoProductName={#MyAppDisplayName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoProductTextVersion={#MyAppProductVersion}
DefaultDirName={autopf}\L4D2ModManager
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\artifacts\release\v{#MyAppVersion}
OutputBaseFilename=L4D2ModManager-Setup-v{#MyAppVersion}-win-x64
SetupIconFile=..\src\L4D2Mods.Desktop\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppDisplayName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Messages]
WelcomeLabel2=本向导将在你的电脑上安装 {#MyAppDisplayName} v{#MyAppVersion}。%n%n· 本软件由 B站：Louizs 永久免费开源发布，绝无付费版或卡密，如系付费购买请立即退款！%n· 零 VAC 风险，纯本地管理 Steam 创意工坊与本地 VPK，支持实时中英双语与自定义字体缩放%n· 16 套结构级独立设计风格主题、跨主题自定义背景、窗口自适应排版与分 P 地图折叠%n· 支持配装方案一键切换、3 方冲突混搭无损补丁、僵尸进程免疫与联机分享包

[CustomMessages]
CreateDesktopIcon=创建桌面快捷方式（推荐）
LaunchProgram=安装完成后立即启动 {#MyAppName}

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "Left 4 Dead 2 安全屋 MOD 管理器"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{app}\Uninstall.exe"; Comment: "安全卸载 {#MyAppName}（绝不删除同目录无关文件）"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; Comment: "Left 4 Dead 2 安全屋 MOD 管理器"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram}"; Flags: nowait postinstall skipifsilent
