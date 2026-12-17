# FrameFlux.Avalonia

提供与播放协议和底层引擎解耦的 Avalonia 跨平台媒体控件 `MediaView`，负责托管 `IMediaPlayer` 生命周期并通过 `IMediaVideoOutput` 消费软件与硬件帧。

## 浮层（`Overlay`）与呈现模式

`MediaView` 定位为视频渲染表面而非通用内容容器，不消费 `Content` 属性；需叠加在视频上方的 UI 控件请通过显式 **`Overlay`** 属性传入（`SoftwareBitmap` 与 `GpuComposition` 均完整支持）：

- **`NativeSurface`**：使用原生子窗口实现最低延迟呈现；受原生窗口 Airspace 限制，存在 `Overlay` 时会拒绝显式 `NativeSurface`。
- **`GpuComposition`**：在 Avalonia 合成树内部完成 GPU 零拷贝呈现，完整支持 `Overlay` 与所有 `Stretch` 模式：
  - **Windows**：引用 `FrameFlux.Avalonia.Windows` 并调用 `.UseFrameFluxWindows()`；
  - **Linux**：引用 `FrameFlux.Avalonia.Linux` 并调用 `.UseFrameFluxLinux()`（在 EGL 驱动的 X11 / Wayland 会话中通过 EGLImage 直接导入 VAAPI DRM PRIME DMA-BUF，无需 CPU 回读）；
  - **Android**：引用 `FrameFlux.Avalonia.Android` 并调用 `.UseFrameFluxAndroid()`（自动注册 MediaCodec 并通过 `SurfaceTexture` 外部 OES 纹理零拷贝渲染）。

```csharp
AppBuilder.Configure<App>()
    .UsePlatformDetect()
    .UseFrameFluxWindows()
    .UseFrameFluxLinux();
```

## 注入播放工厂与策略配置

控件本身不绑定特定引擎，开始播放前需先设置 `PlayerFactory`（如 `FfmpegMediaPlayerFactory`、`WebRtcMediaPlayerFactory`、`CaptureMediaPlayerFactory` 或 `RoutingMediaPlayerFactory`）：

```csharp
Player.PlayerFactory = new FfmpegMediaPlayerFactory();
Player.OpenOptions = new MediaOpenOptions
{
    Video = new MediaVideoOptions
    {
        DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred
    }
};
Player.PresentationMode = MediaVideoPresentationMode.GpuComposition;
```

- `Automatic` 在平台 GPU 呈现可用且未强制软解时选择 `GpuComposition`，否则回退 `SoftwareBitmap`；显式指定 GPU 模式但条件不满足时会抛出异常。
- 运行时发生软解回退时，只读属性 `EffectivePresentationMode` 会自动更新为 `SoftwareBitmap`，同时可通过 `IsHardwareVideoDecodingActive` 与 `VideoDecoderDiagnostics` 查看实时解码诊断。

完整跨平台集成指南请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
