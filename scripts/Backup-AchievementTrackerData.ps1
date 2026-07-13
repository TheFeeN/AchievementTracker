[CmdletBinding()]
param(
    [string]$SourceDirectory = (Join-Path $env:APPDATA 'AchievementTracker'),
    [string]$DestinationRoot = (Join-Path $PSScriptRoot '..\local-backups')
)

$ErrorActionPreference = 'Stop'

if (Get-Process -Name 'AchievementTracker' -ErrorAction SilentlyContinue) {
    throw 'Achievement Tracker is running. Close it before backing up settings and SQLite files.'
}

if (-not (Test-Path -LiteralPath $SourceDirectory -PathType Container)) {
    throw "Achievement Tracker data directory was not found: $SourceDirectory"
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$destination = Join-Path $DestinationRoot $stamp
New-Item -ItemType Directory -Path $destination -Force | Out-Null

$names = @('settings.json', 'cache.db', 'cache.db-wal', 'cache.db-shm')
foreach ($name in $names) {
    $source = Join-Path $SourceDirectory $name
    if (Test-Path -LiteralPath $source -PathType Leaf) {
        Copy-Item -LiteralPath $source -Destination $destination
    }
}

$copied = Get-ChildItem -LiteralPath $destination -File
if ($copied.Count -eq 0) {
    throw "No Achievement Tracker settings or cache files were found in $SourceDirectory"
}

$manifest = foreach ($file in $copied) {
    $hash = Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256
    [pscustomobject]@{
        File = $file.Name
        Bytes = $file.Length
        SHA256 = $hash.Hash
    }
}
$manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $destination 'manifest.json') -Encoding utf8

Write-Output $destination
