<#
Builds the distributable .exe and assembles the release folder as one command.

  1. Reads the version from AchievementTracker.App.csproj
  2. Publishes a single-file, framework-dependent win-x64 build
  3. Copies the friend-facing README, licence and third-party notices beside it
  4. Writes SHA256.txt in the established format
  5. Optionally zips the folder for uploading to a GitHub release

Output goes to publish\<version>\ -- the folder is the bare version number
(owner-set 15 August 2026). Nothing here is committed: publish/ is gitignored.

Usage:
  powershell -ExecutionPolicy Bypass -File tools\publish.ps1
  powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -Zip

The published exe is framework-dependent: whoever runs it needs the .NET 10
Desktop Runtime. It is deliberately unsigned, so SmartScreen will warn -- the
README copied in beside it explains both.
#>

param(
    [switch]$Zip
)

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# Deliberately a NOTE, not a gate. The owner's app stays open through builds (owner-set
# 14 August 2026), and a Release publish writes to bin\Release and publish\<version>\ --
# neither is the Debug output or staged-build\ a running instance holds open. If a lock
# does occur, dotnet reports it plainly and the exit-code check below stops us.
$app = Get-Process AchievementTracker.App -ErrorAction SilentlyContinue
if ($app) {
    Write-Host "Note: AchievementTracker.App is running (PID $($app.Id)). That is fine here -- this publishes to a separate folder." -ForegroundColor DarkGray
}

$csproj = Join-Path $root 'src\AchievementTracker.App\AchievementTracker.App.csproj'
$version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { Write-Host "Could not read <Version> from the csproj." -ForegroundColor Red; exit 1 }

$out = Join-Path $root "publish\$version"
Write-Host ""
Write-Host "=== Publishing $version -> publish\$version ===" -ForegroundColor Cyan

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force -Path $out | Out-Null

& dotnet publish src/AchievementTracker.App -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out --nologo
if ($LASTEXITCODE -ne 0) { Write-Host "Publish failed (exit $LASTEXITCODE)." -ForegroundColor Red; exit $LASTEXITCODE }

$exe = Join-Path $out 'AchievementTracker.App.exe'
if (-not (Test-Path $exe)) { Write-Host "No exe produced." -ForegroundColor Red; exit 1 }

# The documents that must ship beside every artifact.
Copy-Item (Join-Path $root 'docs\RELEASE-README.md')        (Join-Path $out 'README.md') -Force
Copy-Item (Join-Path $root 'LICENSE')                       (Join-Path $out 'LICENSE.txt') -Force
Copy-Item (Join-Path $root 'docs\THIRD-PARTY-NOTICES.md')   $out -Force
# Owner-set 18 August 2026: the release notes on GitHub stay short and bulleted, and point here
# for the detail. This is the repo's own CHANGELOG, copied rather than re-authored, deliberately:
# a second hand-written account of the same changes would be a fourth place to keep true, and on
# 18 August one false claim was found living in three of them at once.
Copy-Item (Join-Path $root 'CHANGELOG.md')                  $out -Force

$hash = (Get-FileHash $exe -Algorithm SHA256).Hash
@"
AchievementTracker.App.exe (v$version)
SHA-256: $hash

To verify on Windows: open PowerShell in this folder and run
  Get-FileHash .\AchievementTracker.App.exe -Algorithm SHA256
The output must match the hash above exactly.
"@ | Set-Content -Path (Join-Path $out 'SHA256.txt') -Encoding utf8

# Read the stamp from the file header. NEVER run the exe to check its version:
# it is a WPF app and ignores unknown arguments, so it would just launch.
$stamped = (Get-Item $exe).VersionInfo.FileVersion

Write-Host ""
Write-Host "Built $version" -ForegroundColor Green
Write-Host ("  folder      : {0}" -f $out)
Write-Host ("  exe         : {0:N0} bytes, stamped {1}" -f (Get-Item $exe).Length, $stamped)
Write-Host ("  SHA-256     : {0}" -f $hash)
Get-ChildItem $out -File | ForEach-Object { Write-Host ("  {0}" -f $_.Name) }

if ($Zip) {
    # NOT $zip: PowerShell variable names are case-insensitive, so a local $zip IS the
    # [switch]$Zip parameter -- assigning a path to it throws a metadata error and leaves
    # the variable reading "True". Cost one confusing run to find.
    #
    # Sits in publish\ NEXT TO its <version> folder, not inside it and not at the repo root
    # (owner request, 15 August 2026: keep the root uncluttered). Inside the folder would be
    # worse than untidy -- Compress-Archive would be writing into the very directory it is
    # reading, so the zip would race to include itself.
    $zipPath = Join-Path $root "publish\$version.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

    # Compress-Archive writes a non-terminating error and still leaves a stub zip behind when a
    # file is locked -- a freshly written exe often is, briefly, while antivirus reads it. The
    # first version of this script announced "Zipped for upload" over a 0.0 MB stub, which is
    # exactly the kind of cheerful lie the rest of this project exists to avoid. Retry, then
    # verify the result is real before claiming anything.
    $zipped = $false
    foreach ($attempt in 1..3) {
        try {
            Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zipPath `
                -CompressionLevel Optimal -ErrorAction Stop
            $zipped = $true
            break
        }
        catch {
            if (Test-Path $zipPath) { Remove-Item $zipPath -Force -ErrorAction SilentlyContinue }
            if ($attempt -lt 3) {
                Write-Host ("  zip attempt {0} failed ({1}); retrying in 3s..." -f $attempt, $_.Exception.GetType().Name) -ForegroundColor DarkGray
                Start-Sleep -Seconds 3
            }
        }
    }

    # A zip smaller than the exe cannot contain it, whatever the exit status said.
    $exeBytes = (Get-Item $exe).Length
    if (-not $zipped -or -not (Test-Path $zipPath) -or (Get-Item $zipPath).Length -lt ($exeBytes / 4)) {
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force -ErrorAction SilentlyContinue }
        Write-Host ""
        Write-Host "ZIP FAILED. The folder above is complete and usable; only the archive is missing." -ForegroundColor Red
        Write-Host "Something is holding the exe open (antivirus, or a running copy). Try again in a moment," -ForegroundColor Red
        Write-Host "or zip publish\$version\ yourself from Explorer." -ForegroundColor Red
        exit 1
    }

    Write-Host ""
    Write-Host ("Zipped for upload: {0} ({1:N1} MB)" -f $zipPath, ((Get-Item $zipPath).Length / 1MB)) -ForegroundColor Green
}

Write-Host ""
Write-Host "Smoke it before sharing: launch it yourself and check it opens and loads." -ForegroundColor Cyan
