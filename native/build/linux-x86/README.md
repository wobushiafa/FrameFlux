# Linux x86 FFmpeg 9.0.1

This build uses Ubuntu 22.04 with `gcc-multilib` and i386 multiarch development
packages so the 32-bit x86 Linux libraries require at most glibc 2.35, matching
the Linux x64 and ARM64 baseline. It enables VAAPI, libdrm, and GnuTLS for
hardware decoding, DRM PRIME export, and HTTPS input. The six libraries are
LGPL-3.0-or-later; GPL and nonfree components are not enabled.

The source revision and archive checksum match the Linux x64 build (`n9.0.1`,
commit `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`). From the repository root:

```sh
docker build -t frameflux-ffmpeg9-linux-x86 native/build/linux-x86
mkdir -p .verify/linux-x86-ffmpeg9/output
docker run --rm -v "$(pwd)/.verify/linux-x86-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-linux-x86 sh -c 'cp -a /out/. /export/'
```

Copy the six versioned SONAME files from `output/lib`, dereferencing symlinks,
to `native/artifacts/runtimes/linux-x86/native`.

Target machines need 32-bit glibc 2.35+, `libva` 2.14+, `libva-drm`, `libdrm`,
and GnuTLS 3.7.3+.
