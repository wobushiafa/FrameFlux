# FrameFlux FFmpeg Native Assets（Android）

本包提供全部 4 种 Android ABI 的 **FFmpeg 9.0.1** 六个核心共享库：`arm64-v8a`（`android-arm64`）、`x86_64`（`android-x64`）、`armeabi-v7a` NEON（`android-arm`）与 `x86`（`android-x86`）。消费应用需以 **Android API 24 及以上**为目标平台，所有二进制均使用 NDK `27.3.13750724` 构建，并静态链接 **OpenSSL 3.5.7**（Apache 2.0）与链接 Android 系统 **`libz.so`**，原生支持 HTTPS / TLS / HLS / RTSPS。

- 打包校验强制要求 64 位 ABI（`arm64-v8a`、`x86_64`）满足 **16 KB ELF LOAD 段页对齐**；32 位 ABI（`armeabi-v7a` NEON、`x86`）采用标准 4 KB 对齐。
- 本包刻意排除不在 FrameFlux 直接依赖闭包内的 FFmpegKit 封装库与 `avdevice`，亦不依赖且不包含 `libc++_shared.so`。
- 原生库采用 **LGPL-3.0-or-later** 许可（独立于 FrameFlux 托管包的 MIT 许可）。包内附带许可文本、对应 FFmpeg、OpenSSL 3.5.7 与 `cpu_features` 源码、FFmpegKitNext 构建脚本、本地补丁及构建记录；复现构建步骤见 `source-build/android/README.md`。
