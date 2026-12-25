# FrameFlux.AwAUI

**FrameFlux.AwAUI** 为纯 C# 跨平台 UI 引擎 [AwAUI](https://github.com/AwAUI/AwAUI) 提供完整的 FrameFlux 多媒体播放控件与全平台硬件呈现后端，覆盖 **Windows、Linux、Android 与全平台软件回退**，兼容 `.awaui` 声明式单文件组件、纯 C# 组件与 NativeAOT。

## 快速上手

### 1. 应用启动配置

```csharp
using AwAUI.Desktop;
using FrameFlux.AwAUI;

return AwAppBuilder.Create()
    .UseFrameFlux()
    .Run<MainPage>(args);
```

Android 宿主在 `AwAUIActivity.ConfigureApp` 中调用 `.UseFrameFlux()`（自动注册 `FrameFluxAndroidMediaCodec`）：

```csharp
protected override void ConfigureApp(AndroidAppBuilder builder)
{
    builder.UseFrameFlux();
}
```

### 2. 在 `.awaui` 模板中使用

```xml
@using FrameFlux
@using FrameFlux.AwAUI

<MediaView Controller="@_controller"
           PlayerFactory="@_playerFactory"
           Source="@_source.Value"
           PresentationMode="@_presentationMode.Value"
           Stretch="@_stretch.Value"
           AutoPlay="true"
           Style="width: 100%; height: 100%;">
</MediaView>
```

### 3. 在纯 C# 中结合 `MediaViewController` 使用

```csharp
var controller = new MediaViewController
{
    PlayerFactory = new FfmpegMediaPlayerFactory(),
    Source = MediaSource.Parse("https://example.com/demo.mp4"),
    PresentationMode = MediaVideoPresentationMode.Automatic,
    Stretch = MediaVideoStretch.Uniform
};

// 构建节点树（支持 Overlay 浮层、旋转/镜像与响应式状态读取）
var view = new MediaView
{
    Controller = controller,
    Style = "width: 100%; height: 100%;",
    Overlay = new Div { Style = "padding: 12px; color: white;", Children = [new Text("LIVE")] }
};
```

## 平台呈现能力

| 平台 | `GpuComposition`（推荐，零 Airspace 浮层） | `NativeSurface`（原生子窗口 + 透明浮层） | `SoftwareBitmap`（兜底） |
| --- | --- | --- | --- |
| **Windows** | D3D11VA + 零 VEBOX 3D Shader -> `GpuInteropFeature (DxgiGlobalHandle + KeyedMutexSameKey)` | `WindowsD3D11Presenter` + `NativeViewHost (HWND)` + Win32 透明跟随 `GW_OWNER` 浮窗 | 双缓冲 `Bgra8888` -> `GpuSurface.PresentSoftwareFallback` |
| **Linux** | 离屏 EGL NV12 DMA-BUF -> RGBA DMA-BUF -> `GpuInteropFeature (DmaBufFd)`（支持 GLES & Vulkan / X11 & Wayland） | 共享 X11/EGL OpenGL ES 3.0（YUV420P / NV12 / BGRA32）+ `NativeViewHost (XID)` + 单窗口离屏光栅化内联预乘 Alpha 浮层合成（兼容 WSLg / XWayland 与 X11） | 同上 |
| **Android** | API 26+ `MediaCodec` -> `SurfaceTexture` -> 双缓冲 RGBA `AHardwareBuffer` -> `GpuInteropFeature (HardwareBuffer)` | API 24+ `SurfaceView` + `AndroidNativeViewRegistry` + `NativeViewHost` | 同上 |

## Linux 运行环境要求

- **运行时与窗口后端**：目标框架为 `.NET 10`；AwAUI 原生 Wayland 后端要求 `glibc >= 2.34`，较旧发行版或 WSLg 可通过 X11（`AWAUI_LINUX_BACKEND=x11`）运行。
- **FFmpeg 原生库**：配套 `FrameFlux.FFmpeg.NativeAssets.Linux`（`9.0.1.2`）的全部 4 个 Linux 架构（`x64`/`arm64`/`x86`/`arm`）最高均仅依赖 `glibc 2.17`；其中 `x64`/`x86` 运行时需宿主机提供 `libva.so.2`、`libva-drm.so.2`、`libdrm.so.2` 与 `libgnutls.so.30`（Ubuntu 18.04+ / Debian 10+ 开箱提供），`arm64`/`arm` 无外部硬件或 TLS 依赖。
- **GPU 呈现能力**：
  - `GpuComposition` 需具备真实 DRM GPU 且 Mesa EGL 支持 `EGL_MESA_image_dma_buf_export` 与 `EGL_EXT_image_dma_buf_import`（如物理 Intel / AMD GPU）；
  - `NativeSurface`（含透明内联浮层）仅需 X11 / XWayland 与 OpenGL ES 3.0，支持含 WSL2（Ubuntu 24.04 + D3D12 Mesa）在内的广泛桌面环境，不支持时自动优雅回退至 `SoftwareBitmap`。
