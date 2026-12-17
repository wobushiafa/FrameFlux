# Linux x86 FFmpeg 9.0.1 构建说明

本构建基于 Ubuntu 22.04、`gcc-multilib` 与 i386 多架构开发包，确保 32 位 Linux x86 共享库最高仅依赖 **glibc 2.35**，并启用 VAAPI、libdrm 与 GnuTLS 以支持硬件解码、DRM PRIME 导出与 HTTPS 输入。6 个共享库均为 **LGPL-3.0-or-later** 许可，未启用 GPL 或 nonfree 组件。

源码提交与校验和与 Linux x64 构建一致（`n9.0.1`，提交 `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`）。在仓库根目录执行：

```sh
docker build -t frameflux-ffmpeg9-linux-x86 native/build/linux-x86
mkdir -p .verify/linux-x86-ffmpeg9/output
docker run --rm -v "$(pwd)/.verify/linux-x86-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-linux-x86 sh -c 'cp -a /out/. /export/'
```

校验完成后将 `output/lib` 中 6 个带主版本号的 SONAME 文件（解引用符号链接）复制到 `native/artifacts/runtimes/linux-x86/native`。目标运行主机需要 32 位 glibc >= 2.35、`libva` >= 2.14、`libva-drm`、`libdrm` 与 GnuTLS >= 3.7.3。
