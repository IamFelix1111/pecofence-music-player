# SPDX-License-Identifier: LGPL-3.0-or-later
# Makes app.ico, the player's icon (what the fence's script dialog and Windows' media box show):
# a blue rounded square with a white note, in the sizes Windows uses. Run once; app.ico is kept.
param([string]$Out = (Join-Path $PSScriptRoot 'app.ico'))

Add-Type -AssemblyName System.Drawing

function New-Picture([int]$n) {
    $bitmap = New-Object Drawing.Bitmap $n, $n
    $g = [Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.Clear([Drawing.Color]::Transparent)

    $r = [int]($n * 0.24)
    $d = 2 * $r
    $square = New-Object Drawing.Drawing2D.GraphicsPath
    $square.AddArc(0, 0, $d, $d, 180, 90)
    $square.AddArc($n - $d - 1, 0, $d, $d, 270, 90)
    $square.AddArc($n - $d - 1, $n - $d - 1, $d, $d, 0, 90)
    $square.AddArc(0, $n - $d - 1, $d, $d, 90, 90)
    $square.CloseFigure()
    $blue = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 0, 120, 212))
    $g.FillPath($blue, $square)

    $font = New-Object Drawing.Font 'Segoe UI Symbol', ([single]($n * 0.66)), ([Drawing.FontStyle]::Regular), ([Drawing.GraphicsUnit]::Pixel)
    $format = New-Object Drawing.StringFormat
    $format.Alignment = [Drawing.StringAlignment]::Center
    $format.LineAlignment = [Drawing.StringAlignment]::Center
    $room = New-Object Drawing.RectangleF 0, ([single](-$n * 0.05)), $n, $n
    $g.DrawString([string][char]0x266B, $font, [Drawing.Brushes]::White, $room, $format)

    $stream = New-Object IO.MemoryStream
    $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bitmap.Dispose(); $stream.Dispose()
    return ,$stream.ToArray()
}

# An .ico file: a header, an entry a picture, then the pictures (PNG, which Windows reads since Vista).
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$pictures = @($sizes | ForEach-Object { ,(New-Picture $_) })
$file = New-Object IO.MemoryStream
$head = New-Object IO.BinaryWriter $file
$head.Write([uint16]0); $head.Write([uint16]1); $head.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $n = $sizes[$i]
    $side = [byte]$(if ($n -ge 256) { 0 } else { $n })     # 0 says 256
    $head.Write($side); $head.Write($side)
    $head.Write([byte]0); $head.Write([byte]0)
    $head.Write([uint16]1); $head.Write([uint16]32)
    $head.Write([uint32]$pictures[$i].Length); $head.Write([uint32]$offset)
    $offset += $pictures[$i].Length
}
foreach ($picture in $pictures) { $head.Write([byte[]]$picture) }
$head.Flush()
[IO.File]::WriteAllBytes($Out, $file.ToArray())
$head.Dispose()
Write-Output ("app.ico: " + (Get-Item $Out).Length + " bytes, sizes " + ($sizes -join ', '))
