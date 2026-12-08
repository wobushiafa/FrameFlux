# Windows ARM64 FFmpeg 9.0.1

The Dockerfile cross-compiles the same `arthenica/FFmpeg` revision used by
FrameFlux's FFmpeg 9.0.1 Android, Linux, and Windows x64/x86 assets:
`bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa` (`n9.0.1`). It builds the six FFmpeg
shared libraries directly using `llvm-mingw` 20261202 (UCRT,
`aarch64-w64-mingw32-clang`).

The build enables D3D11VA, DXVA2, Windows threads, and Schannel TLS for HTTPS,
with runtime CPU detection (NEON/DOTPROD/I8MM/PMULL/SVE/SME). It disables
`gfxcapture` (WinRT C++ filter) and external-library autodetection, and links
`libgcc`, `libstdc++`, and `libwinpthread` statically so the DLLs depend only
on Windows system DLLs (UCRT/Win32) and sibling FFmpeg DLLs. `--enable-version3`
makes these libraries LGPL-3.0-or-later without GPL or nonfree components.

From the repository root, with Docker available:

```sh
docker build -t frameflux-ffmpeg9-win-arm64 native/build/windows-arm64
mkdir -p .verify/windows-arm64-ffmpeg9/output
docker run --rm \
  -v "$(pwd)/.verify/windows-arm64-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-win-arm64 \
  sh -c 'cp -a /out/. /export/'
```

Optional cached `ffmpeg-source.tar.gz` and
`llvm-mingw-20261202-ucrt-ubuntu-22.04-x86_64.tar.xz` archives can be placed
alongside the Dockerfile in the build context. Copy the six DLLs from
`output/bin` to `native/artifacts/runtimes/win-arm64/native`.

The matching ABI family is avcodec/avformat 63, avutil 61, swscale 10,
swresample 7, and avfilter 12. Do not mix DLLs from different builds.
