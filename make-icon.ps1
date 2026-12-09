param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-TrackpadIconFrame([int]$Size) {
    $edge = $Size * 4
    $source = [Drawing.Bitmap]::new($edge, $edge, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $canvas = [Drawing.Graphics]::FromImage($source)
    $background = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(35, 62, 89))
    $border = [Drawing.Pen]::new([Drawing.Color]::FromArgb(130, 220, 210), 3)
    $ring = [Drawing.Pen]::new([Drawing.Color]::White, 3)
    try {
        $canvas.Clear([Drawing.Color]::Transparent)
        $canvas.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $scale = [single]($edge / 64)
        $canvas.ScaleTransform($scale, $scale)
        $canvas.FillRectangle($background, 3, 10, 58, 44)
        $canvas.DrawRectangle($border, 3, 10, 58, 44)
        $canvas.DrawEllipse($ring, 23, 21, 19, 19)
        $canvas.FillEllipse([Drawing.Brushes]::White, 29, 27, 7, 7)

        $frame = [Drawing.Bitmap]::new($Size, $Size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $resize = [Drawing.Graphics]::FromImage($frame)
        try {
            $resize.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
            $resize.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $resize.DrawImage($source, [Drawing.Rectangle]::new(0, 0, $Size, $Size))
        } finally { $resize.Dispose() }
        return $frame
    } finally {
        $ring.Dispose()
        $border.Dispose()
        $background.Dispose()
        $canvas.Dispose()
        $source.Dispose()
    }
}

function Write-IconBitmap([IO.BinaryWriter]$Writer, [Drawing.Bitmap]$Bitmap) {
    $size = $Bitmap.Width
    $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
    $Writer.Write([int]40) # BITMAPINFOHEADER containing XOR and AND images.
    $Writer.Write([int]$size)
    $Writer.Write([int]($size * 2))
    $Writer.Write([uint16]1)
    $Writer.Write([uint16]32)
    $Writer.Write([int]0)
    $Writer.Write([int](($size * 4 + $maskStride) * $size))
    for ($i = 0; $i -lt 4; $i++) { $Writer.Write([int]0) }

    $row = [byte[]]::new($size * 4)
    $mask = [byte[]]::new($maskStride * $size)
    $rect = [Drawing.Rectangle]::new(0, 0, $size, $size)
    $pixels = $Bitmap.LockBits($rect, [Drawing.Imaging.ImageLockMode]::ReadOnly,
        [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        for ($y = $size - 1; $y -ge 0; $y--) {
            $address = [IntPtr]::Add($pixels.Scan0, $y * $pixels.Stride)
            [Runtime.InteropServices.Marshal]::Copy($address, $row, 0, $row.Length)
            $Writer.Write($row)
            $maskOffset = ($size - 1 - $y) * $maskStride
            for ($x = 0; $x -lt $size; $x++) {
                if ($row[$x * 4 + 3] -ne 0) { continue }
                $index = $maskOffset + [int][Math]::Floor($x / 8.0)
                $mask[$index] = $mask[$index] -bor (0x80 -shr ($x % 8))
            }
        }
    } finally { $Bitmap.UnlockBits($pixels) }
    $Writer.Write($mask)
}

$frames = foreach ($size in @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)) {
    $frame = New-TrackpadIconFrame $size
    $stream = [IO.MemoryStream]::new()
    $writer = [IO.BinaryWriter]::new($stream)
    try {
        if ($size -eq 256) { $frame.Save($stream, [Drawing.Imaging.ImageFormat]::Png) }
        else { Write-IconBitmap $writer $frame }
        [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
    } finally { $writer.Dispose(); $frame.Dispose() }
}

$output = [IO.BinaryWriter]::new([IO.File]::Create($Path))
try {
    $output.Write([uint16]0)
    $output.Write([uint16]1)
    $output.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $dimension = [byte]($frame.Size % 256)
        $output.Write($dimension)
        $output.Write($dimension)
        $output.Write([uint16]0)
        $output.Write([uint16]1)
        $output.Write([uint16]32)
        $output.Write([int]$frame.Bytes.Length)
        $output.Write([int]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $output.Write([byte[]]$frame.Bytes) }
} finally { $output.Dispose() }
