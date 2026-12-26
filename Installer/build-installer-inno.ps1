# Serenity-standard Inno Setup installer build script for DTW Book Publisher
# Runs verification tests, builds React UI, publishes self-contained win-x64 WinForms/WebView2 host,
# compiles Inno Setup installer, and delivers verified SHA-256 artifact to D:\MA-Updates.

param(
    [string]$Version = "0.1.0",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$MaUpdatesDir = "D:\MA-Updates",
    [string]$OutputBaseName = "DTWBookPublisher-Setup-latest",
    [switch]$PublishRelease,
    [string]$ReleaseNotes = ""
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$InstallerDir = $PSScriptRoot
$UiDir = Join-Path $RepoRoot "ui"
$HostProject = Join-Path $RepoRoot "src\DtwBookPublisher.Host\DtwBookPublisher.Host.csproj"
$HostWwwRoot = Join-Path $RepoRoot "src\DtwBookPublisher.Host\wwwroot"
$StagingAppDir = Join-Path $InstallerDir "staging\app"
$InstallerOutputDir = Join-Path $InstallerDir "output"
$IssPath = Join-Path $InstallerDir "DTWBookPublisher.iss"

$Watch = [Diagnostics.Stopwatch]::StartNew()
$StepMark = [TimeSpan]::Zero
$Timings = New-Object System.Collections.Generic.List[string]

function Write-StepTiming([string]$Step) {
    $now = $Watch.Elapsed
    $line = "{0,-36} {1,6:N1} s   (total {2,5:N1} s)" -f $Step, ($now - $script:StepMark).TotalSeconds, $now.TotalSeconds
    $script:StepMark = $now
    $Timings.Add($line)
    Write-Host "[timing] $line" -ForegroundColor DarkGray
}

function Find-Iscc {
    $candidates = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "Inno Setup 6 (ISCC.exe) not found."
}

$IsccExe = Find-Iscc
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "DTW Book Publisher — Serenity Standard Build" -ForegroundColor Cyan
Write-Host "Repo:      $RepoRoot" -ForegroundColor Gray
Write-Host "Version:   $Version ($Configuration / $Runtime)" -ForegroundColor Gray
Write-Host "Drop Zone: $MaUpdatesDir" -ForegroundColor Gray
Write-Host "========================================" -ForegroundColor Cyan

# 1. Run .NET verification suite
Write-Host "`n[1/5] Running .NET unit tests..." -ForegroundColor Yellow
dotnet test (Join-Path $RepoRoot "DTWBookPublisher.slnx") --configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE" }
Write-StepTiming "dotnet test"

# 2. Typecheck and build React desktop UI
Write-Host "`n[2/5] Building React desktop UI..." -ForegroundColor Yellow
if (-not (Test-Path -LiteralPath (Join-Path $UiDir "node_modules"))) {
    npm.cmd --prefix $UiDir install
    if ($LASTEXITCODE -ne 0) { throw "npm install failed with exit code $LASTEXITCODE" }
}
npm.cmd --prefix $UiDir run typecheck
if ($LASTEXITCODE -ne 0) { throw "UI typecheck failed with exit code $LASTEXITCODE" }
npm.cmd --prefix $UiDir run build
if ($LASTEXITCODE -ne 0) { throw "UI build failed with exit code $LASTEXITCODE" }

if (Test-Path -LiteralPath $HostWwwRoot) {
    Remove-Item -LiteralPath $HostWwwRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $HostWwwRoot -Force | Out-Null
Copy-Item -Path (Join-Path $UiDir "dist\*") -Destination $HostWwwRoot -Recurse -Force
Write-StepTiming "UI typecheck + build + copy"

# 3. Publish self-contained Windows Desktop host
Write-Host "`n[3/5] Publishing self-contained Windows x64 Desktop Host..." -ForegroundColor Yellow
if (Test-Path -LiteralPath $StagingAppDir) {
    Remove-Item -LiteralPath $StagingAppDir -Recurse -Force
}
New-Item -ItemType Directory -Path $StagingAppDir -Force | Out-Null

dotnet publish $HostProject `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -p:Version=$Version `
    -o $StagingAppDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$PublishedExe = Join-Path $StagingAppDir "DtwBookPublisher.exe"
$PublishedIndex = Join-Path $StagingAppDir "wwwroot\index.html"
if (-not (Test-Path -LiteralPath $PublishedExe)) { throw "Published executable missing: $PublishedExe" }
if (-not (Test-Path -LiteralPath $PublishedIndex)) { throw "Published UI bundle missing: $PublishedIndex" }

# Copy bundled DTW Browser Bridge Chrome extension beside the app executable (visible, never hidden)
$ExtensionSrc = Join-Path $RepoRoot "extension"
$ExtensionDst = Join-Path $StagingAppDir "extension"
if (Test-Path -LiteralPath $ExtensionSrc) {
    New-Item -ItemType Directory -Path $ExtensionDst -Force | Out-Null
    Copy-Item -Path (Join-Path $ExtensionSrc "*") -Destination $ExtensionDst -Recurse -Force
}
Write-StepTiming "dotnet publish win-x64"

# 4. Compile Inno Setup installer
Write-Host "`n[4/5] Compiling Inno Setup installer..." -ForegroundColor Yellow
New-Item -ItemType Directory -Path $InstallerOutputDir -Force | Out-Null
& $IsccExe `
    "/DMyAppVersion=$Version" `
    "/DStagingDir=$StagingAppDir" `
    "/DOutputDir=$InstallerOutputDir" `
    "/DOutputBaseName=$OutputBaseName" `
    $IssPath
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$BuiltInstaller = Join-Path $InstallerOutputDir "$OutputBaseName.exe"
if (-not (Test-Path -LiteralPath $BuiltInstaller)) { throw "Expected installer not produced: $BuiltInstaller" }
Write-StepTiming "Inno Setup compile"

# 5. Atomic verified delivery to D:\MA-Updates
Write-Host "`n[5/5] Delivering verified installer to $MaUpdatesDir..." -ForegroundColor Yellow
New-Item -ItemType Directory -Path $MaUpdatesDir -Force | Out-Null
$SrcInfo = Get-Item -LiteralPath $BuiltInstaller
$SrcHash = (Get-FileHash -LiteralPath $BuiltInstaller -Algorithm SHA256).Hash
$FinalDest = Join-Path $MaUpdatesDir "$OutputBaseName.exe"
$TmpDest = Join-Path $MaUpdatesDir (".$OutputBaseName." + [guid]::NewGuid().ToString("N").Substring(0, 8) + ".tmp")

Copy-Item -LiteralPath $BuiltInstaller -Destination $TmpDest -Force
$TmpHash = (Get-FileHash -LiteralPath $TmpDest -Algorithm SHA256).Hash
if ($TmpHash -ne $SrcHash) {
    Remove-Item -LiteralPath $TmpDest -Force -ErrorAction SilentlyContinue
    throw "SHA-256 mismatch staging installer to $MaUpdatesDir."
}
Move-Item -LiteralPath $TmpDest -Destination $FinalDest -Force
$DstInfo = Get-Item -LiteralPath $FinalDest
$DstHash = (Get-FileHash -LiteralPath $FinalDest -Algorithm SHA256).Hash
if ($DstHash -ne $SrcHash -or $DstInfo.Length -ne $SrcInfo.Length) {
    throw "Post-move integrity verification failed on $FinalDest."
}
Write-StepTiming "Deliver & verify D:\MA-Updates"

Write-Host "`nBuild step timings:" -ForegroundColor Cyan
foreach ($t in $Timings) { Write-Host "  $t" -ForegroundColor Gray }
Write-Host "`n[OK] Installer ready: $FinalDest" -ForegroundColor Green
Write-Host "     Size:   $([math]::Round($DstInfo.Length / 1MB, 2)) MB ($($DstInfo.Length) bytes)" -ForegroundColor Green
Write-Host "     SHA256: $DstHash" -ForegroundColor Green

if ($PublishRelease) {
    Write-Host "`n[6/6] Publishing GitHub Release v$Version for remote auto-update..." -ForegroundColor Yellow
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $gh) { throw "GitHub CLI (gh) not found — cannot publish release." }
    $tag = "v$Version"
    $versionedCopy = Join-Path $InstallerOutputDir "DTWBookPublisher-Setup-v$Version.exe"
    Copy-Item -LiteralPath $FinalDest -Destination $versionedCopy -Force
    $notesText = if (-not [string]::IsNullOrWhiteSpace($ReleaseNotes)) {
        $ReleaseNotes
    } else {
        "DTW Book Publisher v$Version`n`nSHA-256: ``$DstHash``"
    }

    Push-Location $RepoRoot
    try {
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        $null = & gh release view $tag 2>&1
        $exists = ($LASTEXITCODE -eq 0)
        $ErrorActionPreference = $prevEap
        if ($exists) {
            gh release upload $tag $versionedCopy --clobber
            if ($LASTEXITCODE -ne 0) { throw "gh release upload failed with exit code $LASTEXITCODE" }
            gh release edit $tag --title "DTW Book Publisher $tag" --notes $notesText
        } else {
            gh release create $tag $versionedCopy --title "DTW Book Publisher $tag" --notes $notesText
            if ($LASTEXITCODE -ne 0) { throw "gh release create failed with exit code $LASTEXITCODE" }
        }
        Write-Host "[OK] Published GitHub Release $tag (remote clients will now see the update popup)." -ForegroundColor Green
    } finally {
        Pop-Location
    }
}
