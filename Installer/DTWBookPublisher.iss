; DTW Book Publisher for Amazon KDP — Inno Setup 6 Installer
; Built under Serenity packaging standards:
; - Self-contained .NET 9.0 win-x64 (zero external .NET prerequisite needed)
; - Install-time Microsoft Edge WebView2 Evergreen prerequisite check & automatic silent download/install
; - Law 27: Installers do NOT auto-launch the application unprompted.

#ifndef MyAppVersion
  #define MyAppVersion "1.2.0"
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
var
  PrereqPage: TWizardPage;
  PrereqStatusLabel: TNewStaticText;
  PrereqList: TNewCheckListBox;
  PrereqInstallBtn: TNewButton;
  PrereqRecheckBtn: TNewButton;
  PreflightWebViewOk: Boolean;
  PreflightOsOk: Boolean;
  PreflightDiskOk: Boolean;
  PreflightChromeOk: Boolean;

function GetWebView2InstallerPath(): String;
begin
  Result := AddBackslash(ExpandConstant('{tmp}')) + '{#WebView2InstallerTempName}';
end;

function HasWebView2Runtime(): Boolean;
var
  Pv: String;
begin
  Result :=
    DirExists(ExpandConstant('{pf32}\Microsoft\EdgeWebView\Application')) or
    DirExists(ExpandConstant('{pf}\Microsoft\EdgeWebView\Application')) or
    (RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Pv) and (Pv <> '')) or
    (RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Pv) and (Pv <> ''));
end;

function HasGoogleChrome(): Boolean;
begin
  Result :=
    FileExists(ExpandConstant('{pf}\Google\Chrome\Application\chrome.exe')) or
    FileExists(ExpandConstant('{pf32}\Google\Chrome\Application\chrome.exe')) or
    FileExists(ExpandConstant('{localappdata}\Google\Chrome\Application\chrome.exe'));
end;

function HasEnoughDiskSpace(): Boolean;
var
  FreeMB, TotalMB: Cardinal;
begin
  Result := True;
  if GetSpaceOnDisk(ExpandConstant('{sd}'), True, FreeMB, TotalMB) then
  begin
    Result := (FreeMB >= 250);
  end;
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

function PickStr(Cond: Boolean; WhenTrue, WhenFalse: String): String;
begin
  if Cond then
    Result := WhenTrue
  else
    Result := WhenFalse;
end;

procedure RefreshPreflightChecklist();
var
  AllRequiredOk: Boolean;
begin
  if PrereqList = nil then
    exit;

  PrereqList.Items.Clear;

  PreflightOsOk := IsWin64;
  PreflightDiskOk := HasEnoughDiskSpace();
  PreflightWebViewOk := HasWebView2Runtime();
  PreflightChromeOk := HasGoogleChrome();

  PrereqList.AddCheckBox(
    '64-bit Windows Operating System',
    'Required — ' + PickStr(PreflightOsOk, 'Compatible (x64)', 'Unsupported (64-bit Windows required)'),
    0, PreflightOsOk, False, False, False, nil);

  PrereqList.AddCheckBox(
    'Self-Contained .NET 9.0 Desktop Runtime',
    'Bundled — Included in installer (no external .NET needed)',
    0, True, False, False, False, nil);

  PrereqList.AddCheckBox(
    'Available Disk Space (250 MB minimum)',
    'Required — ' + PickStr(PreflightDiskOk, 'Sufficient free space', 'Low disk space on system drive'),
    0, PreflightDiskOk, False, False, False, nil);

  PrereqList.AddCheckBox(
    'Microsoft Edge WebView2 Evergreen Runtime',
    'Required — ' + PickStr(PreflightWebViewOk, 'Installed', 'Missing (click Install Missing below)'),
    0, PreflightWebViewOk, not PreflightWebViewOk, False, False, nil);

  PrereqList.AddCheckBox(
    'Google Chrome (KDP & Gemini Bridge)',
    'Recommended — ' + PickStr(PreflightChromeOk, 'Detected (ready for DTW Browser Bridge)', 'Not found yet (install Chrome for KDP/Gemini bridge)'),
    0, PreflightChromeOk, False, False, False, nil);

  AllRequiredOk := PreflightOsOk and PreflightDiskOk and PreflightWebViewOk;
  if AllRequiredOk then
  begin
    if PreflightChromeOk then
      PrereqStatusLabel.Caption := 'All preflight checks passed. Click Next to install DTW Book Publisher.'
    else
      PrereqStatusLabel.Caption := 'All mandatory checks passed. Google Chrome is recommended for KDP & Gemini integration.';
  end
  else
  begin
    PrereqStatusLabel.Caption := 'One or more required prerequisites need attention. Click Install Missing, then Recheck.';
  end;

  PrereqInstallBtn.Enabled := not PreflightWebViewOk;
