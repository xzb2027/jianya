; 简压 Inno Setup 安装脚本（Inno Setup 7.x）
; 默认安装到 D:\简压；安装向导允许自选安装目录（含 C 盘任意目录，如 C:\Program Files\简压），
; 因此安装/卸载会请求管理员权限（UAC）。默认目录与构建产物仍不在 C 盘。
; 路径全部以本脚本位置推导：<源码根>\src\installer\JianYa.iss；绿色版目录为 <源码根>\dist\简压_v2027.1.2-rc1_绿色版。
; 编译：ISCC.exe JianYa.iss  （或由源码根目录的 build.ps1 -WithInstaller 自动调用）

#define MyAppName "简压"
#define MyAppVersion "2027.1.2-rc1"
#define MyAppExeName "简压.exe"
#define ProjectRoot ExtractFileDir(ExtractFileDir(ExtractFileDir(SourcePath)))
#define InstallerDir AddBackslash(SourcePath)
#define PublishDir ProjectRoot + "\dist\简压_v" + MyAppVersion + "_绿色版"
#define ReleaseDir ProjectRoot + "\releases"
#define AppIcon ProjectRoot + "\assets\icons\main.ico"

[Setup]
; AppId 固定不变，后续升级覆盖安装会沿用同一目录并保留用户设置
AppId={{7D4C2A91-6B3E-4F58-9A0D-2C8E1F6B5A73}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppName}
AppComments=基于 7z.dll 内核的自用解压缩软件
DefaultDirName=D:\简压
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableDirPage=no
UsePreviousAppDir=yes
; 需要管理员权限：否则选择 C:\Program Files\简压 等受保护目录时会提示无法创建文件夹
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#ReleaseDir}
OutputBaseFilename=简压_v{#MyAppVersion}_安装包
SetupIconFile={#AppIcon}
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=no
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
VersionInfoVersion=2027.1.2.0
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoDescription={#MyAppName} 安装程序

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[Files]
; 程序本体、运行库、图标、7z.dll、JianYa.Native.dll、VERSION.txt 等全部文件；配置单独处理以便升级时保留
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "config\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#InstallerDir}\default-settings.json"; DestDir: "{app}\config"; DestName: "settings.json"; Flags: onlyifdoesntexist uninsneveruninstall

[Icons]
Name: "{group}\简压"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\简压"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; 安装时写一次右键菜单与文件关联（调用程序自带的 --register，写完即退出，不弹窗口）。
; 程序平时启动不再写注册表；卸载后重装或升级会在这里刷新为当前安装目录。
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register"; Flags: runhidden waituntilterminated; StatusMsg: "正在注册右键菜单与文件关联…"
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 简压"; Flags: nowait postinstall skipifsilent