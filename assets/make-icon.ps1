# Draws the copyfix icon (two overlapping folders with a check mark) and writes
#   assets\copyfix.ico              - used as the exe icon
#   assets\png\icon-<size>.png      - for store listings / packaging
# Run again after changing the drawing:  powershell -File assets\make-icon.ps1
Add-Type -AssemblyName System.Drawing
$dir = $PSScriptRoot
New-Item -ItemType Directory -Force "$dir\png" | Out-Null

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Folder([single]$x, [single]$y, [single]$w, [single]$h) {
    # a folder: small tab on the top-left plus the body
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tab = New-RoundRect $x $y ($w * 0.46) ($h * 0.30) ($h * 0.09)
    $body = New-RoundRect $x ($y + $h * 0.16) $w ($h * 0.84) ($h * 0.10)
    $p.AddPath($tab, $false)
    $p.AddPath($body, $false)
    $p.FillMode = [System.Drawing.Drawing2D.FillMode]::Winding
    return $p
}

function New-IconBitmap([int]$size) {
    $s = 256
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    # background tile
    $tile = New-RoundRect 8 8 240 240 48
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.PointF(0, 0)), (New-Object System.Drawing.PointF(0, 256)),
        [System.Drawing.Color]::FromArgb(255, 37, 99, 235), [System.Drawing.Color]::FromArgb(255, 29, 58, 138))
    $g.FillPath($bg, $tile)

    # back folder (the original) and front folder (the copy)
    $back = New-Folder 44 58 124 96
    $g.FillPath((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(150, 255, 255, 255))), $back)
    $front = New-Folder 78 98 124 96
    $g.FillPath((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 255, 255, 255))), $front)

    # check badge
    $g.FillEllipse((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 29, 58, 138))), 140, 140, 96, 96)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 34, 197, 94))), 146, 146, 84, 84)
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 13)
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF(168, 190)), (New-Object System.Drawing.PointF(183, 205)), (New-Object System.Drawing.PointF(210, 174))))
    $g.Dispose()

    if ($size -eq $s) { return $bmp }
    $small = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g2 = [System.Drawing.Graphics]::FromImage($small)
    $g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g2.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g2.DrawImage($bmp, 0, 0, $size, $size)
    $g2.Dispose(); $bmp.Dispose()
    return $small
}

# PNGs
$pngs = @{}
foreach ($size in 16, 24, 32, 44, 48, 50, 64, 150, 256, 300) {
    $b = New-IconBitmap $size
    $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $b.Dispose()
    $pngs[$size] = $ms.ToArray()
    [System.IO.File]::WriteAllBytes("$dir\png\icon-$size.png", $pngs[$size])
}

# ICO (PNG-compressed entries)
$sizes = 16, 24, 32, 48, 64, 256
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($size in $sizes) {
    $dim = if ($size -ge 256) { 0 } else { $size }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$size].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$size].Length
}
foreach ($size in $sizes) { $w.Write($pngs[$size]) }
$w.Flush()
[System.IO.File]::WriteAllBytes("$dir\copyfix.ico", $out.ToArray())
"icon written: $dir\copyfix.ico ($($out.Length) bytes)"
