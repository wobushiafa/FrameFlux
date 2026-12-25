# Linux x86 FFmpeg 9.0.1 构建说明

本构建基于 Ubuntu 16.04（i386 glibc 2.23 sysroot，实际最高符号版本 **glibc 2.17**）、Clang 10.0.0 与 NASM 2.16.03，并从源码构建 32 位 `libva 2.14.0`（`libva.so.2` / `libva-drm.so.2`，仅作编译链接依赖，不随包分发）搭配 32 位 `libdrm 2.4.91` 与 `GnuTLS 3.4.10`（`GNUTLS_3_4`），完整保留 VAAPI 硬件解码、DRM PRIME 导出与 HTTPS 输入。6 个共享库均为 **LGPL-3.0-or-later** 许可，未启用 GPL 或 nonfree 组件。

源码提交与校验和与 Linux x64 构建一致（`n9.0.1`，提交 `bf1b838f2ab88b4f8fd83443325c782ea0e0f7fa`）。在仓库根目录执行：

```sh
docker build -t frameflux-ffmpeg9-linux-x86 native/build/linux-x86
mkdir -p .verify/linux-x86-ffmpeg9/output
docker run --rm -v "$(pwd)/.verify/linux-x86-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-linux-x86 sh -c 'cp -a /out/. /export/'
```

校验完成后将 `output/lib` 中 6 个带主版本号的 SONAME 文件（解引用符号链接）复制到 `native/artifacts/runtimes/linux-x86/native`。目标运行主机需要 32 位 glibc >= 2.17、`libva.so.2`、`libva-drm.so.2`、`libdrm.so.2` 与 `libgnutls.so.30`（GnuTLS 3.4+）。
