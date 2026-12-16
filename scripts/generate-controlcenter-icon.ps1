<#
.SYNOPSIS
    Rebuilds the Control Center ICO and PNG previews from Assets/PanelOS.svg.
.DESCRIPTION
    Requires Windows PowerShell 5.1 (STA) and built-in WPF, no external packages.
    The deliberately small SVG renderer supports this master's rectangles,
    diagonal gradient and matrix group only; unsupported artwork fails loudly.
    Output is deterministic on the same Windows/WPF renderer. No timestamps.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$root = Split-Path -Parent $PSScriptRoot
$assetPath = Join-Path $root 'windows/PanelOS.ControlCenter/Assets'
$previewPath = Join-Path $root 'build/branding'
[void][IO.Directory]::CreateDirectory($previewPath)
[xml]$svg = [IO.File]::ReadAllText((Join-Path $assetPath 'PanelOS.svg'))
$culture = [Globalization.CultureInfo]::InvariantCulture
function Number([string]$value) { [double]::Parse($value, $culture) }
function Brush([string]$color) {
    [Windows.Media.BrushConverter]::new().ConvertFromInvariantString($color)
}

$gradient = [Windows.Media.LinearGradientBrush]::new()
$gradient.StartPoint = [Windows.Point]::new(0, 0)
$gradient.EndPoint = [Windows.Point]::new(1, 1)
foreach ($stop in $svg.svg.defs.linearGradient.stop) {
    $gradient.GradientStops.Add([Windows.Media.GradientStop]::new(
        [Windows.Media.ColorConverter]::ConvertFromString($stop.'stop-color'),
        (Number $stop.offset)))
}

function Draw-Rect($context, $node) {
    $fill = if ($node.fill -eq 'url(#background)') { $gradient } else { Brush $node.fill }
    $pen = if ($node.stroke) {
        [Windows.Media.Pen]::new((Brush $node.stroke), (Number $node.'stroke-width'))
    } else { $null }
    $context.DrawRoundedRectangle($fill, $pen,
        [Windows.Rect]::new((Number $node.x), (Number $node.y),
            (Number $node.width), (Number $node.height)),
        (Number $node.rx), (Number $node.rx))
}

function Render-Icon([int]$size) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $context = $visual.RenderOpen()
    $context.PushTransform([Windows.Media.ScaleTransform]::new($size / 108.0, $size / 108.0))
    Draw-Rect $context $svg.svg.rect
    $context.Pop()
    if ($size -le 20) {
        # Optical masters: one-pixel outline centered on half-pixels, four
        # solid keys aligned to whole pixels. Palette still comes from SVG.
        $frame = $svg.svg.g.rect[0]
        $pen = [Windows.Media.Pen]::new((Brush $frame.stroke), 1)
        if ($size -eq 16) {
            $rect = [Windows.Rect]::new(2.5, 3.5, 11, 9)
            $xs = @(4, 9); $ys = @(5, 9); $kw = 3; $kh = 2
        } else {
            $rect = [Windows.Rect]::new(3.5, 4.5, 13, 11)
            $xs = @(5, 11); $ys = @(6, 11); $kw = 4; $kh = 3
        }
        $context.DrawRoundedRectangle((Brush $frame.fill), $pen, $rect, 1.5, 1.5)
        for ($row = 0; $row -lt 2; $row++) {
            for ($col = 0; $col -lt 2; $col++) {
                $key = $svg.svg.g.rect[1 + $row * 2 + $col]
                $context.DrawRectangle((Brush $key.fill), $null,
                    [Windows.Rect]::new($xs[$col], $ys[$row], $kw, $kh))
            }
        }
    } else {
        $context.PushTransform([Windows.Media.ScaleTransform]::new($size / 108.0, $size / 108.0))
        $values = $svg.svg.g.transform.Replace('matrix(', '').Replace(')', '').Split(' ')
        $matrix = [Windows.Media.Matrix]::new(
            (Number $values[0]), (Number $values[1]), (Number $values[2]),
            (Number $values[3]), (Number $values[4]), (Number $values[5]))
        $context.PushTransform([Windows.Media.MatrixTransform]::new($matrix))
        foreach ($node in $svg.svg.g.ChildNodes) {
            if ($node.LocalName -ne 'rect') { throw "Unsupported SVG node: $($node.LocalName)" }
            Draw-Rect $context $node
        }
        $context.Pop(); $context.Pop()
    }
    $context.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new(
        $size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    return $bitmap
}

function Png-Bytes($bitmap) {
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try { $encoder.Save($stream); return ,$stream.ToArray() } finally { $stream.Dispose() }
}

function Dib-Bytes($bitmap, [int]$size) {
    $converted = [Windows.Media.Imaging.FormatConvertedBitmap]::new(
        $bitmap, [Windows.Media.PixelFormats]::Bgra32, $null, 0)
    $pixels = [byte[]]::new($size * $size * 4)
    $converted.CopyPixels($pixels, $size * 4, 0)
    $stream = [IO.MemoryStream]::new()
    $writer = [IO.BinaryWriter]::new($stream)
    try {
        $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
        $writer.Write([int]40); $writer.Write([int]$size); $writer.Write([int]($size * 2))
        $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([int]0)
        $writer.Write([int]($pixels.Length + $maskStride * $size))
        1..4 | ForEach-Object { $writer.Write([int]0) }
        for ($y = $size - 1; $y -ge 0; $y--) {
            $writer.Write($pixels, $y * $size * 4, $size * 4)
        }
        # AND mask retains transparent corners for older icon consumers.
        for ($y = $size - 1; $y -ge 0; $y--) {
            $mask = [byte[]]::new($maskStride)
            for ($x = 0; $x -lt $size; $x++) {
                if ($pixels[($y * $size + $x) * 4 + 3] -eq 0) {
                    $index = [int][Math]::Floor($x / 8.0)
                    $mask[$index] = $mask[$index] -bor (128 -shr ($x % 8))
                }
            }
            $writer.Write($mask)
        }
        return ,$stream.ToArray()
    } finally { $writer.Dispose(); $stream.Dispose() }
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 256)
$images = @()
foreach ($size in $sizes) {
    $bitmap = Render-Icon $size
    $png = Png-Bytes $bitmap
    [IO.File]::WriteAllBytes((Join-Path $previewPath "windows-icon-preview-$size.png"), $png)
    $images += ,$(if ($size -eq 256) { $png } else { Dib-Bytes $bitmap $size })
}
$stream = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($stream)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dimension = [byte]($sizes[$i] % 256)
        $writer.Write($dimension); $writer.Write($dimension)
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([int]$images[$i].Length); $writer.Write([int]$offset)
        $offset += $images[$i].Length
    }
    foreach ($image in $images) { $writer.Write([byte[]]$image) }
    [IO.File]::WriteAllBytes((Join-Path $assetPath 'PanelOS.ico'), $stream.ToArray())
} finally { $writer.Dispose(); $stream.Dispose() }
Write-Host "Generated PanelOS.ico: $($sizes -join ', ') px; PNG previews: build/branding/windows-icon-preview-*.png"
Get-FileHash (Join-Path $assetPath 'PanelOS.ico') -Algorithm SHA256
