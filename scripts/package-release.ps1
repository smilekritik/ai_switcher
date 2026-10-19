[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = 'publish',
    [switch]$SkipTests,
    [switch]$NoZip
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$solutionPath = Join-Path $repoRoot 'AgentSwitcher.sln'
$projectPath = Join-Path $repoRoot 'src\AgentSwitcher.App\AgentSwitcher.App.csproj'
$testProjectPath = Join-Path $repoRoot 'tests\AgentSwitcher.Tests\AgentSwitcher.Tests.csproj'
$licensePath = Join-Path $repoRoot 'LICENSE'
$readmePath = Join-Path $repoRoot 'README.md'

$releaseName = "AgentSwitcher-v$Version-$Runtime"
$publishRoot = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repoRoot $OutputDir }
$stageDir = Join-Path $publishRoot $releaseName
$zipPath = Join-Path $publishRoot "$releaseName.zip"

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host " Agent Switcher Release Packaging Workflow ($Runtime)" -ForegroundColor Cyan
Write-Host " Version: $Version | Config: $Configuration" -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

# 1. Run full test suite if not skipped
if (-not $SkipTests) {
    Write-Host "`n[1/5] Running hermetic test suite..." -ForegroundColor Yellow
    & dotnet test $testProjectPath -c $Configuration --no-restore --blame-hang --blame-hang-timeout 90s
    if ($LASTEXITCODE -ne 0) {
        throw "Test suite execution failed with exit code $LASTEXITCODE. Packaging aborted."
    }
    Write-Host "  -> All tests passed." -ForegroundColor Green
} else {
    Write-Host "`n[1/5] Skipping test suite execution (-SkipTests specified)." -ForegroundColor DarkGray
}

# 2. Clean staging and output directories
Write-Host "`n[2/5] Preparing clean staging directory..." -ForegroundColor Yellow
if (Test-Path $stageDir) {
    Remove-Item -Recurse -Force $stageDir
}
if (Test-Path $zipPath) {
    Remove-Item -Force $zipPath
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

# 3. Execute self-contained single-file publish
Write-Host "`n[3/5] Publishing canonical self-contained single-file binary..." -ForegroundColor Yellow
$publishArgs = @(
    'publish', $projectPath,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-o', $stageDir
)

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

# 4. Clean artifacts and package docs
Write-Host "`n[4/5] Sanitizing output and bundling documentation..." -ForegroundColor Yellow

# Copy License and Readme
if (Test-Path $licensePath) {
    Copy-Item $licensePath -Destination $stageDir -Force
}
if (Test-Path $readmePath) {
    Copy-Item $readmePath -Destination $stageDir -Force
}

# Remove any stray PDBs, XML docs, or test files
Get-ChildItem -Path $stageDir -Include *.pdb, *.xml -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

# Strict Security & Safety Check: Ensure no databases, user vaults, logs, or secrets exist
$forbiddenPatterns = @('*.db', '*.db-shm', '*.db-wal', '*.dpapi', '*.agpack', '*.log', 'vault', 'backups', 'auth.json', 'State.vscdb')
$forbiddenItems = Get-ChildItem -Path $stageDir -Recurse | Where-Object {
    $name = $_.Name
    foreach ($pat in $forbiddenPatterns) {
        if ($name -like $pat) { return $true }
    }
    return $false
}

if ($forbiddenItems) {
    $itemNames = ($forbiddenItems | Select-Object -ExpandProperty FullName) -join ", "
    throw "SECURITY ALERT: Staging directory contains forbidden user data or credentials: $itemNames. Packaging aborted."
}

$exePath = Join-Path $stageDir 'AgentSwitcher.exe'
if (-not (Test-Path $exePath)) {
    throw "Expected release binary '$exePath' was not found."
}

$exeItem = Get-Item $exePath
if ($exeItem.Length -le 0) {
    throw "Release binary '$exePath' is empty (0 bytes)."
}

# 5. Create ZIP Archive
if (-not $NoZip) {
    Write-Host "`n[5/5] Creating release ZIP archive..." -ForegroundColor Yellow
    Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -Force
    $zipItem = Get-Item $zipPath
}

# Output Summary
Write-Host "`n==========================================================" -ForegroundColor Green
Write-Host " Release Packaging Completed Successfully!" -ForegroundColor Green
Write-Host "==========================================================" -ForegroundColor Green

Write-Host "`nBinary Information:" -ForegroundColor White
$versionInfo = $exeItem.VersionInfo
Write-Host "  File Name:       $($exeItem.Name)"
Write-Host "  File Size:       $([math]::Round($exeItem.Length / 1MB, 2)) MB ($($exeItem.Length) bytes)"
Write-Host "  Product Name:    $($versionInfo.ProductName)"
Write-Host "  Product Version: $($versionInfo.ProductVersion)"
Write-Host "  File Version:    $($versionInfo.FileVersion)"
Write-Host "  Company:         $($versionInfo.CompanyName)"
Write-Host "  Copyright:       $($versionInfo.LegalCopyright)"

$exeHash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash
Write-Host "  SHA-256:         $exeHash"

if (-not $NoZip -and (Test-Path $zipPath)) {
    $zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
    Write-Host "`nRelease Archive:" -ForegroundColor White
    Write-Host "  Archive Path:    $zipPath"
    Write-Host "  Archive Size:    $([math]::Round($zipItem.Length / 1MB, 2)) MB ($($zipItem.Length) bytes)"
    Write-Host "  Archive SHA-256: $zipHash"
}

Write-Host "`nStaging Contents ($stageDir):" -ForegroundColor White
Get-ChildItem -Path $stageDir | ForEach-Object {
    Write-Host "  - $($_.Name) ($([math]::Round($_.Length / 1KB, 1)) KB)"
}

Write-Host ""
