# Generates src/ReadyKvm.App/Assets/readykvm.ico (multi-size, PNG-compressed entries).
# Run with Windows PowerShell 5.1:  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
param([string]$Output = (Join-Path $PSScriptRoot "..\src\ReadyKvm.App\Assets\readykvm.ico"))

Add-Type -AssemblyName System.Drawing

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [single]$size
    $pad = [single]([Math]::Max(0.5, $s * 0.04))
    $rect = New-Object System.Drawing.RectangleF $pad, $pad, ($s - 2 * $pad), ($s - 2 * $pad)
    $radius = $s * 0.24
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $radius * 2
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 56, 112, 255)), ([System.Drawing.Color]::FromArgb(255, 132, 84, 246)), 45.0
    $g.FillPath($brush, $path)

    # Speed lines
    $lineWidth = [single]([Math]::Max(1.0, $s * 0.055))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(150, 255, 255, 255)), $lineWidth
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    if ($size -ge 24) {
        $g.DrawLine($pen, $s * 0.17, $s * 0.43, $s * 0.31, $s * 0.43)
        $g.DrawLine($pen, $s * 0.22, $s * 0.56, $s * 0.33, $s * 0.56)
    }

    # Pointer arrow
    $pts = @(
        (New-Object System.Drawing.PointF ($s * 0.40), ($s * 0.20)),
        (New-Object System.Drawing.PointF ($s * 0.40), ($s * 0.76)),
        (New-Object System.Drawing.PointF ($s * 0.525), ($s * 0.635)),
        (New-Object System.Drawing.PointF ($s * 0.615), ($s * 0.82)),
        (New-Object System.Drawing.PointF ($s * 0.69), ($s * 0.785)),
        (New-Object System.Drawing.PointF ($s * 0.60), ($s * 0.60)),
        (New-Object System.Drawing.PointF ($s * 0.78), ($s * 0.60))
    )
    $arrow = New-Object System.Drawing.Drawing2D.GraphicsPath
    $arrow.AddPolygon([System.Drawing.PointF[]]$pts)
    $g.FillPath([System.Drawing.Brushes]::White, $arrow)

    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bmp = New-IconBitmap $size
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
$png = New-IconBitmap 256
$png.Save((Join-Path (Split-Path $Output) "readykvm.png"), [System.Drawing.Imaging.ImageFormat]::Png)
$png.Dispose()
Write-Output "Wrote $Output"
