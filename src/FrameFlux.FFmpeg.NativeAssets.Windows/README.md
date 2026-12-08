# FrameFlux FFmpeg Native Assets for Windows

This package supplies the Windows x64, x86, and ARM64 FFmpeg shared libraries
used by FrameFlux.FFmpeg. Reference it from the final application together with
the managed FrameFlux packages.

The package contains one matching FFmpeg 9.0.1 ABI family across all three
architectures: avcodec 63, avformat 63, avutil 61, swscale 10, swresample 7,
and avfilter 12. Do not replace individual DLLs with files from another FFmpeg
build.

All three Windows builds (`win-x64`, `win-x86`, and `win-arm64`) enable
D3D11VA, DXVA2, and Schannel TLS, use FFmpeg's built-in codecs and filters,
link their MinGW/LLVM runtimes statically with zero extra runtime DLL
dependencies, and are LGPL-3.0-or-later. Their pinned source revision and
Docker build instructions are included under `source-build/windows`,
`source-build/windows-x86`, and `source-build/windows-arm64`. The corresponding
FFmpeg source archive is included under `source`; the package also includes
full LGPL/GPL license texts and MinGW/llvm-mingw runtime notices.

Native FFmpeg and codec licensing is separate from the managed FrameFlux
source license. Review the upstream build configuration and redistribution
requirements before publishing an application.
