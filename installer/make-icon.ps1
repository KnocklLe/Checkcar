# Dessine l'icône de CheckCar (jauge + coche sur fond bleu) et l'enregistre en .ico multi-tailles.
# Usage : powershell -ExecutionPolicy Bypass -File installer\make-icon.ps1
param(
    [string]$Output = (Join-Path $PSScriptRoot "..\src\CheckCar.App\Assets\CheckCar.ico"),
    [string]$PreviewPng = ""
)

Add-Type -AssemblyName System.Drawing

function New-IconBitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # Fond : carré arrondi, dégradé bleu
    $m = [Math]::Max(0.5, $s * 0.03)
    $w = $s - 2 * $m
    $r = $w * 0.22
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($m, $m, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($m + $w - 2 * $r, $m, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($m + $w - 2 * $r, $m + $w - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($m, $m + $w - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()
    $rect = New-Object System.Drawing.RectangleF $m, $m, $w, $w
    $top = [System.Drawing.Color]::FromArgb(255, 0x1A, 0x7F, 0xD8)
    $bottom = [System.Drawing.Color]::FromArgb(255, 0x0B, 0x4A, 0x8F)
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $top, $bottom, 90
    $g.FillPath($bg, $path)

    $white = [System.Drawing.Color]::White
    $round = [System.Drawing.Drawing2D.LineCap]::Round

    # Jauge (compteur) : seulement à partir de 48 px, sinon elle brouille la coche
    if ($s -ge 48) {
        $arcPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(150, 255, 255, 255)), ($s * 0.055)
        $arcPen.StartCap = $round; $arcPen.EndCap = $round
        $rad = $s * 0.30
        $cx = $s * 0.5; $cy = $s * 0.54
        $g.DrawArc($arcPen, [single]($cx - $rad), [single]($cy - $rad), [single](2 * $rad), [single](2 * $rad), 150, 240)
        # Graduations
        $tickPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(150, 255, 255, 255)), ($s * 0.03)
        $tickPen.StartCap = $round; $tickPen.EndCap = $round
        foreach ($a in 150, 210, 270, 330, 390) {
            $t = $a * [Math]::PI / 180
            $r1 = $rad * 0.70; $r2 = $rad * 0.82
            $g.DrawLine($tickPen, [single]($cx + $r1 * [Math]::Cos($t)), [single]($cy + $r1 * [Math]::Sin($t)),
                [single]($cx + $r2 * [Math]::Cos($t)), [single]($cy + $r2 * [Math]::Sin($t)))
        }
    }

    # Coche
    $checkWidth = if ($s -ge 48) { $s * 0.095 } else { $s * 0.13 }
    $checkPen = New-Object System.Drawing.Pen $white, $checkWidth
    $checkPen.StartCap = $round; $checkPen.EndCap = $round
    $checkPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    if ($s -ge 48) {
        $pts = @((New-Object System.Drawing.PointF ($s * 0.36), ($s * 0.58)),
                 (New-Object System.Drawing.PointF ($s * 0.46), ($s * 0.68)),
                 (New-Object System.Drawing.PointF ($s * 0.66), ($s * 0.45)))
    } else {
        $pts = @((New-Object System.Drawing.PointF ($s * 0.27), ($s * 0.53)),
                 (New-Object System.Drawing.PointF ($s * 0.43), ($s * 0.69)),
                 (New-Object System.Drawing.PointF ($s * 0.74), ($s * 0.34)))
    }
    $g.DrawLines($checkPen, [System.Drawing.PointF[]]$pts)

    $g.Dispose()
    return $bmp
}

# Image au format bitmap d'icône classique (BGRA de bas en haut + masque), lu par tous les programmes.
function ConvertTo-IconDib([System.Drawing.Bitmap]$bmp) {
    $s = $bmp.Width
    $data = $bmp.LockBits((New-Object System.Drawing.Rectangle 0, 0, $s, $s),
        [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $pixels = New-Object byte[] ($s * $s * 4)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bmp.UnlockBits($data)

    $maskRow = [int]([Math]::Floor(($s + 31) / 32) * 4)
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $ms
    $w.Write([UInt32]40); $w.Write([Int32]$s); $w.Write([Int32](2 * $s))
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]0)
    $w.Write([UInt32]($s * $s * 4 + $maskRow * $s))
    $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
    for ($y = $s - 1; $y -ge 0; $y--) { $w.Write($pixels, $y * $s * 4, $s * 4) }
    $w.Write((New-Object byte[] ($maskRow * $s)))
    $w.Flush()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    if ($s -ge 256) {
        # La grande taille en PNG (format prévu par Windows pour 256 px)
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bytes = $ms.ToArray()
        if ($PreviewPng) { $bmp.Save($PreviewPng, [System.Drawing.Imaging.ImageFormat]::Png) }
    } else {
        $bytes = ConvertTo-IconDib $bmp
    }
    $bmp.Dispose()
    , $bytes
}

# Fichier .ico : en-tête, répertoire, puis les images PNG
New-Item -ItemType Directory -Force (Split-Path $Output) | Out-Null
$fs = [System.IO.File]::Create($Output)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $images[$i].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($img in $images) { $bw.Write($img) }
$bw.Close()
Write-Host "Icône écrite : $Output"
