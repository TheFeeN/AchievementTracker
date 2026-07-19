# Builds a proper multi-resolution Windows .ico from a square PNG.
#
# Windows picks a different embedded size per surface: 16px title bar, 32px
# taskbar, 48px Explorer, 256px large tiles. A single-size icon looks blurry
# or aliased everywhere it is not native.
#
# Format note: entries <= 128px are written as classic DIB (BITMAPINFOHEADER +
# bottom-up BGRA + AND mask) rather than PNG. PNG-compressed entries are legal
# since Vista and Windows renders them, but older/GDI+ consumers cannot decode
# them - System.Drawing renders such an icon as noise, which also makes the
# result impossible to preview or verify. Only the 256px entry uses PNG, which
# is the near-universal convention.
param(
    [Parameter(Mandatory = $true)][string]$Source,
    [Parameter(Mandatory = $true)][string]$Destination
)

Add-Type -AssemblyName System.Drawing

$sizes = 16, 24, 32, 48, 64, 128, 256
$src = [System.Drawing.Image]::FromFile((Resolve-Path $Source))

function Get-Scaled([System.Drawing.Image]$image, [int]$s) {
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.DrawImage($image, (New-Object System.Drawing.Rectangle(0, 0, $s, $s)))
    $g.Dispose()
    return $bmp
}

function ConvertTo-Dib([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width; $h = $bmp.Height
    $rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $data.Stride
    $pixels = New-Object byte[] ($stride * $h)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bmp.UnlockBits($data)

    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)

    # BITMAPINFOHEADER. Height is doubled: XOR image plus AND mask.
    $bw.Write([uint32]40)
    $bw.Write([int32]$w)
    $bw.Write([int32]($h * 2))
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]0)              # BI_RGB
    $bw.Write([uint32]($w * $h * 4))
    $bw.Write([int32]0); $bw.Write([int32]0)
    $bw.Write([uint32]0); $bw.Write([uint32]0)

    # XOR pixel data, bottom-up.
    for ($y = $h - 1; $y -ge 0; $y--) {
        $bw.Write($pixels, ($y * $stride), ($w * 4))
    }

    # AND mask: 1bpp, rows padded to 4 bytes. Zeroed - the alpha channel
    # already carries transparency for 32bpp entries.
    $maskRow = [Math]::Floor((($w + 31) / 32)) * 4
    $zeros = New-Object byte[] $maskRow
    for ($y = 0; $y -lt $h; $y++) { $bw.Write($zeros, 0, $maskRow) }

    $bw.Flush()
    $bytes = $ms.ToArray()
    $bw.Close(); $ms.Dispose()
    # Leading comma: PowerShell unrolls arrays on return, which would hand back
    # an Object[] of bytes. BinaryWriter.Write then matches no overload and
    # silently writes nothing, while .Length still looks correct - producing an
    # ICO whose directory points past the end of the file.
    return , $bytes
}

$blobs = @()
foreach ($s in $sizes) {
    $bmp = Get-Scaled $src $s
    if ($s -ge 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bytes = $ms.ToArray()
        $ms.Dispose()
        $kind = "png"
    }
    else {
        $bytes = ConvertTo-Dib $bmp
        $kind = "dib"
    }
    $bmp.Dispose()
    $blobs += , @{ Size = $s; Bytes = $bytes; Kind = $kind }
}
$src.Dispose()

$fs = [System.IO.File]::Create($Destination)
$bw = New-Object System.IO.BinaryWriter($fs)

# ICONDIR
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$blobs.Count)

$offset = 6 + (16 * $blobs.Count)
foreach ($b in $blobs) {
    $dim = if ($b.Size -ge 256) { 0 } else { $b.Size }   # 256 encodes as 0
    $bw.Write([byte]$dim)
    $bw.Write([byte]$dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$b.Bytes.Length)
    $bw.Write([uint32]$offset)
    $offset += $b.Bytes.Length
}
foreach ($b in $blobs) { $bw.Write([byte[]]$b.Bytes, 0, $b.Bytes.Length) }

$bw.Flush(); $bw.Close(); $fs.Close()

# Self-check: the last entry must end exactly at end-of-file. This catches a
# silently short write, which is what an unrolled array produces.
$expected = $offset
$actual = (Get-Item $Destination).Length
if ($expected -ne $actual) { throw "ICO truncated: directory expects $expected bytes, file is $actual" }

$out = Get-Item $Destination
"Wrote {0} ({1:N0} bytes)" -f $out.Name, $out.Length
$blobs | ForEach-Object { "  {0,3}px {1}  {2,8:N0} bytes" -f $_.Size, $_.Kind, $_.Bytes.Length }
