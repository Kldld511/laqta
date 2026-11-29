# Makes the Microsoft Store / MSIX logo images from the 256 px frame of src/Laqta/Assets/icon.ico.
Add-Type -AssemblyName System.Drawing
$ico = Join-Path $PSScriptRoot "..\src\Laqta\Assets\icon.ico"
$out = Join-Path $PSScriptRoot "..\packaging\msix\Assets"
New-Item -ItemType Directory -Force $out | Out-Null

# The icon stores each size as a PNG; take the largest one.
$bytes = [System.IO.File]::ReadAllBytes($ico)
$count = [BitConverter]::ToUInt16($bytes, 4)
$best = $null
for ($i = 0; $i -lt $count; $i++) {
    $e = 6 + 16 * $i
    $size = if ($bytes[$e] -eq 0) { 256 } else { $bytes[$e] }
    if (-not $best -or $size -gt $best.Size) {
        $best = @{ Size = $size; Len = [BitConverter]::ToUInt32($bytes, $e + 8); Off = [BitConverter]::ToUInt32($bytes, $e + 12) }
    }
}
$ms = New-Object System.IO.MemoryStream (, $bytes[$best.Off..($best.Off + $best.Len - 1)])
$src = [System.Drawing.Image]::FromStream($ms)

function Logo($name, $w, $h, $pad) {
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = [int]([Math]::Min($w, $h) * (1 - 2 * $pad))
    $g.DrawImage($src, [int](($w - $s) / 2), [int](($h - $s) / 2), $s, $s)
    $bmp.Save((Join-Path $out $name), [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
}
Logo 'Square44x44Logo.png' 44 44 0
Logo 'Square44x44Logo.targetsize-256_altform-unplated.png' 256 256 0
Logo 'Square150x150Logo.png' 150 150 0.12
Logo 'Wide310x150Logo.png' 310 150 0.12
Logo 'StoreLogo.png' 50 50 0
"store assets written: $out"
