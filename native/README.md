# Native video adapter

`xcam_video.dll` is a small C ABI around FFmpeg libavcodec and Direct3D 11. WPF owns a child HWND; one background worker owns a renderer, decoder and swap chain. Compressed packets are copied into FFmpeg-owned padded buffers. D3D11VA decodes into GPU surfaces and the D3D11 video processor converts/scales directly into the swap-chain backbuffer, preserving aspect ratio. Video frames do not pass through a WPF bitmap.

`xcv_create`, `xcv_push`, `xcv_set_view`, `xcv_error` and `xcv_destroy` form the application API. `xcv_set_view(renderer, zoom, centerX, centerY)` takes finite doubles: zoom is bounded to 1–8 and normalized image centers to 0–1, with further aspect-fit bounds applied during presentation. It updates GPU video-processor source/destination rectangles while preserving aspect ratio. The WPF input thread publishes an immutable latest view; the existing video worker applies it before pushing a packet, so renderer operations stay on one thread and gestures cannot backlog in a work queue. `xcv_test_pattern` exercises the video processor and captures diagnostic-only pixels; `xcv_test_pixel` samples that diagnostic readback. Live presentation never reads video back to CPU memory. Calls on a renderer must be serialized by its owner; destroy it only after the worker exits. `VideoStatistics` contains two int32 dimensions and a uint64 decoded-frame counter.

`xcam_media.cpp` adds `xcr_open/push/close` for Matroska recordings, `xcr_probe` for local diagnostic verification, and `xca_create/push/destroy` for audio. Recording preserves compressed H.264/H.265 packets and recognized camera audio without re-encoding. The opening keyframe supplies Annex-B parameter sets. A worker owns each native recorder/audio decoder and serializes calls; closing the stream finalizes the recording. Audio decoding supports G.711 A-law/mu-law, PCM and Opus, resamples to 48 kHz mono PCM and uses Windows waveOut with a bounded queue. Diagnostics pass `play=0` to decode without opening speakers.

The media adapter additionally links the replaceable `avformat-62.dll` and `swresample-6.dll`, plus Windows `winmm`. Keep all four supplied FFmpeg DLLs beside the application.

## Rebuild

Install Visual Studio C++ x64 tools and a Windows SDK. Development headers/import libraries are provided under `vendor/ffmpeg`; they are not needed for normal WPF builds. To fetch them again:

```powershell
.\native\fetch-dependencies.ps1
.\native\build.ps1
dotnet build XCam.sln
.\scripts\test.ps1
```

The script discovers the C++ toolchain with vswhere and copies the resulting DLL into `XCam/Native/win-x64`. Rebuild WPF afterwards to copy it to the app output. The adapter uses a static MSVC runtime and dynamically linked FFmpeg. Keep the original FFmpeg DLLs alongside the app.

The adapter reports an error if GPU video decoding is unavailable; there is no software fallback in this first milestone. Run the self-test in a normal Windows desktop session with the intended GPU driver.
