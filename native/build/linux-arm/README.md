# Linux ARM32（armhf）FFmpeg 9.0.1 构建说明

本构建基于 Ubuntu 22.04 与 `gcc-arm-linux-gnueabihf`，确保 32 位 ARM 硬浮点（`linux-arm`）共享库最高仅依赖 **glibc 2.35**，与 Linux x64 / ARM64 基线保持一致。面向 ARMv7-A 硬浮点并启用运行时 CPU 检测（VFP / NEON / Thumb），采用软件解码构建且无外部硬件加速依赖，6 个库均为 **LGPL-3.0-or-later** 许可（不含 GPL / nonfree）。

源码提交与其他 FFmpeg 9.0.1 资产一致（`n9.0.1`，提交 `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`）。在仓库根目录执行：

```sh
docker build -t frameflux-ffmpeg9-linux-arm native/build/linux-arm
mkdir -p .verify/linux-arm-ffmpeg9/output
docker run --rm -v "$(pwd)/.verify/linux-arm-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-linux-arm sh -c 'cp -a /out/. /export/'
```

校验完成后将 `output/lib` 中 6 个带主版本号的 SONAME 文件（解引用符号链接）复制到 `native/artifacts/runtimes/linux-arm/native`。
