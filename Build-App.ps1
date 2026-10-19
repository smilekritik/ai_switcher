[CmdletBinding()]
param(
    [switch]$NoPause,
    [switch]$SkipTests,
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$exitCode = 0
$solutionPath = Join-Path $PSScriptRoot 'AgentSwitcher.sln'
$projectPath = Join-Path $PSScriptRoot 'src\AgentSwitcher.App\AgentSwitcher.App.csproj'
$outputDirectory = if ([string]::IsNullOrWhiteSpace($OutputPath)) { Join-Path $PSScriptRoot 'publish\agent-switcher' } else { $OutputPath }

function Invoke-DotNet {
    param([Parameter(Mandatory)][string[]]$Arguments)

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet command failed with exit code $LASTEXITCODE."
    }
}

try {
    # Check if target executable is currently running and close it cleanly
    $runningProcesses = Get-Process -Name 'AgentSwitcher' -ErrorAction SilentlyContinue
    if ($runningProcesses) {
        Write-Host "Closing running AgentSwitcher instance ($($runningProcesses.Count) process(es))..." -ForegroundColor Yellow
        $runningProcesses | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 600
    }

    Write-Host 'Restoring dependencies...' -ForegroundColor Cyan
    Invoke-DotNet @('restore', $solutionPath)

    if (-not $SkipTests) {
        Write-Host 'Running tests...' -ForegroundColor Cyan
        Invoke-DotNet @('test', $solutionPath, '-c', 'Release', '--no-restore')
    }

    Write-Host 'Publishing Agent Switcher (win-x64 single-file)...' -ForegroundColor Cyan
    Invoke-DotNet @(
        'publish', $projectPath,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-o', $outputDirectory
    )

    $applicationPath = Join-Path $outputDirectory 'AgentSwitcher.exe'
    Write-Host ''
    Write-Host 'Build completed successfully:' -ForegroundColor Green
    Write-Host $applicationPath -ForegroundColor Green
}
catch {
    $exitCode = 1
    Write-Host ''
    Write-Host 'Build failed:' -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
}
finally {
    if (-not $NoPause) {
        Write-Host ''
        Read-Host 'Press Enter to close this window'
    }
}

exit $exitCode
