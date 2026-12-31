# SPDX-License-Identifier: MPL-2.0
# Windows PowerShell 7, STA. Render the same 34-unit mark used by the login window.
[CmdletBinding()]
param([string]$OutputPath = (Join-Path $PSScriptRoot '../src/FlintBox.ico'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$src = Join-Path $PSScriptRoot '../src'
$login = [xml](Get-Content -Raw -LiteralPath (Join-Path $src 'LoginWindow.xaml'))
$logo = $login.SelectSingleNode("//*[local-name()='Border' and @Width='34' and @Height='34']/*[local-name()='Path']")
if (!$logo) { throw 'Login mark not found' }
$path = [Windows.Media.Geometry]::Parse($logo.GetAttribute('Data'))
$ink = [Windows.Media.BrushConverter]::new().ConvertFromString($logo.GetAttribute('Fill'))
$theme = [xml](Get-Content -Raw -LiteralPath (Join-Path $src 'FlintTheme.xaml'))
$accent = $theme.SelectSingleNode("//*[local-name()='SolidColorBrush' and @*[local-name()='Key']='Flint.Accent']")
$bg = [Windows.Media.BrushConverter]::new().ConvertFromString($accent.GetAttribute('Color'))
$sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
$frames = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $drawing = $visual.RenderOpen()
    $drawing.PushTransform([Windows.Media.ScaleTransform]::new($size/34.0,$size/34.0))
    $drawing.DrawRoundedRectangle($bg,$null,[Windows.Rect]::new(0,0,34,34),10,10)
    $drawing.DrawGeometry($ink,$null,$path)
    $drawing.Pop()
    $drawing.Close()
    $image = [Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $image.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($image))
    $stream = [IO.MemoryStream]::new()
    try { $encoder.Save($stream); $frames.Add($stream.ToArray()) } finally { $stream.Dispose() }
}
$buffer = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($buffer)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i=0; $i -lt $sizes.Count; $i++) {
        $size = [byte]($sizes[$i] % 256)
        $writer.Write($size)
        $writer.Write($size)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frames[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $frames[$i].Length
    }
    foreach ($frame in $frames) { $writer.Write($frame) }
    $writer.Flush()
    [IO.File]::WriteAllBytes([IO.Path]::GetFullPath($OutputPath),$buffer.ToArray())
} finally { $writer.Dispose(); $buffer.Dispose() }
