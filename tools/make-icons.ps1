# Generuje ikonę Tandem: dwa splecione pierścienie na fioletowym gradiencie.
#   windows/Tandem.Windows/Assets/tandem.ico           (zasobnik, okna, plik .exe)
#   ios/Tandem/Assets.xcassets/AppIcon.appiconset/AppIcon.png  (1024x1024, bez przezroczystości)
# Uruchom z katalogu głównego repo:  powershell -File tools\make-icons.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot

function New-TandemBitmap([int]$size, [bool]$rounded) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
    $c1 = [System.Drawing.Color]::FromArgb(255, 79, 70, 229)   # indygo
    $c2 = [System.Drawing.Color]::FromArgb(255, 168, 85, 247)  # fiolet
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $c1, $c2, 45.0

    if ($rounded) {
        $r = [single]($size * 0.22)
        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
        $path.AddArc(0, 0, 2 * $r, 2 * $r, 180, 90)
        $path.AddArc($size - 2 * $r, 0, 2 * $r, 2 * $r, 270, 90)
        $path.AddArc($size - 2 * $r, $size - 2 * $r, 2 * $r, 2 * $r, 0, 90)
        $path.AddArc(0, $size - 2 * $r, 2 * $r, 2 * $r, 90, 90)
        $path.CloseFigure()
        $g.FillPath($brush, $path)
    } else {
        $g.FillRectangle($brush, $rect)
    }

    # Dwa pierścienie: środki w 39% i 61% szerokości.
    $ringR = $size * 0.20
    $stroke = [Math]::Max(1.5, $size * 0.085)
    $cy = $size / 2
    $cx1 = $size * 0.39
    $cx2 = $size * 0.61
    $white = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $stroke
    $soft = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 233, 228, 255)), $stroke

    $g.DrawEllipse($white, [single]($cx1 - $ringR), [single]($cy - $ringR), [single](2 * $ringR), [single](2 * $ringR))
    $g.DrawEllipse($soft,  [single]($cx2 - $ringR), [single]($cy - $ringR), [single](2 * $ringR), [single](2 * $ringR))
    # Górne skrzyżowanie: lewy pierścień "nad" prawym - efekt splecenia.
    $g.DrawArc($white, [single]($cx1 - $ringR), [single]($cy - $ringR), [single](2 * $ringR), [single](2 * $ringR), -80, 45)

    $g.Dispose()
    return $bmp
}

function Get-PngBytes($bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    return , $ms.ToArray()
}

# --- Windows .ico (wpisy PNG, obsługiwane od Visty) ---
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) { , (Get-PngBytes (New-TandemBitmap $s $true)) }

$icoPath = Join-Path $root "windows\Tandem.Windows\Assets\tandem.ico"
New-Item -ItemType Directory -Force (Split-Path $icoPath) | Out-Null
$fs = [System.IO.File]::Create($icoPath)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $images[$i].Length
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($img in $images) { $w.Write([byte[]]$img) }
$w.Close()
Write-Output "Zapisano $icoPath"

# --- iOS AppIcon 1024x1024 bez kanału alfa ---
$src = New-TandemBitmap 1024 $false
$opaque = New-Object System.Drawing.Bitmap 1024, 1024, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$g = [System.Drawing.Graphics]::FromImage($opaque)
$g.DrawImage($src, 0, 0, 1024, 1024)
$g.Dispose()
$iconDir = Join-Path $root "ios\Tandem\Assets.xcassets\AppIcon.appiconset"
New-Item -ItemType Directory -Force $iconDir | Out-Null
$opaque.Save((Join-Path $iconDir "AppIcon.png"), [System.Drawing.Imaging.ImageFormat]::Png)
Write-Output "Zapisano $iconDir\AppIcon.png"
