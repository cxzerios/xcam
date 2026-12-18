[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$FFmpegPath)
$ErrorActionPreference = 'Stop'
$samples = Join-Path (Split-Path -Parent $PSScriptRoot) 'XCam\DiagnosticSamples'
New-Item -ItemType Directory -Path $samples -Force | Out-Null
& $FFmpegPath -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=size=640x360:rate=1' -frames:v 1 -pix_fmt yuv420p -c:v libopenh264 -bsf:v h264_metadata=level=3 -f h264 (Join-Path $samples 'test.h264')
if ($LASTEXITCODE -ne 0) { throw 'H.264 sample generation failed.' }
& $FFmpegPath -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=size=640x360:rate=1' -frames:v 1 -pix_fmt yuv420p -c:v libkvazaar -kvazaar-params 'preset=ultrafast,gop=0' -f hevc (Join-Path $samples 'test.h265')
if ($LASTEXITCODE -ne 0) { throw 'H.265 sample generation failed.' }
