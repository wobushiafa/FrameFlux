# Third-Party Notices

FrameFlux source and managed packages are MIT licensed. Native packages carry
separate third-party licenses; FrameFlux's MIT license does not replace them.
Managed dependency versions are recorded in Directory.Packages.props and the
NuGet dependency groups, including Avalonia, AwAUI, SIPSorcery, FFmpeg.AutoGen and NAudio.

## FFmpeg 9.0.1 native packages

All three native packages use FFmpeg n9.0.1 from arthenica/FFmpeg, commit
bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa. The configurations enable version3
without GPL or nonfree components. The six FFmpeg libraries are
LGPL-3.0-or-later. Each package includes the corresponding source archive,
LGPL and GPL texts, provenance, reproduction instructions and build records.
The GPL text is included because the LGPL incorporates GPL terms; it does
not mean these builds enable FFmpeg's GPL-only components.

- Windows x64/x86/ARM64: MinGW-w64 GCC (x64/x86) and llvm-mingw 20261202 UCRT
  Clang (ARM64), D3D11VA/DXVA2 and Schannel, with runtimes linked statically.
  MinGW-w64 and llvm-mingw notices are included. FFmpegKit and external codecs
  are not bundled.
- Linux x64: Ubuntu 16.04 (glibc 2.23 environment; highest required glibc
  symbol version is 2.17), Clang 10.0.0 + ld.lld, NASM 2.16.03, VAAPI
  (libva 2.14 / libva.so.2, libva-drm.so.2), libdrm 2.4.91 and GnuTLS 3.4.10
  (libgnutls.so.30). libva, libva-drm, libdrm and GnuTLS are dynamic system
  dependencies.
- Linux x86: Ubuntu 22.04, GCC 11.4, glibc 2.35 baseline, VAAPI, libdrm and
  GnuTLS. libva, libva-drm, libdrm and GnuTLS are dynamic system dependencies.
- Linux ARM64/ARM32 (`armhf`): software-decoding builds with highest required
  glibc symbol version 2.35 (ARM64 using GCC 15 and Debian 2.36-8cross1 sysroot;
  ARM32 using Ubuntu 22.04 `arm-linux-gnueabihf` GCC 11.4).
- Android arm64/x64/arm/x86: NDK 27.3.13750724, API 24, FFmpegKitNext 9.0.0
  build scripts at commit 5e51b2da4c3593c0f2f9b49f53eeb497d93e39d3 with the
  included local patch, static OpenSSL 3.5.7 (`--enable-openssl`) and Android
  system `libz.so` (`--enable-zlib`). Corresponding FFmpegKitNext scripts,
  cpu_features 0.11.0 source, and OpenSSL 3.5.7 source are included. Both the
  static ndk_compat component and OpenSSL 3.5.7 are Apache 2.0 licensed; their
  licenses are included. Packaged 64-bit ELF LOAD segments (`arm64-v8a` and
  `x86_64`) meet 16 KB alignment; 32-bit ABIs (`armeabi-v7a` NEON and `x86`)
  use standard 4 KB alignment.

See native/licenses/FFMPEG-SOURCE.txt, native/build, and the package's source
and source-build directories for exact configurations and checksums. Runtime
libraries remain shared so applications can replace them with compatible builds.
Application distributors must retain the relevant notices and meet the upstream
licenses' requirements for their distribution.

## Historical assets

The earlier Windows/Linux builds enabled GPL and version3 and must be treated
as GPLv3-or-later. They are replaced by the FFmpeg 9 packages described above.
FFmpegKit wrapper libraries and `libc++_shared.so` remain excluded from the
published Android package.
