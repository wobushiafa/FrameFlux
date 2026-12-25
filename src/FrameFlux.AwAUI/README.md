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

| 平台 | `GpuComposition`（推荐，零 Airspace 浮层） | `NativeSurface`（原生子窗口） | `SoftwareBitmap`（兜底） |
| --- | --- | --- | --- |
| **Windows** | D3D11VA + 零 VEBOX 3D Shader -> `GpuInteropFeature (DxgiGlobalHandle + KeyedMutex)` | `WindowsD3D11Presenter` + `NativeViewHost (HWND)` | 双缓冲 `Bgra8888` -> `GpuSurface.PresentSoftwareFallback` |
| **Linux** | 离屏 EGL NV12 DMA-BUF -> RGBA DMA-BUF -> `GpuInteropFeature (DmaBufFd)`（支持 GLES & Vulkan / X11 & Wayland） | X11/EGL 共享上下文 + `NativeViewHost (XID)` | 同上 |
| **Android** | API 26+ `MediaCodec` -> `SurfaceTexture` -> 双缓冲 RGBA `AHardwareBuffer` -> `GpuInteropFeature (HardwareBuffer)` | API 24+ `SurfaceView` + `AndroidNativeViewRegistry` + `NativeViewHost` | 同上 |
