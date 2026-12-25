# Linux x64 FFmpeg 9.0.1 构建说明

本构建基于 Ubuntu 16.04（glibc 2.23 基线，实际最高符号版本 **glibc 2.17**），使用 Clang 10 + NASM 2.16.03，并从源码构建 `libva 2.14.0`（`libva.so.2` / `libva-drm.so.2`，仅作编译链接依赖，不随包分发）搭配系统 `libdrm 2.4.91` 与 `GnuTLS 3.4.10`（`GNUTLS_3_4`），完整保留 VAAPI 硬件解码、DRM PRIME 导出与 HTTPS 输入。6 个共享库均采用 **LGPL-3.0-or-later** 许可，未启用 GPL 或 nonfree 组件。

源码提交与校验和与 Windows 构建一致。在具备 Docker 环境的仓库根目录执行：

```sh
docker build -t frameflux-ffmpeg9-linux-x64 native/build/linux
mkdir -p .verify/linux-ffmpeg9/output
docker run --rm -v "$(pwd)/.verify/linux-ffmpeg9/output:/export" \
  frameflux-ffmpeg9-linux-x64 sh -c 'cp -a /out/. /export/'
```

可选在临时构建上下文中将缓存的 `ffmpeg-source.tar.gz` 与 Dockerfile 放在一起（构建前会自动校验 SHA-256）。校验完成后，将 `output/lib` 中 6 个带主版本号的 SONAME 文件（解引用符号链接）复制到 `native/artifacts/runtimes/linux-x64/native`。

目标运行主机需要 glibc >= 2.17（Ubuntu 16.04+ / Debian 8+ / CentOS 7+ 等）、`libva.so.2`（Ubuntu 18.04+ 原生自带，16.04 需自行提供）、`libva-drm.so.2`、`libdrm.so.2`、`libgnutls.so.30`（`GNUTLS_3_4`），使用 VAAPI 时另需对应驱动与 `/dev/dri` 渲染节点访问权限。
