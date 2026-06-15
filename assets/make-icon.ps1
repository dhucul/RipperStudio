# Generates the RipperStudioModern app icon: a blue->green gradient rounded tile
# with stacked "code lines", one of which is ripped out to the side (gold, lifted
# with a drop shadow) -- the code-extraction metaphor. Outputs
# src\RipperStudio.Wpf\app.ico (+ a 256px preview PNG for review).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

# Draw a pill-shaped "code line" in tile-fraction coordinates.
function Add-Pill($g, $brush, [float]$x0, [float]$x1, [float]$yc, [float]$hf, [int]$s) {
    $h = $hf * $s
    $x = $x0 * $s
    $w = ($x1 - $x0) * $s
    $y = $yc * $s - $h / 2
    $path = New-RoundRect $x $y $w $h ($h / 2)
    $g.FillPath($brush, $path)
    $path.Dispose()
}

# A bar with one jagged (torn) vertical edge and a flat opposite edge.
function New-TornBar([float]$x, [float]$y, [float]$w, [float]$h, [int]$teeth, [float]$td, [string]$torn) {
    $segs = 2 * $teeth
    $step = $h / $segs
    $pts = New-Object System.Collections.Generic.List[System.Drawing.PointF]
    if ($torn -eq 'left') {
        for ($j = 0; $j -le $segs; $j++) {                       # jagged left, top->bottom
            $xx = if ($j % 2 -eq 0) { $x } else { $x + $td }
            $pts.Add((New-Object System.Drawing.PointF([float]$xx, [float]($y + $j * $step))))
        }
        $pts.Add((New-Object System.Drawing.PointF([float]($x + $w), [float]($y + $h))))
        $pts.Add((New-Object System.Drawing.PointF([float]($x + $w), [float]$y)))
    }
    else {
        $pts.Add((New-Object System.Drawing.PointF([float]$x, [float]$y)))
        $pts.Add((New-Object System.Drawing.PointF([float]$x, [float]($y + $h))))
        for ($j = $segs; $j -ge 0; $j--) {                        # jagged right, bottom->top
            $xx = if ($j % 2 -eq 0) { $x + $w } else { $x + $w - $td }
            $pts.Add((New-Object System.Drawing.PointF([float]$xx, [float]($y + $j * $step))))
        }
    }
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddPolygon($pts.ToArray())
    return $path
}

function Add-TornBar($g, $brush, [float]$x0, [float]$x1, [float]$yc, [float]$hf, [string]$torn, [int]$s) {
    $h = $hf * $s
    $x = $x0 * $s
    $w = ($x1 - $x0) * $s
    $y = $yc * $s - $h / 2
    $p = New-TornBar $x $y $w $h 3 ($h * 0.55) $torn
    $g.FillPath($brush, $p)
    $p.Dispose()
}

function New-IconBitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # Gradient tile (blue -> green).
    $m = $s * 0.06
    $tile = New-RoundRect $m $m ($s - 2*$m) ($s - 2*$m) ($s * 0.22)
    $rect = New-Object System.Drawing.RectangleF(0, 0, $s, $s)
    $c1 = [System.Drawing.Color]::FromArgb(255, 14, 165, 233)   # sky blue
    $c2 = [System.Drawing.Color]::FromArgb(255, 22, 197, 94)    # emerald green
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, $c1, $c2, 45.0)
    $g.FillPath($brush, $tile)

    # Glossy top highlight.
    $hl = New-RoundRect $m $m ($s - 2*$m) ($s * 0.46) ($s * 0.22)
    $hlBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(36, 255, 255, 255))
    $g.FillPath($hlBrush, $hl)

    $white   = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(175, 255, 255, 255))
    $ghost   = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(34, 255, 255, 255))
    $shadow  = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(80, 0, 0, 0))
    $goldDim = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(225, 245, 158, 11)) # stub (amber)
    $gold    = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 250, 204, 21)) # ripped piece
    $lh = 0.085  # torn-line height
    $wh = 0.072  # intact-line height

    # Faint ghost of the original line, so the torn pieces clearly came from it.
    Add-Pill $g $ghost 0.27 0.66 0.44 $lh $s

    # Three intact code lines.
    Add-Pill $g $white 0.27 0.60 0.30 $wh $s
    Add-Pill $g $white 0.27 0.52 0.58 $wh $s
    Add-Pill $g $white 0.27 0.63 0.70 $wh $s

    # The ripped line, torn in two: a stub that stays (jagged right) and a piece
    # pulled away (jagged left), tilted up over a drop shadow as if peeled off.
    Add-TornBar $g $goldDim 0.27 0.42 0.44 $lh 'right' $s
    Add-Pill $g $shadow 0.515 0.745 0.475 ($lh + 0.01) $s

    $state = $g.Save()
    $cx = 0.62 * $s; $cy = 0.44 * $s
    $g.TranslateTransform($cx, $cy); $g.RotateTransform(-9.0); $g.TranslateTransform(-$cx, -$cy)
    Add-TornBar $g $gold 0.50 0.74 0.44 $lh 'left' $s
    $g.Restore($state)

    foreach ($b in @($white, $ghost, $shadow, $goldDim, $gold, $brush, $hlBrush)) { $b.Dispose() }
    $tile.Dispose(); $hl.Dispose(); $g.Dispose()
    return $bmp
}

$sizes = @(256, 128, 64, 48, 32, 24, 16)
$pngs = [System.Collections.Generic.List[byte[]]]::new()
$bmps = [System.Collections.Generic.List[object]]::new()
foreach ($sz in $sizes) {
    $bmp = New-IconBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs.Add($ms.ToArray())
    $bmps.Add($bmp)
    $ms.Dispose()
    Write-Output ("  {0,3}px -> {1} bytes" -f $sz, $pngs[$pngs.Count - 1].Length)
}

# Pack the PNGs into a multi-resolution .ico.
$fs = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)   # ICONDIR
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = $sizes[$i]; if ($dim -ge 256) { $dim = 0 }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
for ($i = 0; $i -lt $sizes.Count; $i++) { $bw.Write($pngs[$i]) }
$bw.Flush()

$outDir = (Resolve-Path (Join-Path $PSScriptRoot "..\src\RipperStudio.Wpf")).Path
$out = Join-Path $outDir "app.ico"
[System.IO.File]::WriteAllBytes($out, $fs.ToArray())
$bw.Dispose(); $fs.Dispose()

$bmps[0].Save((Join-Path $PSScriptRoot "icon-preview.png"), [System.Drawing.Imaging.ImageFormat]::Png)
foreach ($b in $bmps) { $b.Dispose() }
Write-Output "Wrote $out ($([System.IO.File]::ReadAllBytes($out).Length) bytes, $($sizes.Count) sizes)"
