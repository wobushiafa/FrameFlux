# Linux ARM32 (armhf) FFmpeg 9.0.1

This build uses Ubuntu 22.04 with `gcc-arm-linux-gnueabihf` so the 32-bit ARM
hard-float (`linux-arm`) libraries require at most glibc 2.35, matching the
Linux x64 and ARM64 baseline. It targets ARMv7-A hard-float with runtime CPU
detection (VFP/NEON/Thumb) and builds FFmpeg's software decoders without
external hardware-acceleration dependencies. The six libraries are
LGPL-3.0-or-later; GPL and nonfree components are not enabled.

The source revision and archive checksum match the other FFmpeg 9.0.1 assets
(`n9.0.1`, commit `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`). From the
repository root:

```sh
docker build -t frameflux-ffmpeg9-linux-arm native/build/linux-arm
mkdir -p .verify/linux-arm-ffmpeg9/output
docker run --rm -v "$(pwd)/.verify/linux-arm-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-linux-arm sh -c 'cp -a /out/. /export/'
```

Copy the six versioned SONAME files from `output/lib`, dereferencing symlinks,
to `native/artifacts/runtimes/linux-arm/native`.
