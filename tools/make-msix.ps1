# Builds dist\Laqta.msix for the Microsoft Store. The Store signs it on upload, so no certificate is needed.
# The identity values are shown in Partner Center under Product management > Product identity:
#   .\tools\make-msix.ps1 -IdentityName "12345Name.Laqta" -Publisher "CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX" -PublisherDisplayName "Your name"
param(
    [string]$IdentityName = "Laqta.Placeholder",
    [string]$Publisher = "CN=Laqta",
    [string]$PublisherDisplayName = "Laqta",
    [string]$DisplayName = "Laqta",
    [string]$Version = "1.0.0.0"
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$layout = Join-Path $repo "dist\msix-layout"
$out = Join-Path $repo "dist\Laqta.msix"

$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter makeappx.exe -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $makeappx) { throw "makeappx.exe not found: install the Windows SDK" }

# The app as one self-contained exe (no .NET install needed on the user's PC).
dotnet publish (Join-Path $repo "src\Laqta") -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o (Join-Path $repo "dist\Laqta") | Select-String ' error |Laqta ->'

if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $layout "Assets") | Out-Null
Copy-Item (Join-Path $repo "dist\Laqta\Laqta.exe") $layout
Copy-Item (Join-Path $repo "packaging\msix\Assets\*.png") (Join-Path $layout "Assets")

$manifest = Get-Content (Join-Path $repo "packaging\msix\AppxManifest.template.xml") -Raw
$manifest = $manifest.Replace('{IDENTITY_NAME}', $IdentityName).Replace('{PUBLISHER}', $Publisher).
    Replace('{PUBLISHER_DISPLAY_NAME}', $PublisherDisplayName).Replace('{DISPLAY_NAME}', $DisplayName).Replace('{VERSION}', $Version)
[IO.File]::WriteAllText((Join-Path $layout "AppxManifest.xml"), $manifest, (New-Object Text.UTF8Encoding $false))

& $makeappx.FullName pack /d $layout /p $out /o
if ($LASTEXITCODE -ne 0) { throw "makeappx failed ($LASTEXITCODE)" }
"msix written: $out ({0:N1} MB)" -f ((Get-Item $out).Length / 1MB)
