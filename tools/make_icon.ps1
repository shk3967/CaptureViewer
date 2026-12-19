param([string]$Out, [string]$Preview)
# CaptureViewer 아이콘: 어두운 둥근 사각형 + 시안 캡처 모서리 + 재생 삼각형. 크기마다 따로 그린다(작은 크기는 선을 굵게).
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$bg = [System.Drawing.Color]::FromArgb(255, 0x16, 0x16, 0x1D)
$border = [System.Drawing.Color]::FromArgb(255, 0x3A, 0x3B, 0x42)
$cyan = [System.Drawing.Color]::FromArgb(255, 0x5B, 0xC9, 0xE6)
$cyanLight = [System.Drawing.Color]::FromArgb(255, 0x7D, 0xD9, 0xF0)

function RoundRect($x, $y, $w, $h, $r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); $p
}

$pngs = @()
foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $m = [Math]::Max(0.5, $s * 0.03)
    $bgPath = RoundRect $m $m ($s - 2 * $m) ($s - 2 * $m) ($s * 0.2)
    $g.FillPath((New-Object System.Drawing.SolidBrush $bg), $bgPath)
    if ($s -ge 32) { $g.DrawPath((New-Object System.Drawing.Pen $border, ([Math]::Max(1, $s / 64))), $bgPath) }

    # 캡처 모서리 (화면 네 귀퉁이)
    $lw = [Math]::Max(1.5, $s * ($(if ($s -le 24) { 0.11 } else { 0.07 })))
    $pen = New-Object System.Drawing.Pen $cyan, $lw
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $l = $s * 0.22; $t = $s * 0.27; $r = $s * 0.78; $b = $s * 0.73; $arm = $s * 0.16
    foreach ($c in @(@($l, $t, 1, 1), @($r, $t, -1, 1), @($r, $b, -1, -1), @($l, $b, 1, -1))) {
        $x = $c[0]; $y = $c[1]; $dx = $c[2]; $dy = $c[3]
        $pts = [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF ($x + $dx * $arm), $y), (New-Object System.Drawing.PointF $x, $y), (New-Object System.Drawing.PointF $x, ($y + $dy * $arm)))
        $g.DrawLines($pen, $pts)
    }
    # 재생 삼각형
    $cx = $s * 0.515; $cy = $s * 0.5; $tr = $s * 0.14
    $tri = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ($cx - $tr * 0.75), ($cy - $tr)),
        (New-Object System.Drawing.PointF ($cx + $tr), $cy),
        (New-Object System.Drawing.PointF ($cx - $tr * 0.75), ($cy + $tr)))
    $g.FillPolygon((New-Object System.Drawing.SolidBrush $cyanLight), $tri)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($s -eq 256 -and $Preview) { $bmp.Save($Preview) }
    $bmp.Dispose()
    $pngs += , @($s, $ms.ToArray())
}

# ICO (PNG 항목)
$fs = [System.IO.File]::Create($Out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $s = $p[0]; $data = $p[1]
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$data.Length); $w.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($p in $pngs) { $w.Write([byte[]]$p[1]) }
$w.Dispose(); $fs.Dispose()
"ico: $Out ($((Get-Item $Out).Length) bytes · $($pngs.Count) sizes)"
