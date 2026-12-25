# Builds dist\LaqtaSetup.exe: one self-contained exe (no .NET install needed) that carries FFmpeg inside,
# so installing Laqta downloads nothing. The same exe is the installer (named ...Setup.exe) and the app.
#   .\tools\make-setup.ps1 -Ffmpeg "C:\path\to\ffmpeg.exe"
# Without -Ffmpeg it reuses packaging\ffmpeg\ffmpeg.exe.gz from an earlier run.
param([string]$Ffmpeg = "")
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$gz = Join-Path $repo "packaging\ffmpeg\ffmpeg.exe.gz"

if ($Ffmpeg) {
    $version = (& $Ffmpeg -hide_banner -version | Select-Object -First 1)
    if ($LASTEXITCODE -ne 0) { throw "$Ffmpeg does not run" }
    New-Item -ItemType Directory -Force (Split-Path $gz) | Out-Null
    $in = [IO.File]::OpenRead($Ffmpeg)
    $out = [IO.File]::Create($gz)
    $zip = New-Object IO.Compression.GZipStream -ArgumentList $out, ([IO.Compression.CompressionLevel]::Optimal)
    try { $in.CopyTo($zip) } finally { $zip.Dispose(); $in.Dispose() }
    Set-Content (Join-Path (Split-Path $gz) "VERSION.txt") $version -Encoding utf8
    "FFmpeg packed: $version ({0:N1} MB)" -f ((Get-Item $gz).Length / 1MB)
}
if ((Get-Content (Join-Path $repo 'src\Laqta\Core\Publisher.cs') -Raw) -match '@PUBLIC-KEY@') { Write-Warning 'Publisher.cs has no public key yet: this build would refuse every update. Do not release it.' }
if (-not (Test-Path $gz)) { throw "No FFmpeg to carry: run with -Ffmpeg <path to ffmpeg.exe>" }

dotnet publish (Join-Path $repo "src\Laqta") -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o (Join-Path $repo "dist\Laqta") | Select-String ' error |Laqta ->'
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$setup = Join-Path $repo "dist\LaqtaSetup.exe"
Copy-Item (Join-Path $repo "dist\Laqta\Laqta.exe") $setup -Force
"setup written: $setup ({0:N1} MB)" -f ((Get-Item $setup).Length / 1MB)
