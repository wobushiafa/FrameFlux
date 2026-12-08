# FrameFlux FFmpeg Native Assets for Android

This package supplies FFmpeg 9.0.1's six shared libraries for all four Android
ABIs: `arm64-v8a` (`android-arm64`), `x86_64` (`android-x64`), `armeabi-v7a`
NEON (`android-arm`), and `x86` (`android-x86`). Consumers must target Android
API level 24 or later. All libraries were built with NDK 27.3.13750724.

Packing validates 16 KB ELF LOAD segment alignment for the 64-bit ABIs
(`arm64-v8a` and `x86_64`). The 32-bit ABIs (`armeabi-v7a` NEON and `x86`) use
standard 4 KB alignment.

The package intentionally excludes FFmpegKit and avdevice libraries that are
not in FrameFlux's direct dependency closure. These libraries also do not
depend on `libc++_shared.so`, which is excluded.

The native libraries are LGPL-3.0-or-later, separately from FrameFlux's MIT
license. The package includes the license texts, corresponding FFmpeg and
`cpu_features` sources, FFmpegKitNext build scripts, local patches and binary
build records. See `source-build/android/README.md` for reproduction instructions.
