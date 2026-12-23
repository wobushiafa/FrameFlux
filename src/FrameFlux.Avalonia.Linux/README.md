# FrameFlux.Avalonia.Linux

为 `FrameFlux.Avalonia.MediaView` 提供 Linux GPU 视频呈现后端。在构建 Avalonia 应用时注册即可生效：

```csharp
AppBuilder.Configure<App>()
    .UsePlatformDetect()
    .UseFrameFluxLinux();
```

- **`GpuComposition`**：在 Avalonia 合成树内部渲染，支持 `Overlay` 浮层以及 X11 / Wayland 会话。搭配 `FrameFlux.FFmpeg.NativeAssets.Linux` 使用 `HardwarePreferred` / `Automatic` 解码（或 V4L2 NV12 采集）时，硬件帧留在 GPU 上并以 DRM PRIME DMA-BUF 导出，通过 EGLImage 直接导入 NV12 / P010 平面，避免 CPU 回读、BGRA 转换与逐帧纹理上传。
- **`NativeSurface`**：在 X11 / XWayland 下使用独立 X11 子窗口与 EGL Surface 呈现，多路场景默认共享单一 X11 `Display` 与 `EGLContext`（可通过 `MediaVideoOptions.HardwareDeviceSharing = Dedicated` 按路隔离）。在纯 X11 且合成器支持窗口透明时，可通过内部透明跟随浮窗托管 `Overlay`；在 Wayland / XWayland 或无合成器环境下搭配 `Overlay` 时，会自动优雅降级回退至 `GpuComposition`（再回退 `SoftwareBitmap`），并在 `PresentationDiagnostics` 中写明回退原因。由于 Avalonia 12 的 `NativeControlHost` 尚未暴露 `wl_subsurface`，纯 Wayland 会话请优先使用 `GpuComposition`。

零拷贝导入需要宿主机 EGL 支持 `EGL_EXT_image_dma_buf_import`（非线性布局还需 `EGL_EXT_image_dma_buf_import_modifiers`），支持打包式与分离式亮度/色度 DRM 层；遇到不支持的驱动或帧布局时会自动按失败回退策略切换至软件渲染。
