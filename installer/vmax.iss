; VMax v0.2 installer (Inno Setup 6)
; Compiled in CI by .github/workflows/build-windows.yml after
; `dotnet publish` + FFmpeg bundling. Paths are relative to this script:
;   ..\publish\VMax\   published app (including ffmpeg.exe)
;   ..\dist\           installer output

#define MyAppName "VMax"
#define MyAppVersion "0.2.0"
#define MyAppPublisher "VMax"
#define MyAppExeName "VMax.exe"

[Setup]
AppId={{8F3B2E4A-6C1D-4E7A-9B2F-5A1C0D3E6F77}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppComments=Live production and broadcast switcher
DefaultDirName={localappdata}\Programs\VMax
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=..\dist
OutputBaseFilename=VMax-Setup-x64
SetupIconFile=..\src\VMax\Assets\vmax.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "..\publish\VMax\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

; Note: user settings in %APPDATA%\VMax are intentionally kept on uninstall
; so reinstalling/upgrading preserves inputs, overlay text and stream setup.
