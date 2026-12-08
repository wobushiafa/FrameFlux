# Native runtime artifacts

Place one complete FFmpeg build for each runtime under the NuGet runtime layout below. FrameFlux loads `avutil`, `swscale`, `avcodec`, and `avformat` directly; no `frameflux_ffmpeg` adapter library is required.

```text
native/artifacts/runtimes/
  win-x64/native/
  win-x86/native/
  win-arm64/native/
    avcodec-63.dll
    avfilter-12.dll
    avformat-63.dll
    avutil-61.dll
    swresample-7.dll
    swscale-10.dll
  linux-x64/native/
  linux-arm64/native/
  linux-x86/native/
  linux-arm/native/
    libavcodec.so.63
    libavfilter.so.12
    libavformat.so.63
    libavutil.so.61
    libswresample.so.7
    libswscale.so.10
  android-arm64/native/
  android-x64/native/
  android-x86/native/
    libavcodec.so
    libavfilter.so
    libavformat.so
    libavutil.so
    libswresample.so
    libswscale.so
  android-arm/native/
    libavcodec_neon.so
    libavfilter_neon.so
    libavformat_neon.so
    libavutil_neon.so
    libswresample_neon.so
    libswscale_neon.so
```

All files in one runtime directory must use the same architecture and come from
the same FFmpeg 9.0.1 build. The published Android package contains `arm64-v8a`
and `x86_64` libraries with 16 KB ELF LOAD alignment, plus 32-bit `armeabi-v7a`
(NEON) and `x86` libraries with standard 4 KB alignment. FFmpegKit wrapper
libraries, `avdevice`, and `libc++_shared.so` are excluded. Linux packages
require glibc 2.35 or newer. Source and build records are included in each
native package.

Demo projects set `FrameFluxCopyNativeAssets=true`, so the current host RID is copied automatically. Other local projects can opt in or set the RID explicitly:

```powershell
dotnet build -p:FrameFluxCopyNativeAssets=true -p:FrameFluxNativeRuntimeIdentifier=win-x64
```

Android `.so` files are packaged into the APK under the matching ABI directory. The Android target maps `android-arm`, `android-arm64`, `android-x86`, and `android-x64` to `lib/armeabi-v7a`, `lib/arm64-v8a`, `lib/x86`, and `lib/x86_64`.
