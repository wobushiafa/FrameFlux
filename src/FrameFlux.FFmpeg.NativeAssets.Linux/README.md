# FrameFlux FFmpeg Native Assets（Linux）

本包提供 `FrameFlux.FFmpeg` 与 `FrameFlux.WebRtc` 所需的 Linux x64、ARM64、x86 与 ARM32（`armhf`）原生 FFmpeg 共享库，请与托管 FrameFlux 包一同在最终应用中引用。**全部 4 个架构均基于 Ubuntu 16.04（glibc 2.23）工具链构建，最高仅依赖 glibc 2.17**。

本包包含同一套匹配的 **FFmpeg 9.0.1** ABI 家族：`avcodec 63`、`avformat 63`、`avutil 61`、`avfilter 12`、`swscale 10`、`swresample 7`。请勿单独替换其中某个共享库文件。

FrameFlux 直接调用随包导出的 FFmpeg 函数，无需额外原生适配库：
- **x64 / x86**：最高依赖 **glibc 2.17**，启用 VAAPI、libdrm 与 GnuTLS 3.4+，支持将硬解帧以 DRM PRIME DMA-BUF 导出并支持 HTTPS 流。目标主机需具备对应位数的 `libva.so.2`、`libva-drm.so.2`、`libdrm.so.2` 与 `libgnutls.so.30`（Ubuntu 18.04+ / Debian 10+ 原生提供）；使用 VAAPI 硬件解码时另需对应显卡 VAAPI 驱动及 `/dev/dri` 渲染节点访问权限（缺失时 `HardwarePreferred` / `Automatic` 自动回退软解）。
- **ARM64 / ARM32（`armhf`）**：纯软件解码构建（含运行时 NEON / VFP / CPU 特性检测），**最高仅依赖 glibc 2.17**，无 `libva` / `libdrm` / `libgnutls` 等外部动态依赖（仅依赖系统 `libc`、`libm` 与 `libpthread`）。

原生库采用 **LGPL-3.0-or-later** 许可（独立于 FrameFlux 托管包的 MIT 许可），包内 `source` 与 `source-build` 目录附带对应 FFmpeg 源码、许可文本、构建配方与构建记录。
