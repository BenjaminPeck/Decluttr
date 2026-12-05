<#
.SYNOPSIS
    Generates the Decluttr app icon (Decluttr.ico + Decluttr.png) with System.Drawing.

.DESCRIPTION
    A rounded blue square with three white bars getting shorter (a tidied-up list)
    and a small sparkle. The .ico holds PNG-compressed frames at 16-256 px.
    Run from Windows PowerShell 5.1:  .\tools\New-AppIcon.ps1
#>
param(
    [string]$OutDir = (Join-Path $PSScriptRoot '..\src\Decluttr.App\Assets')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [single]$size
    $pad = [Math]::Max(0.5, $s * 0.04)

    # Background: rounded square, diagonal blue gradient.
    $bgRect = New-Object System.Drawing.RectangleF($pad, $pad, ($s - 2 * $pad), ($s - 2 * $pad))
    $bgPath = New-RoundedRect $bgRect.X $bgRect.Y $bgRect.Width $bgRect.Height ($s * 0.22)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $bgRect,
        [System.Drawing.Color]::FromArgb(255, 0x4F, 0xA3, 0xF7),
        [System.Drawing.Color]::FromArgb(255, 0x0B, 0x5C, 0xC4),
        [System.Drawing.Drawing2D.LinearGradientMode]::ForwardDiagonal)
    $g.FillPath($bgBrush, $bgPath)

    # Three white bars, left aligned, getting shorter.
    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $barH = $s * 0.115
    $left = $s * 0.22
    $widths = @(0.56, 0.42, 0.28)
    $tops = @(0.30, 0.47, 0.64)
    for ($i = 0; $i -lt 3; $i++) {
        $bar = New-RoundedRect $left ($s * $tops[$i]) ($s * $widths[$i]) $barH ($barH / 2)
        $g.FillPath($white, $bar)
        $bar.Dispose()
    }

    # Sparkle (four-point star) at bottom right; skipped at tiny sizes where it turns to mush.
    if ($size -ge 24) {
        $cx = $s * 0.71; $cy = $s * 0.70; $r = $s * 0.13; $k = $r * 0.28
        $pts = @(
            (New-Object System.Drawing.PointF($cx, ($cy - $r))),
            (New-Object System.Drawing.PointF(($cx + $k), ($cy - $k))),
            (New-Object System.Drawing.PointF(($cx + $r), $cy)),
            (New-Object System.Drawing.PointF(($cx + $k), ($cy + $k))),
            (New-Object System.Drawing.PointF($cx, ($cy + $r))),
            (New-Object System.Drawing.PointF(($cx - $k), ($cy + $k))),
            (New-Object System.Drawing.PointF(($cx - $r), $cy)),
            (New-Object System.Drawing.PointF(($cx - $k), ($cy - $k)))
        )
        $g.FillPolygon($white, [System.Drawing.PointF[]]$pts)
    }

    $white.Dispose(); $bgBrush.Dispose(); $bgPath.Dispose(); $g.Dispose()
    return $bmp
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

# PNG frames for the .ico.
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$frames = foreach ($sz in $sizes) {
    $bmp = New-IconBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}

# ICO container: ICONDIR + ICONDIRENTRY[] + PNG data.
$icoPath = Join-Path $OutDir 'Decluttr.ico'
$fs = [System.IO.File]::Create($icoPath)
$w = New-Object System.IO.BinaryWriter($fs)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim)
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$frames[$i].Length); $w.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $w.Write($f) }
$w.Dispose()

# Standalone PNG for in-app use (title bar).
$png = New-IconBitmap 256
$png.Save((Join-Path $OutDir 'Decluttr.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$png.Dispose()

Write-Host "Wrote $icoPath and Decluttr.png"
