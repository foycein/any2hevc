# any2hevc

Converts a whole video library to HEVC 10-bit MKV without supervision, and checks every new file before it replaces the original. Made for large Plex, Sonarr and Radarr libraries on local disks or a NAS.

Fork of [elremeithi/any2hevc](https://github.com/elremeithi/any2hevc). The original app is by [elremeithi](https://github.com/elremeithi); this version builds on it and reworks most of it.

![Dashboard](docs/dashboard.png)

## Features

- HEVC 10-bit in MKV. The quality is picked per file by a VMAF search on samples (target 95 by default).
- Uses whatever the PC has: NVIDIA NVENC, AMD AMF, Intel QSV, or x265 on the CPU.
- Keeps HDR10. Dolby Vision profile 5 is converted to HDR10 on the GPU; other Dolby Vision files keep their HDR10 base.
- Detects fake 4K (upscaled 1080p) from the pixels and stores it at its real resolution.
- Keeps the original-language audio only (dubs and commentary are removed) and shrinks big lossless tracks to E-AC-3.
- Subtitles in the languages you choose (English and Arabic by default): existing tracks are cleaned of ads and credits, picture subtitles (Blu-ray and DVD) are read by OCR, missing ones come from OpenSubtitles or a local translation model, and speech-to-text (whisper.cpp) is the last resort. Anime styling and signs are kept.
- Every new file is verified (structure, HDR data, A/V sync, frame counts, a quality check over the whole file) before a journaled swap that survives a crash or power cut.
- Files on a network share are processed from a local copy and checked with SHA-256 on the way back.
- Reads Sonarr, Radarr and Plex settings (read only), removes download leftovers, flags duplicates, and never renames or moves files.
- The AI (llama.cpp with a Qwen model) runs on your own PC. It is downloaded once and only loaded when needed.
- Dark dashboard, watch mode for new files, instant pause, tray icon.

## Build

Windows 10/11 and the .NET 8 SDK.

1. Download FFmpeg 8.1 (`ffmpeg-n8.1-latest-win64-gpl-8.1.zip` from [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds/releases)) and put `ffmpeg.exe` and `ffprobe.exe` in the `ffmpeg` folder.
2. Build a single exe with FFmpeg inside:

```powershell
dotnet publish any2hevc.csproj -c Release -o publish
```

Tests:

```powershell
$env:ANY2HEVC_FFMPEG_DIR = "$PWD\ffmpeg"
dotnet test Tests\any2hevc.Tests.csproj
```

`tools/make_test_clips.py` generates a small test library, and `tools/crash_tests.ps1` kills the app at risky moments to check that no file is lost.

## Credits

- [elremeithi](https://github.com/elremeithi) for the original any2hevc
- [FFmpeg](https://ffmpeg.org), [llama.cpp](https://github.com/ggml-org/llama.cpp), [whisper.cpp](https://github.com/ggml-org/whisper.cpp), [VMAF](https://github.com/Netflix/vmaf) and the Qwen models
