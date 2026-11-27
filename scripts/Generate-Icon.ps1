# Rebuild the Windows ICO from the same vector artwork used in the WPF header.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore,PresentationFramework,WindowsBase
$root = Split-Path $PSScriptRoot -Parent
$assets = Join-Path $root 'src/RoomLink.Desktop/Assets'
$dictionary = [System.Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $assets 'PrinterIcon.xaml')))
$drawing = $dictionary['PrinterIcon'].Drawing
$frames = @()
foreach ($size in @(16,20,24,32,40,48,64,128,256)) {
    $visual = New-Object System.Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.PushTransform((New-Object System.Windows.Media.ScaleTransform(($size/64.0),($size/64.0))))
    $context.DrawDrawing($drawing)
    $context.Pop(); $context.Close()
    $bitmap = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($size,$size,96,96,[System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $buffer = New-Object IO.MemoryStream
    $encoder.Save($buffer)
    $frames += @{ Size=$size; Bytes=$buffer.ToArray() }
    $buffer.Dispose()
}
$output = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter($output)
$writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($frame in $frames) {
    $dimension = if ($frame.Size -eq 256) { 0 } else { $frame.Size }
    $writer.Write([Byte]$dimension); $writer.Write([Byte]$dimension)
    $writer.Write([Byte]0); $writer.Write([Byte]0)
    $writer.Write([UInt16]1); $writer.Write([UInt16]32)
    $writer.Write([UInt32]$frame.Bytes.Length); $writer.Write([UInt32]$offset)
    $offset += $frame.Bytes.Length
}
foreach ($frame in $frames) { $writer.Write([Byte[]]$frame.Bytes) }
[IO.File]::WriteAllBytes((Join-Path $assets 'RoomLink.ico'), $output.ToArray())
$preview = Join-Path $root 'artifacts/RoomLink-printer-icon.png'
[IO.Directory]::CreateDirectory((Split-Path $preview -Parent)) | Out-Null
[IO.File]::WriteAllBytes($preview, $frames[-1].Bytes)
$writer.Dispose(); $output.Dispose()
Write-Host 'Printer icon generated at 16, 20, 24, 32, 40, 48, 64, 128 and 256 pixels.'
