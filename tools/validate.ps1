<#
Runs the repository's normal validation ladder as one command (audit M-13/M-14: the
CI-equivalent local gate for this intentionally local-only repository):

  1. Debug build (warnings as errors)    - must be 0 warnings / 0 errors
  2. Deterministic check runner          - every check must pass
  3. Release build (warnings as errors)  - must be 0 warnings / 0 errors

Usage:  powershell -ExecutionPolicy Bypass -File tools\validate.ps1

Exits non-zero at the first failing gate. Release-affecting work additionally needs the
documented temporary win-x64 publish + settled smoke, which stays a manual step.
#>

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# A running instance file-locks build output (standing rule: close it, never force-kill).
$app = Get-Process AchievementTracker.App -ErrorAction SilentlyContinue
if ($app) {
    Write-Host "AchievementTracker.App is running (PID $($app.Id)). Close it gracefully first." -ForegroundColor Red
    exit 1
}

function Invoke-Gate {
    param([string]$Name, [string[]]$GateArgs)
    Write-Host ""
    Write-Host "=== $Name ===" -ForegroundColor Cyan
    # Never pipe this through Select-Object -First N: truncating the pipeline terminates
    # the build/runner process early and reports a false failure (documented hazard).
    & dotnet @GateArgs
    if ($LASTEXITCODE -ne 0) {
        Write-Host "FAILED: $Name (exit $LASTEXITCODE)" -ForegroundColor Red
        exit $LASTEXITCODE
    }
}

Invoke-Gate 'Debug build (warnings as errors)' @('build', 'AchievementTracker.slnx', '-warnaserror')
Invoke-Gate 'Deterministic check runner' @('run', '--project', 'src/AchievementTracker.Checks')
Invoke-Gate 'Release build (warnings as errors)' @('build', 'AchievementTracker.slnx', '-c', 'Release', '-warnaserror')

Write-Host ""
Write-Host "All validation gates passed." -ForegroundColor Green
