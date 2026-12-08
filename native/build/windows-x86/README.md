# Windows x86 FFmpeg 9.0.1

The Dockerfile cross-compiles the same `arthenica/FFmpeg` revision used by
FrameFlux's FFmpeg 9.0.1 Android, Linux, and Windows x64 assets:
`bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa` (`n9.0.1`). It builds the six FFmpeg
shared libraries directly using MinGW-w64 i686 (`i686-w64-mingw32-gcc-posix`).

The build enables D3D11VA, DXVA2, Windows threads, and Schannel TLS for HTTPS.
It uses FFmpeg's built-in codecs and filters, disables external-library
autodetection, and does not enable GPL or nonfree components. `--enable-version3`
makes these libraries LGPL-3.0-or-later. Both `libgcc` and `libwinpthread` are
linked statically so the DLLs have no extra MinGW runtime DLL dependencies.

From the repository root, with Docker available:

```sh
docker build -t frameflux-ffmpeg9-win-x86 native/build/windows-x86
mkdir -p .verify/windows-x86-ffmpeg9/output
docker run --rm \
  -v "$(pwd)/.verify/windows-x86-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-win-x86 \
  sh -c 'cp -a /out/. /export/'
```

An optional cached `ffmpeg-source.tar.gz` (SHA-256:
`fb1931fd4eb29297ee1c1017a24f800c4d8fbea35b4f2aaeb28308a48a9149b4`) can be
placed alongside the Dockerfile in the build context. Copy the six DLLs from
`output/bin` to `native/artifacts/runtimes/win-x86/native`.

The matching ABI family is avcodec/avformat 63, avutil 61, swscale 10,
swresample 7, and avfilter 12. Do not mix DLLs from different builds.
