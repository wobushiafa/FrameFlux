# FrameFlux.Avalonia

提供与播放协议和底层引擎解耦的 Avalonia 跨平台媒体控件 `MediaView`，负责托管 `IMediaPlayer` 生命周期并通过 `IMediaVideoOutput` 消费软件与硬件帧。

## 浮层（`Overlay`）与呈现模式

`MediaView` 定位为视频渲染表面而非通用内容容器，不消费 `Content` 属性；需叠加在视频上方的 UI 控件请通过显式 **`Overlay`** 属性传入（`SoftwareBitmap` 与 `GpuComposition` 均完整支持）：

- **`NativeSurface`**：使用原生子窗口实现最低延迟呈现；在 Windows 桌面及带合成器的 X11 顶层 `Window` 中，控件会通过内部透明跟随浮窗托管 `Overlay`（支持同步裁切与空白/`IsHitTestVisible="False"` 区域穿透，注意 `Overlay` 会脱离主逻辑树）；在 Android、Wayland/XWayland、无合成器或非顶层 `Window` 环境中，不会抛异常而是自动回退至 `GpuComposition`（再回退 `SoftwareBitmap`）。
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

控件本身不绑定特定引擎，开始播放前需先设置 `PlayerFactory`（如 `FfmpegMediaPlayerFactory`、`WebRtcMediaPlayerFactory`、`CaptureMediaPlayerFactory` 或 `RoutingMediaPlayerFactory`）；即使在绑定场景中 `Source` 先于 `PlayerFactory` 赋值，控件也会静默等待 `PlayerFactory` 就绪后自动触发 `AutoPlay`。此外，控件支持 `Background`、`IsLooping`、`VideoRotation`（自动纠正源旋转角或显式 0/90/180/270°）、`IsMirrored`（水平镜像）、`PlaybackCompleted` 事件，并将 `PlaybackRate`、`Position`、`Duration`、`Capabilities`、`Diagnostics`、`StreamInfo`、`NaturalVideoWidth`、`NaturalVideoHeight` 均作为可绑定属性暴露（多路控件共享单一 200ms 心跳调度器）：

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

- `Automatic` 在平台 GPU 呈现可用且未强制软解时选择 `GpuComposition`，否则选择 `SoftwareBitmap`；显式指定 `NativeSurface` 或 `GpuComposition` 但条件不满足时，不会抛异常阻断播放，而是按 `NativeSurface → GpuComposition → SoftwareBitmap` 优雅降级，并通过只读属性 `EffectivePresentationMode` 与 `PresentationDiagnostics` 暴露实际生效模式及回退原因。
- 运行时发生硬件呈现失败或软解回退时，只读属性 `EffectivePresentationMode` 与 `PresentationDiagnostics` 会自动更新，同时可通过 `IsHardwareVideoDecodingActive` 与 `VideoDecoderDiagnostics` 查看实时解码诊断。

完整跨平台集成指南请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
