# 原生运行时二进制资产布局

请按下方 NuGet 运行时目录结构，为每个目标 RID 放入同一套完整的 FFmpeg 构建产物。FrameFlux 直接动态加载 `avutil`、`swscale`、`swresample`、`avcodec`、`avformat` 与 `avfilter`，无需额外的 `frameflux_ffmpeg` 桥接库。

```text
native/artifacts/runtimes/
  win-x64/native/
  win-x86/native/
  win-arm64/native/
    avcodec-63.dll
    avfilter-12.dll
    avformat-63.dll
    avutil-61.dll
    swresample-7.dll
    swscale-10.dll
  linux-x64/native/
  linux-arm64/native/
  linux-x86/native/
  linux-arm/native/
    libavcodec.so.63
    libavfilter.so.12
    libavformat.so.63
    libavutil.so.61
    libswresample.so.7
    libswscale.so.10
  android-arm64/native/
  android-x64/native/
  android-x86/native/
    libavcodec.so
    libavfilter.so
    libavformat.so
    libavutil.so
    libswresample.so
    libswscale.so
  android-arm/native/
    libavcodec_neon.so
    libavfilter_neon.so
    libavformat_neon.so
    libavutil_neon.so
    libswresample_neon.so
    libswscale_neon.so
```

同一运行时目录下的全部文件必须架构一致且来自同一套 **FFmpeg 9.0.1** 构建。Android 包中的 64 位架构（`arm64-v8a`、`x86_64`）须满足 16 KB ELF LOAD 对齐，32 位架构（`armeabi-v7a` NEON、`x86`）采用标准 4 KB 对齐；不包含 FFmpegKit 封装库、`avdevice` 与 `libc++_shared.so`。全部 4 个 Linux 架构（`linux-x64`、`linux-arm64`、`linux-x86`、`linux-arm`）均最高仅依赖 **glibc 2.17**（Ubuntu 16.04 基线，其中 `x64`/`x86` 运行时另需 `libva.so.2` / `libva-drm.so.2` / `libdrm.so.2` / `libgnutls.so.30`，`arm64`/`arm` 无外部硬件加速与 TLS 依赖）。各原生包均随包附带对应源码与构建记录。

示例项目已默认设置 `FrameFluxCopyNativeAssets=true`，会自动复制当前宿主 RID 的原生库；其他本地项目也可按需开启或显式指定 RID：

```powershell
dotnet build -p:FrameFluxCopyNativeAssets=true -p:FrameFluxNativeRuntimeIdentifier=win-x64
```

Android `.so` 文件会按对应 ABI 打包进入 APK：`android-arm`、`android-arm64`、`android-x86`、`android-x64` 分别映射到 `lib/armeabi-v7a`、`lib/arm64-v8a`、`lib/x86` 与 `lib/x86_64`。
