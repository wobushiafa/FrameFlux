# FrameFlux FFmpeg Native Assets for Linux

This package supplies the Linux x64, ARM64, x86, and ARM32 (`armhf`) FFmpeg
shared libraries used by FrameFlux.FFmpeg. Reference it from the final
application together with the managed FrameFlux packages. All architectures
require glibc 2.35 or newer.

The package contains one matching FFmpeg 9.0.1 ABI family: avcodec 63,
avformat 63, avutil 61, avfilter 12, swscale 10, and swresample 7. Do not
replace individual shared libraries with files from another FFmpeg build.

FrameFlux calls the packaged FFmpeg exports directly; no additional adapter
library is required. The x64 and x86 builds enable VAAPI, libdrm, and GnuTLS so
hardware frames can be exported as DRM PRIME and HTTPS streams are supported.
Target x64/x86 machines need libva, libva-drm, and libdrm runtimes (`libva`
2.14+, `libdrm`, and GnuTLS 3.7.3+), a working VAAPI driver, and access to a
DRM render node, normally under `/dev/dri`. The ARM64 and ARM32 builds provide
software decoding with no external hardware-acceleration dependencies; their
highest required glibc symbol version is 2.35.

The native libraries are LGPL-3.0-or-later, separately from FrameFlux's MIT
license. The package includes corresponding FFmpeg source, LGPL/GPL license
texts, build recipes and records under `source` and `source-build`.
