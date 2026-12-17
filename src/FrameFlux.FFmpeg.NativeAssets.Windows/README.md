# FrameFlux FFmpeg Native Assets（Windows）

本包提供 `FrameFlux.FFmpeg` 所需的 Windows x64、x86 与 ARM64 原生 FFmpeg 共享库，请与托管 FrameFlux 包一同在最终应用中引用。

三种架构均包含同一套匹配的 **FFmpeg 9.0.1** ABI 家族：`avcodec 63`、`avformat 63`、`avutil 61`、`swscale 10`、`swresample 7`、`avfilter 12`。请勿将其中的单个 DLL 替换为其他 FFmpeg 构建版本。

三套 Windows 构建（`win-x64`、`win-x86`、`win-arm64`）均启用了 D3D11VA、DXVA2 与 Schannel TLS，使用 FFmpeg 内置编解码器与滤镜，并静态链接 MinGW/LLVM 运行时（零额外运行时 DLL 依赖），许可协议为 **LGPL-3.0-or-later**。固定源码版本与 Docker 构建说明位于 `source-build/windows`、`source-build/windows-x86` 与 `source-build/windows-arm64`，对应 FFmpeg 源码归档位于 `source`，包内同时附带完整 LGPL/GPL 许可文本及 MinGW/llvm-mingw 运行时声明。

原生 FFmpeg 及编解码器许可独立于 FrameFlux 托管代码的 MIT 许可；发布应用前请确认符合相应的再分发要求。
