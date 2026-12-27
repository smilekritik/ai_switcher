[CmdletBinding()]
param(
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?$')]
    [string]$Version,
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = 'publish',
    [switch]$SkipTests,
    [switch]$NoZip,
    [ValidatePattern('^[a-zA-Z0-9-]+/[a-zA-Z0-9_][a-zA-Z0-9._-]*$')]
    [string]$UpdateRepository
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$solutionPath = Join-Path $repoRoot 'AgentSwitcher.sln'
$projectPath = Join-Path $repoRoot 'src\AgentSwitcher.App\AgentSwitcher.App.csproj'
$testProjectPath = Join-Path $repoRoot 'tests\AgentSwitcher.Tests\AgentSwitcher.Tests.csproj'
$licensePath = Join-Path $repoRoot 'LICENSE'

if (-not $Version) {
    $Version = ([xml](Get-Content -LiteralPath $projectPath -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
$releaseName = "AgentSwitcher-v$Version-$Runtime"
$publishRoot = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repoRoot $OutputDir }
$stageDir = Join-Path $publishRoot $releaseName
$zipPath = Join-Path $publishRoot "$releaseName.zip"

Write-Host "Packaging Agent Switcher $Version ($Runtime, $Configuration)" -ForegroundColor Cyan

if (-not $SkipTests) {
    Write-Host "`n[1/5] Tests" -ForegroundColor Yellow
    & dotnet test $testProjectPath -c $Configuration --blame-hang --blame-hang-timeout 90s
    if ($LASTEXITCODE -ne 0) {
        throw "Tests failed (exit code $LASTEXITCODE)."
    }
} else {
    Write-Host "`n[1/5] Tests skipped" -ForegroundColor DarkGray
}

Write-Host "`n[2/5] Cleaning $stageDir" -ForegroundColor Yellow
if (Test-Path $stageDir) {
    Remove-Item -Recurse -Force $stageDir
}
if (Test-Path $zipPath) {
    Remove-Item -Force $zipPath
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Write-Host "`n[3/5] Publishing single-file build" -ForegroundColor Yellow
$publishArgs = @(
    'publish', $projectPath,
    '--artifacts-path', (Join-Path $repoRoot "artifacts\release-build\$releaseName"),
    "-p:Version=$Version",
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

if ($UpdateRepository) { $publishArgs += "-p:UpdateRepository=$UpdateRepository" }
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

Write-Host "`n[4/5] Adding documentation and license" -ForegroundColor Yellow
Copy-Item -LiteralPath $licensePath -Destination $stageDir
foreach ($file in 'README.md', 'README.ru.md', 'CONTRIBUTING.md', 'SECURITY.md') {
    Copy-Item -LiteralPath (Join-Path $repoRoot $file) -Destination $stageDir
}
$images = New-Item -ItemType Directory -Path (Join-Path $stageDir 'docs\images') -Force
foreach ($file in 'accounts-dark.png', 'accounts-light.png', 'tray.png', 'tray-ru.png') {
    Copy-Item -LiteralPath (Join-Path $repoRoot "docs\images\$file") -Destination $images.FullName
}

Get-ChildItem -Path $stageDir -Include *.pdb, *.xml -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

# Make sure no local data (databases, vault, logs, sessions) ended up in the package.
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
    throw "Package contains local user data, refusing to continue: $itemNames"
}

$exePath = Join-Path $stageDir 'AgentSwitcher.exe'
if (-not (Test-Path $exePath)) {
    throw "Expected release binary '$exePath' was not found."
}

$exeItem = Get-Item $exePath
if ($exeItem.Length -le 0) {
    throw "Release binary '$exePath' is empty (0 bytes)."
}

if (-not $NoZip) {
    Write-Host "`n[5/5] Zipping" -ForegroundColor Yellow
    Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -Force
    $zipItem = Get-Item $zipPath
}

Write-Host "`nDone." -ForegroundColor Green
Write-Host "  $exePath  $([math]::Round($exeItem.Length / 1MB, 1)) MB  SHA-256 $((Get-FileHash -Path $exePath -Algorithm SHA256).Hash)"
if (-not $NoZip -and (Test-Path $zipPath)) {
    Write-Host "  $zipPath  $([math]::Round($zipItem.Length / 1MB, 1)) MB  SHA-256 $((Get-FileHash -Path $zipPath -Algorithm SHA256).Hash)"
}
