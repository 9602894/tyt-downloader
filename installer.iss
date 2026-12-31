; tyt下载 installer (Inno Setup)
; Uninstall removes program files only; downloads and %APPDATA%\tyt-downloader data are kept.
#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef CommitShort
  #define CommitShort "dev"
#endif

[Setup]
AppId={{8F3A2C41-6B7D-4E9A-A1C2-7D5E9F0B3A61}
AppName=tyt下载
AppVersion={#AppVersion}
AppPublisher=tyt
DefaultDirName={localappdata}\Programs\tyt-downloader
DefaultGroupName=tyt下载
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=dist
OutputBaseFilename=tyt-downloader-setup-{#CommitShort}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=src\app.ico
UninstallDisplayIcon={app}\tyt-downloader.exe
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\tyt下载"; Filename: "{app}\tyt-downloader.exe"
Name: "{autodesktop}\tyt下载"; Filename: "{app}\tyt-downloader.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\tyt-downloader.exe"; Description: "立即运行 tyt下载"; Flags: nowait postinstall skipifsilent
