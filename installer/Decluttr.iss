; Decluttr installer. Built by tools\Build-Installer.ps1, which passes:
;   /DAppVersion=<version from Directory.Build.props>
;   /DPublishDir=<artifacts\publish>

#ifndef AppVersion
  #error AppVersion is not defined. Build with tools\Build-Installer.ps1.
#endif
#ifndef PublishDir
  #error PublishDir is not defined. Build with tools\Build-Installer.ps1.
#endif

#define AppName "Decluttr"
#define AppExe "Decluttr.exe"
#define AppPublisher "Benjamin Peck"

[Setup]
; Never change AppId: Windows uses it to recognise upgrades and the uninstaller.
AppId={{6C1F3E2A-8B4D-4E7A-9F21-3D5B7A9C0E14}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppCopyright=Copyright (c) 2026 {#AppPublisher}
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Decluttr needs admin rights to remove apps, so it installs for everyone.
PrivilegesRequired=admin
; 64-bit Windows 10 21H2 (build 19044) or later.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19044
OutputBaseFilename=Decluttr-Setup-{#AppVersion}-x64
SetupIconFile=..\src\Decluttr.App\Assets\Decluttr.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; Close a running Decluttr before upgrading or uninstalling.
CloseApplications=force
RestartApplications=no
LicenseFile=..\LICENSE

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallDelete]
; Uninstalling removes everything Decluttr made: its program folder and all its data
; (settings, logs, History, the protected list and the registry backups).
Type: filesandordirs; Name: "{app}"
Type: filesandordirs; Name: "{localappdata}\{#AppName}"
