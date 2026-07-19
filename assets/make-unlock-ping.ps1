# Generates the short unlock ping played when an achievement/trophy notification appears.
#
# The sound is generated rather than bundled from an external source so it stays reproducible and
# carries no licence question, matching make-app-icon.ps1. Two soft sine notes a fifth apart, each
# with a quick attack and exponential decay, at a deliberately low peak — the app plays this on top
# of whatever the owner is already listening to.
#
# Hard-won (see AGENTS.md): PowerShell unrolls arrays on `return`, which silently produced an
# Object[] and a corrupt file during the app-icon work. Every byte here is therefore written
# inline through one BinaryWriter, byte arrays are cast explicitly at the call, and the finished
# file length is asserted against the header before the script exits successfully.

[CmdletBinding()]
param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\src\AchievementTracker.App\Assets\unlock-ping.wav')
)

$ErrorActionPreference = 'Stop'

$sampleRate    = 44100
$channels      = 1
$bitsPerSample = 16
$durationSec   = 0.55

# A5 then E6 — a rising fifth reads as "reward" rather than "alert".
$notes = @(
    @{ Freq = 880.00;  Start = 0.000; Amp = 0.30 },
    @{ Freq = 1318.51; Start = 0.075; Amp = 0.26 }
)
$decayTau   = 0.16
$attackSec  = 0.004
$releaseSec = 0.020
$targetPeak = 0.32

$totalSamples = [int]($sampleRate * $durationSec)
$samples = New-Object 'System.Double[]' $totalSamples

foreach ($note in $notes) {
    $startSample = [int]($note.Start * $sampleRate)
    for ($i = $startSample; $i -lt $totalSamples; $i++) {
        $t = ($i - $startSample) / $sampleRate
        $envelope = [Math]::Exp(-$t / $decayTau)
        if ($t -lt $attackSec) { $envelope = $envelope * ($t / $attackSec) }
        $angle = 2.0 * [Math]::PI * $note.Freq * $t
        # A touch of second harmonic keeps it from sounding like a test tone.
        $value = [Math]::Sin($angle) + (0.18 * [Math]::Sin(2.0 * $angle))
        $samples[$i] = $samples[$i] + ($note.Amp * $envelope * $value)
    }
}

# Force true silence at the end so playback cannot finish on a click.
$releaseSamples = [int]($releaseSec * $sampleRate)
for ($i = $totalSamples - $releaseSamples; $i -lt $totalSamples; $i++) {
    $samples[$i] = $samples[$i] * (($totalSamples - 1 - $i) / $releaseSamples)
}

$peak = 0.0
foreach ($sample in $samples) {
    $magnitude = [Math]::Abs($sample)
    if ($magnitude -gt $peak) { $peak = $magnitude }
}
if ($peak -le 0) { throw 'Generated a silent buffer.' }
$scale = $targetPeak / $peak

$blockAlign = $channels * ($bitsPerSample / 8)
$dataBytes  = $totalSamples * $blockAlign

$directory = Split-Path -Parent $OutputPath
if (-not (Test-Path $directory)) { New-Item -ItemType Directory -Path $directory -Force | Out-Null }

$stream = [System.IO.File]::Create($OutputPath)
$writer = New-Object System.IO.BinaryWriter($stream)
try {
    $writer.Write([byte[]][System.Text.Encoding]::ASCII.GetBytes('RIFF'))
    $writer.Write([int](36 + $dataBytes))
    $writer.Write([byte[]][System.Text.Encoding]::ASCII.GetBytes('WAVE'))
    $writer.Write([byte[]][System.Text.Encoding]::ASCII.GetBytes('fmt '))
    $writer.Write([int]16)
    $writer.Write([int16]1)                # PCM, uncompressed
    $writer.Write([int16]$channels)
    $writer.Write([int]$sampleRate)
    $writer.Write([int]($sampleRate * $blockAlign))
    $writer.Write([int16]$blockAlign)
    $writer.Write([int16]$bitsPerSample)
    $writer.Write([byte[]][System.Text.Encoding]::ASCII.GetBytes('data'))
    $writer.Write([int]$dataBytes)

    foreach ($sample in $samples) {
        $value = [int][Math]::Round($sample * $scale * 32767.0)
        if ($value -gt 32767)  { $value = 32767 }
        if ($value -lt -32768) { $value = -32768 }
        $writer.Write([int16]$value)
    }
}
finally {
    $writer.Dispose()
    $stream.Dispose()
}

$expectedLength = 44 + $dataBytes
$actualLength = (Get-Item $OutputPath).Length
if ($actualLength -ne $expectedLength) {
    throw "Wrote $actualLength bytes but the header describes $expectedLength."
}

Write-Host "Wrote $OutputPath ($actualLength bytes, $totalSamples samples, $sampleRate Hz)."
