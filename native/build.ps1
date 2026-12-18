[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$ffmpeg = Join-Path $root 'vendor\ffmpeg'
if (-not (Test-Path -LiteralPath (Join-Path $ffmpeg 'include\libavcodec\avcodec.h'))) {
    throw 'FFmpeg development files are missing. See native/README.md.'
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $visualStudio) { throw 'Visual Studio C++ x64 tools are required to rebuild xcam_video.dll.' }
$devCommand = Join-Path $visualStudio 'Common7\Tools\VsDevCmd.bat'
$buildDirectory = Join-Path $root 'build'
New-Item -ItemType Directory -Force -Path $buildDirectory | Out-Null
$commands = @'
@echo off
call "@DEV@" -arch=x64 -host_arch=x64 >nul
if errorlevel 1 exit /b 1
cl /nologo /std:c++17 /EHsc /O2 /MT /W4 /LD /external:I"@FFMPEG@\include" /external:W0 "@ROOT@\xcam_video.cpp" "@ROOT@\xcam_media.cpp" /Fo"@BUILD@/" /link /OUT:"@BUILD@\xcam_video.dll" /IMPLIB:"@BUILD@\xcam_video.lib" /LIBPATH:"@FFMPEG@\lib" avcodec.lib avformat.lib avutil.lib swresample.lib d3d11.lib dxgi.lib d2d1.lib dwrite.lib user32.lib winmm.lib
exit /b %errorlevel%
'@
$commands = $commands.Replace('@DEV@', $devCommand).Replace('@FFMPEG@', $ffmpeg).Replace('@ROOT@', $root).Replace('@BUILD@', $buildDirectory)
$commandFile = Join-Path $buildDirectory 'compile.cmd'
[IO.File]::WriteAllText($commandFile, $commands, [Text.Encoding]::ASCII)
& $env:ComSpec /d /c $commandFile
if ($LASTEXITCODE -ne 0) { throw 'Native renderer compilation failed.' }
$destination = Join-Path (Split-Path -Parent $root) 'XCam\Native\win-x64'
New-Item -ItemType Directory -Force -Path $destination | Out-Null
Copy-Item -LiteralPath (Join-Path $buildDirectory 'xcam_video.dll') -Destination $destination -Force
Write-Output 'Native video renderer built.'
