# Generates src/ReadyKvm.App/Assets/readykvm.ico (multi-size, PNG-compressed entries) and readykvm.png, and
# linux/icons/readykvm-<size>.png for Linux app menus.
# The design ("gold frames") is src/ReadyKvm.App/Assets/readykvm.svg. This script draws the same shapes on its
# 64-unit grid, at high resolution, then scales down to each icon size so every edge is smooth.
# Run with Windows PowerShell 5.1:  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
param([string]$Output = (Join-Path $PSScriptRoot "..\src\ReadyKvm.App\Assets\readykvm.ico"))

Add-Type -AssemblyName System.Drawing

$Gold = [System.Drawing.Color]::FromArgb(255, 0xD4, 0xAF, 0x37)
$Black = [System.Drawing.Color]::FromArgb(255, 0x14, 0x14, 0x14)
$MasterSize = 1024

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Fill-Shape($g, [System.Drawing.Color]$color, [single]$x, [single]$y, [single]$w, [single]$h, [single]$r = 0) {
    $brush = New-Object System.Drawing.SolidBrush $color
    if ($r -gt 0) {
        $path = New-RoundedRect $x $y $w $h $r
        $g.FillPath($brush, $path)
        $path.Dispose()
    } else {
        $g.FillRectangle($brush, $x, $y, $w, $h)
    }
    $brush.Dispose()
}

# One monitor: gold frame, black screen and a black power light. (x, y) is the frame's top-left corner.
function Draw-Monitor($g, [single]$x, [single]$y) {
    Fill-Shape $g $Gold $x $y 38 27 3.5
    Fill-Shape $g $Black ($x + 3.5) ($y + 3.5) 31 17 1.5
    Fill-Shape $g $Black ($x + 28.5) ($y + 22.6) 5 1.8 0.9
}

# Draws the icon at $MasterSize pixels (64 units = the whole bitmap).
function New-MasterBitmap {
    $bmp = New-Object System.Drawing.Bitmap $MasterSize, $MasterSize, ([System.Drawing.Imaging.PixelFormat]::Format32bppPArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.ScaleTransform($MasterSize / 64.0, $MasterSize / 64.0)
    $g.TranslateTransform(0, 1.5)

    # Stand
    Fill-Shape $g $Gold 21.5 49 5 5
    Fill-Shape $g $Gold 15 53.5 18 4 2

    # Back monitor, kept clear of the area around the front monitor so a gap separates them.
    $gap = New-RoundedRect 2 19 44 33 6.5
    $g.SetClip($gap, [System.Drawing.Drawing2D.CombineMode]::Exclude)
    Draw-Monitor $g 21 7
    $g.ResetClip()
    $gap.Dispose()

    # Front monitor
    Draw-Monitor $g 5 22

    $g.Dispose()
    return $bmp
}

function Resize-Bitmap([System.Drawing.Bitmap]$src, [int]$size) {
    $dst = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppPArgb)
    $g = [System.Drawing.Graphics]::FromImage($dst)
    $g.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $attributes = New-Object System.Drawing.Imaging.ImageAttributes
    $attributes.SetWrapMode([System.Drawing.Drawing2D.WrapMode]::TileFlipXY)
    $g.DrawImage($src, (New-Object System.Drawing.Rectangle 0, 0, $size, $size), 0, 0, $src.Width, $src.Height, [System.Drawing.GraphicsUnit]::Pixel, $attributes)
    $attributes.Dispose()
    $g.Dispose()
    return $dst
}

# Halves the master step by step (each step averages 2x2 pixels), then makes the last step to the exact size.
function New-IconBitmap([System.Drawing.Bitmap]$master, [int]$size) {
    $current = $master
    while ($current.Width / 2 -ge $size) {
        $next = Resize-Bitmap $current ([int]($current.Width / 2))
        if ($current -ne $master) { $current.Dispose() }
        $current = $next
    }
    if ($current.Width -ne $size) {
        $next = Resize-Bitmap $current $size
        if ($current -ne $master) { $current.Dispose() }
        $current = $next
    }
    if ($current -eq $master) { $current = Resize-Bitmap $master $size }
    return $current
}

$master = New-MasterBitmap
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bmp = New-IconBitmap $master $size
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}

New-Item -ItemType Directory -Force -Path (Split-Path $Output) | Out-Null
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Resolve-Path (Split-Path $Output)).Path + "\" + (Split-Path $Output -Leaf), $out.ToArray())

# Also save a 256px PNG for use inside the app UI.
$png = New-IconBitmap $master 256
$png.Save((Join-Path (Split-Path $Output) "readykvm.png"), [System.Drawing.Imaging.ImageFormat]::Png)
$png.Dispose()

# And one PNG per size Linux app menus and panels ask for (install.sh puts them in the hicolor icon theme).
$linuxIcons = Join-Path $PSScriptRoot "..\linux\icons"
New-Item -ItemType Directory -Force -Path $linuxIcons | Out-Null
foreach ($size in 16, 22, 24, 32, 48, 64, 128) {
    $png = New-IconBitmap $master $size
    $png.Save((Join-Path (Resolve-Path $linuxIcons).Path "readykvm-$size.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $png.Dispose()
}
$master.Dispose()
Write-Output "Wrote $Output"
