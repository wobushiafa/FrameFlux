# FrameFlux.FFmpeg.Android

面向 `FrameFlux.FFmpeg` 的 Android `MediaCodec` 硬件解码后端。

应用通常通过 `FrameFlux.Avalonia.Android` 提供的 `UseFrameFluxAndroid()` 自动完成注册；若接入自定义 Android 渲染器，可实现 `IAndroidVideoSurfaceOutput` 并在应用启动阶段调用 `FrameFluxAndroidMediaCodec.Register()`。

本后端直接复用 `FrameFlux.FFmpeg.NativeAssets.Android` 提供的 FFmpeg 共享库完成解复用与音频解码，并将编码后的 H.264 / HEVC 视频访问单元规范化为 Annex-B 后送入 Android `MediaCodec` 硬件解码器，无需额外原生桥接库。
