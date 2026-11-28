# Gera Assets\ScreenCast.ico: quadrado arredondado com o gradiente da app (#7C5CFF → #00C2FF),
# um monitor com as ondas de "transmitir". Vários tamanhos (16–256), em PNG dentro do .ico.
# Uso: powershell -NoProfile -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path $PSScriptRoot -Parent
$out  = Join-Path $root 'Assets\ScreenCast.ico'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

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

function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    # fundo: quadrado arredondado com gradiente diagonal
    $m = [single]($s * 0.04)
    $bg = New-RoundRect $m $m ($s - 2 * $m) ($s - 2 * $m) ([single]($s * 0.22))
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $s, $s),
        [System.Drawing.Color]::FromArgb(255, 0x7C, 0x5C, 0xFF), [System.Drawing.Color]::FromArgb(255, 0x00, 0xC2, 0xFF))
    $g.FillPath($grad, $bg)

    # brilho suave no topo
    $shine = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, -1), (New-Object System.Drawing.PointF 0, ($s + 1)),
        [System.Drawing.Color]::FromArgb(55, 255, 255, 255), [System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.FillPath($shine, $bg)

    $white = [System.Drawing.Color]::White
    $wb = New-Object System.Drawing.SolidBrush $white
    $pw = [single][Math]::Max(1.6, $s * 0.06)
    $pen = New-Object System.Drawing.Pen $white, $pw
    $pen.LineJoin = 'Round'; $pen.StartCap = 'Round'; $pen.EndCap = 'Round'

    if ($s -ge 32) {
        # ecrã (contorno) com o canto inferior esquerdo aberto para as ondas, + pé do monitor
        $l = $s * 0.20; $t = $s * 0.22; $r = $s * 0.80; $b = $s * 0.64; $cr = $s * 0.06
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $p.AddLine([single]$l, [single]($t + $s * 0.20), [single]$l, [single]($t + $cr))
        $p.AddArc([single]$l, [single]$t, [single]($cr * 2), [single]($cr * 2), 180, 90)
        $p.AddArc([single]($r - $cr * 2), [single]$t, [single]($cr * 2), [single]($cr * 2), 270, 90)
        $p.AddArc([single]($r - $cr * 2), [single]($b - $cr * 2), [single]($cr * 2), [single]($cr * 2), 0, 90)
        $p.AddLine([single]($r - $cr), [single]$b, [single]($l + $s * 0.24), [single]$b)
        $g.DrawPath($pen, $p)
        $g.DrawLine($pen, [single]($s * 0.40), [single]($s * 0.78), [single]($s * 0.60), [single]($s * 0.78))
        # ondas "cast" a sair do canto inferior esquerdo
        $ox = $l; $oy = $b
        $g.FillEllipse($wb, [single]($ox - $s * 0.035), [single]($oy - $s * 0.035), [single]($s * 0.07), [single]($s * 0.07))
        foreach ($k in 1, 2) {
            $rad = $s * (0.08 + 0.075 * $k)
            $g.DrawArc($pen, [single]($ox - $rad), [single]($oy - $rad), [single]($rad * 2), [single]($rad * 2), 270, 90)
        }
    }
    else {
        # tamanhos pequenos: só as ondas "cast", grandes e legíveis
        $ox = $s * 0.30; $oy = $s * 0.70
        $g.FillEllipse($wb, [single]($ox - $s * 0.07), [single]($oy - $s * 0.07), [single]($s * 0.14), [single]($s * 0.14))
        $pen.Width = [single]($s * 0.09)
        foreach ($k in 1, 2) {
            $rad = $s * (0.08 + 0.17 * $k)
            $g.DrawArc($pen, [single]($ox - $rad), [single]($oy - $rad), [single]($rad * 2), [single]($rad * 2), 270, 90)
        }
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) { , (New-IconPng $s) }

# formato ICO: cabeçalho + diretório + imagens PNG
$fs = [System.IO.File]::Create($out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$len); $w.Write([UInt32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Dispose()

# pré-visualização (256 px) para ver o resultado
[System.IO.File]::WriteAllBytes((Join-Path $root 'Assets\ScreenCast-256.png'), $pngs[-1])
Write-Host "Ícone criado: $out"
