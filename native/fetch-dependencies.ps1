[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$destination = Join-Path $PSScriptRoot 'vendor\ffmpeg'
if (Test-Path -LiteralPath (Join-Path $destination 'include\libavcodec\avcodec.h')) { Write-Output 'FFmpeg development files are already present.'; return }
$vendorDirectory = Join-Path $PSScriptRoot 'vendor'
New-Item -ItemType Directory -Path $vendorDirectory -Force | Out-Null
$asset = 'ffmpeg-n8.1.2-34-g9b6c8969e0-win64-lgpl-shared-8.1.zip'
$archive = Join-Path $vendorDirectory $asset
if (-not (Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest -Uri ('https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-07-31-14-10/' + $asset) -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne 'C222A490DDE4E7059F45495DEEF6BFB98DBCACC2B43DF5B607546252037AA95C') { throw 'FFmpeg archive checksum mismatch.' }
$extraction = Join-Path $vendorDirectory 'ffmpeg-package'
Expand-Archive -LiteralPath $archive -DestinationPath $extraction -Force
$package = Join-Path $extraction ([IO.Path]::GetFileNameWithoutExtension($asset))
New-Item -ItemType Directory -Path $destination -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $package 'include'),(Join-Path $package 'lib') -Destination $destination -Recurse -Force
Write-Output 'FFmpeg development files are ready.'
