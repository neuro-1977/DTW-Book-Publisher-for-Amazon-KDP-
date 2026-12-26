; DTW Book Publisher for Amazon KDP — Inno Setup 6 Installer
; Built under Serenity packaging standards (Law 26/27: no auto-launch, clean Restart Manager).

#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif

#ifndef StagingDir
  #define StagingDir "staging\app"
#endif

#ifndef OutputDir
  #define OutputDir "output"
#endif

#ifndef OutputBaseName
  #define OutputBaseName "DTWBookPublisher-Setup-latest"
#endif

#define MyAppName "DTW Book Publisher"
#define MyAppPublisher "MostlyArmless"
#define MyAppExeName "DtwBookPublisher.exe"

[Setup]
AppId={{8E6B9C31-42D5-4B18-A7C2-5E1F83D4A902}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoDescription=DTW Book Publisher for Amazon KDP Installer
VersionInfoCopyright=MostlyArmless
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://github.com/neuro-1977/DTW-Book-Publisher-for-Amazon-KDP-
SetupIconFile=assets\dtw-installer.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
WizardImageFile=assets\wizard-sidebar.bmp
WizardSmallImageFile=assets\wizard-small.bmp
WizardImageStretch=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
SetupMutex=DtwBookPublisherInstallerMutex,Global\DtwBookPublisherInstallerMutex
DefaultDirName={commonpf64}\DtwBookPublisher
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseName}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#StagingDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

; Law 27: Installers do NOT auto-launch the application unprompted.
