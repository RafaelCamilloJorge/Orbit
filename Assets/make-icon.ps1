# Gera Assets\Orbit.ico a partir do logo (o anel laranja e verde) em todos os tamanhos que o Windows usa.
# Rodar de novo só se o logo mudar:  powershell -ExecutionPolicy Bypass -File Assets\make-icon.ps1
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = "Stop"
$out = Join-Path $PSScriptRoot "Orbit.ico"
$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256

function RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw([int]$S) {
    # drawn 4x bigger and scaled down: smoother edges at every size
    $k = 4; $B = $S * $k
    $big = New-Object System.Drawing.Bitmap $B, $B
    $g = [System.Drawing.Graphics]::FromImage($big)
    $g.SmoothingMode = "AntiAlias"; $g.Clear([System.Drawing.Color]::Transparent)

    # tile: dark glass, rounded like Windows 11 app icons (a little fuller at tiny sizes)
    $inset = [single]($B * ($(if ($S -le 24) { 0.0 } else { 0.04 })))
    $side = [single]($B - 2 * $inset)
    $tile = RoundRect $inset $inset $side $side ([single]($side * 0.23))
    $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF -1, ($inset - 1)), (New-Object System.Drawing.PointF ($B + 1), ($inset + $side + 1)), ([System.Drawing.Color]::FromArgb(255, 48, 48, 60)), ([System.Drawing.Color]::FromArgb(255, 16, 16, 22))
    $g.FillPath($fill, $tile)
    # light catching the top of the glass
    # (one gradient over the whole tile: a shorter one would repeat further down)
    $sheen = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, ($inset - 1)), (New-Object System.Drawing.PointF 0, ($inset + $side + 1)), ([System.Drawing.Color]::White), ([System.Drawing.Color]::White)
    $blend = New-Object System.Drawing.Drawing2D.ColorBlend 3
    $blend.Colors = @([System.Drawing.Color]::FromArgb(46, 255, 255, 255), [System.Drawing.Color]::FromArgb(0, 255, 255, 255), [System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $blend.Positions = @([single]0, [single]0.55, [single]1)
    $sheen.InterpolationColors = $blend
    $g.FillPath($sheen, $tile)
    if ($S -ge 32) {
        $rim = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(40, 255, 255, 255)), ([single]($k * [Math]::Max(1, $S / 128)))
        $g.DrawPath($rim, $tile)
    }

    # the ring: track + orange arc (Claude) + green arc (Codex), same as the logo and the tray icon
    $w = [single]($B * ($(if ($S -le 24) { 0.15 } else { 0.115 })))
    $r = [single]($B * ($(if ($S -le 24) { 0.31 } else { 0.27 })))
    $c = [single]($B / 2)
    $rect = New-Object System.Drawing.RectangleF ($c - $r), ($c - $r), (2 * $r), (2 * $r)
    $track = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(60, 255, 255, 255)), $w
    $g.DrawEllipse($track, $rect)
    $a = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 217, 119, 87)), $w
    $a.StartCap = "Round"; $a.EndCap = "Round"
    $g.DrawArc($a, $rect, -90, 170)
    $b = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 16, 163, 127)), $w
    $b.StartCap = "Round"; $b.EndCap = "Round"
    $g.DrawArc($b, $rect, 110, 110)
    $g.Dispose()

    $small = New-Object System.Drawing.Bitmap $S, $S
    $g2 = [System.Drawing.Graphics]::FromImage($small)
    $g2.InterpolationMode = "HighQualityBicubic"; $g2.PixelOffsetMode = "HighQuality"; $g2.CompositingQuality = "HighQuality"
    $g2.DrawImage($big, 0, 0, $S, $S)
    $g2.Dispose(); $big.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $small.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($S -eq 256) { $small.Save((Join-Path $PSScriptRoot "Orbit-256.png")) }
    $small.Dispose()
    return , $ms.ToArray()
}

$images = foreach ($s in $sizes) { , (Draw $s) }
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $images[$i].Length
    $bw.Write([byte]($s % 256)); $bw.Write([byte]($s % 256)) # 256 is written as 0
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($img in $images) { $bw.Write($img) }
$bw.Dispose()
"ok: $out"
