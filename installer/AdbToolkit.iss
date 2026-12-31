; 卓匠 AdbForge 安装包脚本（Inno Setup 6）
; 使用前先运行 scripts/publish.ps1 生成 publish 输出，然后用 ISCC 编译本文件：
;   iscc /DAppVersion=0.6.0 installer\AdbToolkit.iss
#ifndef AppVersion
  #define AppVersion "0.6.0"
#endif

[Setup]
AppId={{7B4E3C2F-8A1D-4E5B-9C6A-1F2E3D4C5B6A}
AppName=AdbForge
AppVerName=卓匠 AdbForge {#AppVersion}
AppVersion={#AppVersion}
AppPublisher=AdbForge Contributors
AppPublisherURL=https://github.com/ideastudios/AdbForge
AppSupportURL=https://github.com/ideastudios/AdbForge/issues
DefaultDirName={autopf}\AdbForge
DefaultGroupName=AdbForge
OutputDir=..\dist
OutputBaseFilename=AdbForge-{#AppVersion}-setup
Compression=lzma2
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequiredOverridesAllowed=dialog
UninstallDisplayIcon={app}\AdbForge.exe
AppMutex=Local\AdbForge_SingleInstance_Mutex
CloseApplications=yes
CloseApplicationsFilter=AdbForge.exe,adb.exe

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式 / Create desktop shortcut"; GroupDescription: "附加任务 / Additional tasks:"

[Files]
Source: "..\src\AdbToolkit\bin\Release\net8.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\卓匠 AdbForge"; Filename: "{app}\AdbForge.exe"
Name: "{group}\卸载 卓匠 AdbForge"; Filename: "{uninstallexe}"
Name: "{autodesktop}\卓匠 AdbForge"; Filename: "{app}\AdbForge.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AdbForge.exe"; Description: "立即运行 卓匠 AdbForge"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; 卸载前尝试停止安装目录内自带的 adb server，防止文件占用导致卸载残留
Filename: "{app}\platform-tools\adb.exe"; Parameters: "kill-server"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillAdbServer"
