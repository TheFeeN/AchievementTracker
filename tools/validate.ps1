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

# A running instance file-locks build output ONLY if it is running FROM that output. The two
# builds below write to src\**\bin\, so an instance launched from there would make them fail;
# one launched from publish\<version>\ or anywhere else locks nothing this script touches, and
# the owner keeps his publish build open through builds by design (owner-set 14 August 2026,
# reaffirmed 23 August: "if i'm running a publish.exe build then this is fine"). Until
# 23 August this gate refused on the process NAME alone and sent him to close an app that was
# in nobody's way. Standing rule unchanged: when it IS in the way, he closes it; never force-kill.
$buildOutput = Join-Path $root 'src'
foreach ($app in @(Get-Process AchievementTracker.App -ErrorAction SilentlyContinue)) {
    $path = $app.Path
    if (-not $path) {
        # An elevated or otherwise unreadable process: we cannot tell where it runs from, and a
        # wrong guess costs a confusing mid-ladder failure, so refuse and say why.
        Write-Host "AchievementTracker.App is running (PID $($app.Id)) and its path cannot be read. Close it gracefully first." -ForegroundColor Red
        exit 1
    }
    if ($path.StartsWith($buildOutput, [System.StringComparison]::OrdinalIgnoreCase)) {
        Write-Host "AchievementTracker.App is running FROM the build output (PID $($app.Id), $path). Close it gracefully first." -ForegroundColor Red
        exit 1
    }
    Write-Host "Note: AchievementTracker.App is running (PID $($app.Id), $path). That is fine here -- nothing below writes to that folder." -ForegroundColor DarkGray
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
