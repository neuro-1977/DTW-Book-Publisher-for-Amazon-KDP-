; DTW Book Publisher for Amazon KDP — Inno Setup 6 Installer
; Built under Serenity packaging standards:
; - Self-contained .NET 9.0 win-x64 (zero external .NET prerequisite needed)
; - Install-time Microsoft Edge WebView2 Evergreen prerequisite check & automatic silent download/install
; - Law 27: Installers do NOT auto-launch the application unprompted.

#ifndef MyAppVersion
  #define MyAppVersion "0.6.1"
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
#define WebView2InstallerTempName "DtwBookPublisher-WebView2RuntimeInstaller.exe"
#define WebView2BootstrapperUrl "https://go.microsoft.com/fwlink/p/?LinkId=2124703"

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
SetupIconFile=..\src\DtwBookPublisher.Host\Assets\app.ico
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

[Code]
function GetWebView2InstallerPath(): String;
begin
  Result := AddBackslash(ExpandConstant('{tmp}')) + '{#WebView2InstallerTempName}';
end;

function HasWebView2Runtime(): Boolean;
begin
  Result := DirExists(ExpandConstant('{pf32}\Microsoft\EdgeWebView\Application')) or
            DirExists(ExpandConstant('{pf}\Microsoft\EdgeWebView\Application'));
end;

function EnsureWebView2Bootstrapper(): Boolean;
var
  ResultCode: Integer;
  PowerShellPath: String;
  Arguments: String;
begin
  Result := FileExists(GetWebView2InstallerPath());
  if Result then
    exit;

  PowerShellPath := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  if not FileExists(PowerShellPath) then
    PowerShellPath := 'powershell.exe';

  Arguments :=
    '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command ' +
    '"try { Invoke-WebRequest -UseBasicParsing ''{#WebView2BootstrapperUrl}'' -OutFile ''' +
    GetWebView2InstallerPath() +
    '''; exit 0 } catch { exit 1 }"';

  Result :=
    Exec(PowerShellPath, Arguments, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and
    (ResultCode = 0) and
    FileExists(GetWebView2InstallerPath());

  if (not Result) and FileExists(GetWebView2InstallerPath()) then
    DeleteFile(GetWebView2InstallerPath());
end;

procedure InstallWebView2Runtime();
var
  ResultCode: Integer;
  InstallerPath: String;
  RetryResult: Integer;
  Installed: Boolean;
begin
  if HasWebView2Runtime() then
  begin
    Log('[WebView2] Existing Evergreen runtime detected.');
    exit;
  end;

  Installed := False;
  repeat
    InstallerPath := GetWebView2InstallerPath();
    if (not FileExists(InstallerPath)) and (not EnsureWebView2Bootstrapper()) then
    begin
      RetryResult := MsgBox(
        'Microsoft Edge WebView2 Runtime is required to run DTW Book Publisher, and its installer could not be downloaded.' + #13#10 + #13#10 +
        'Choose Retry after restoring internet access, or Cancel to stop safely.',
        mbError, MB_RETRYCANCEL);
      if RetryResult <> IDRETRY then
        RaiseException('WebView2 Runtime is required. Rerun setup once online.');
    end
    else
    begin
      if not Exec(InstallerPath, '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
        RaiseException('WebView2 installer could not be launched.');
      Log(Format('[WebView2] Runtime installer exited with code %d.', [ResultCode]));
      if ResultCode <> 0 then
        RaiseException('WebView2 installation failed. Rerun setup to retry.');
      Installed := True;
    end;
  until Installed;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallWebView2Runtime();
  end;
end;

// Law 27: Installers do NOT auto-launch the application unprompted.
