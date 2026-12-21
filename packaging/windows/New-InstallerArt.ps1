param([Parameter(Mandatory)][string]$Output, [Parameter(Mandatory)][string]$Brand)

# Draws the Windows Installer dialog artwork from the CPUSTATS brand mark: a side panel for the
# welcome and finish pages and a banner for the inner pages. Bitmaps are twice the dialog size so
# they stay sharp when Windows scales the installer.
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$mark = [Drawing.Image]::FromFile((Join-Path $Brand 'cpustats-dark.png'))

function New-Canvas([int]$w, [int]$h) {
    $bmp = New-Object Drawing.Bitmap $w, $h, ([Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'
    $g.TextRenderingHint = 'ClearTypeGridFit'; $g.PixelOffsetMode = 'HighQuality'
    [pscustomobject]@{ Bitmap = $bmp; G = $g }
}
function Hex([string]$v) { [Drawing.ColorTranslator]::FromHtml($v) }

# Dialog panel: 493x312 logical pixels, drawn at 2x.
$s = 2
$c = New-Canvas (493 * $s) (312 * $s)
$g = $c.G
$g.Clear((Hex '#FFFFFF'))
$panel = New-Object Drawing.Rectangle 0, 0, (164 * $s), (312 * $s)
$grad = New-Object Drawing.Drawing2D.LinearGradientBrush $panel, (Hex '#171D20'), (Hex '#2A3E42'), 60
$g.FillRectangle($grad, $panel)
$glow = New-Object Drawing.Drawing2D.GraphicsPath
$glow.AddEllipse((-60 * $s), (170 * $s), (230 * $s), (230 * $s))
$pg = New-Object Drawing.Drawing2D.PathGradientBrush $glow
$pg.CenterColor = [Drawing.Color]::FromArgb(70, (Hex '#85E6C3')); $pg.SurroundColors = @([Drawing.Color]::FromArgb(0, (Hex '#85E6C3')))
$g.SetClip($panel); $g.FillPath($pg, $glow); $g.ResetClip()
$g.DrawImage($mark, (28 * $s), (34 * $s), (84 * $s), (84 * $s))
$white = New-Object Drawing.SolidBrush (Hex '#F2F6F4'); $mint = New-Object Drawing.SolidBrush (Hex '#85E6C3')
$g.DrawString('CPUSTATS', (New-Object Drawing.Font 'Segoe UI Semibold', (17 * $s), ([Drawing.FontStyle]::Regular), ([Drawing.GraphicsUnit]::Pixel)), $white, (26 * $s), (130 * $s))
$small = New-Object Drawing.Font 'Segoe UI', (11 * $s), ([Drawing.FontStyle]::Regular), ([Drawing.GraphicsUnit]::Pixel)
$g.DrawString("Live PC stats on`nyour desktop and`nyour phone.", $small, $mint, (28 * $s), (164 * $s))
$edge = New-Object Drawing.SolidBrush (Hex '#85E6C3'); $g.FillRectangle($edge, (163 * $s), 0, (1 * $s), (312 * $s))
$c.Bitmap.Save((Join-Path $Output 'installer-dialog.bmp'), [Drawing.Imaging.ImageFormat]::Bmp)

# Banner: 493x58 logical pixels.
$c = New-Canvas (493 * $s) (58 * $s)
$g = $c.G
$band = New-Object Drawing.Rectangle 0, 0, (493 * $s), (58 * $s)
$g.FillRectangle((New-Object Drawing.Drawing2D.LinearGradientBrush $band, (Hex '#FFFFFF'), (Hex '#E4F1EC'), 0), $band)
$g.DrawImage($mark, (493 - 52) * $s, (9 * $s), (40 * $s), (40 * $s))
$g.FillRectangle((New-Object Drawing.SolidBrush (Hex '#3BA98A')), 0, (56 * $s), (493 * $s), (2 * $s))
$c.Bitmap.Save((Join-Path $Output 'installer-banner.bmp'), [Drawing.Imaging.ImageFormat]::Bmp)
$mark.Dispose()
