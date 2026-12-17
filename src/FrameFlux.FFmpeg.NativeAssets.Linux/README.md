# FrameFlux FFmpeg Native Assets（Linux）

本包提供 `FrameFlux.FFmpeg` 所需的 Linux x64、ARM64、x86 与 ARM32（`armhf`）原生 FFmpeg 共享库，请与托管 FrameFlux 包一同在最终应用中引用。所有架构均要求宿主机 **glibc 2.35 或更高版本**。

本包包含同一套匹配的 **FFmpeg 9.0.1** ABI 家族：`avcodec 63`、`avformat 63`、`avutil 61`、`avfilter 12`、`swscale 10`、`swresample 7`。请勿单独替换其中某个共享库文件。

FrameFlux 直接调用随包导出的 FFmpeg 函数，无需额外原生适配库：
- **x64 / x86**：启用了 VAAPI、libdrm 与 GnuTLS，支持将硬解帧以 DRM PRIME 导出并支持 HTTPS 流。目标主机需具备 `libva`（>= 2.14）、`libva-drm`、`libdrm`、GnuTLS（>= 3.7.3）、可用 VAAPI 驱动以及 `/dev/dri` 渲染节点访问权限。
- **ARM64 / ARM32**：软件解码构建，无额外硬件加速库依赖，最低 glibc 符号基线为 2.35。

原生库采用 **LGPL-3.0-or-later** 许可（独立于 FrameFlux 托管包的 MIT 许可），包内 `source` 与 `source-build` 目录附带对应 FFmpeg 源码、许可文本、构建配方与构建记录。