end;

procedure OnPrereqInstallClick(Sender: TObject);
begin
  PrereqInstallBtn.Enabled := False;
  PrereqRecheckBtn.Enabled := False;
  PrereqStatusLabel.Caption := 'Downloading and installing Microsoft Edge WebView2 Runtime...';
  try
    InstallWebView2Runtime();
  except
    MsgBox(GetExceptionMessage(), mbError, MB_OK);
  end;
  PrereqRecheckBtn.Enabled := True;
  RefreshPreflightChecklist();
end;

procedure OnPrereqRecheckClick(Sender: TObject);
begin
  RefreshPreflightChecklist();
end;

procedure InitializeWizard();
var
  BtnTop: Integer;
begin
  PrereqPage := CreateCustomPage(
    wpWelcome,
    'System Preflight Check',
    'Verifying runtime, disk space, and browser readiness before installation.');

  PrereqStatusLabel := TNewStaticText.Create(PrereqPage);
  PrereqStatusLabel.Parent := PrereqPage.Surface;
  PrereqStatusLabel.Left := 0;
  PrereqStatusLabel.Top := 0;
  PrereqStatusLabel.Width := PrereqPage.SurfaceWidth;
  PrereqStatusLabel.Height := 30;
  PrereqStatusLabel.WordWrap := True;
  PrereqStatusLabel.Caption := 'Running preflight checks...';

  PrereqList := TNewCheckListBox.Create(PrereqPage);
  PrereqList.Parent := PrereqPage.Surface;
  PrereqList.Left := 0;
  PrereqList.Top := 34;
  PrereqList.Width := PrereqPage.SurfaceWidth;
  PrereqList.Height := PrereqPage.SurfaceHeight - 72;
  PrereqList.Flat := True;

  BtnTop := PrereqPage.SurfaceHeight - 30;

  PrereqInstallBtn := TNewButton.Create(PrereqPage);
  PrereqInstallBtn.Parent := PrereqPage.Surface;
  PrereqInstallBtn.Left := 0;
  PrereqInstallBtn.Top := BtnTop;
  PrereqInstallBtn.Width := 135;
  PrereqInstallBtn.Caption := 'Install Missing';
  PrereqInstallBtn.OnClick := @OnPrereqInstallClick;

  PrereqRecheckBtn := TNewButton.Create(PrereqPage);
  PrereqRecheckBtn.Parent := PrereqPage.Surface;
  PrereqRecheckBtn.Left := 143;
  PrereqRecheckBtn.Top := BtnTop;
  PrereqRecheckBtn.Width := 105;
  PrereqRecheckBtn.Caption := 'Recheck';
  PrereqRecheckBtn.OnClick := @OnPrereqRecheckClick;

  if not WizardSilent then
    RefreshPreflightChecklist();
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Missing: String;
begin
  Result := True;
  if (PrereqPage <> nil) and (CurPageID = PrereqPage.ID) and (not WizardSilent) then
  begin
    RefreshPreflightChecklist();
    Missing := '';
    if not PreflightOsOk then
      Missing := Missing + ' - 64-bit Windows Operating System' + #13#10;
    if not PreflightDiskOk then
      Missing := Missing + ' - At least 250 MB of free disk space' + #13#10;
    if not PreflightWebViewOk then
      Missing := Missing + ' - Microsoft Edge WebView2 Runtime' + #13#10;

    if Missing <> '' then
    begin
      MsgBox(
        'Mandatory preflight checks are not yet satisfied:' + #13#10 + Missing + #13#10 +
        'Click "Install Missing" (for WebView2) and then "Recheck" before continuing.',
        mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  OldWwwRoot: String;
begin
  Result := '';
  // Remove stale hashed UI bundles before extracting the new release so upgrades stay spotless.
  OldWwwRoot := ExpandConstant('{app}\wwwroot');
  if DirExists(OldWwwRoot) then
  begin
    Log('[Upgrade] Cleaning stale wwwroot folder before install: ' + OldWwwRoot);
    DelTree(OldWwwRoot, True, True, True);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallWebView2Runtime();
  end;
end;

// Law 27: Installers do NOT auto-launch the application unprompted.
