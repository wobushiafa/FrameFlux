# FrameFlux.Wpf

面向 WPF 的可复用 FrameFlux 媒体播放控件 `MediaView`。

控件本身与具体播放引擎解耦，引用任意引擎包并在应用初始化时注入其 `PlayerFactory` 即可使用（如 `FfmpegMediaPlayerFactory`、`WebRtcMediaPlayerFactory`、`CaptureMediaPlayerFactory` 或 `RoutingMediaPlayerFactory`）：

```csharp
Player.PlayerFactory = new FfmpegMediaPlayerFactory();
```

```xml
<frameFlux:MediaView
    Source="{Binding Source}"
    AutoPlay="True"
    Volume="{Binding Volume}"
    IsMuted="{Binding IsMuted}"
    Stretch="Uniform" />
```

## 硬件呈现模式与浮层支持

将 `MediaView.PresentationMode` 设为 `GpuComposition` 或 `NativeSurface` 并配合支持硬件解码的 `OpenOptions.Video.DecodingPolicy`，即可实现 Windows 端到端零 CPU 回读硬解呈现：

- **`GpuComposition`（Windows 默认推荐）**：将解码器 D3D11 纹理转换为共享 BGRA 纹理并通过共享 D3D9Ex 设备池提供给 WPF `D3DImage`，支持 `MediaVideoOptions.HardwareMemoryProfile`、设备级共享 Scratch 纹理、`MaximumWidth / MaximumHeight` 与 `ViewportAdaptive` 视口分桶硬件缩放。`MediaView` 继承自 `Grid`，其内部渲染表面宿主与公开 `Children` 视觉隔离（`Children.Clear()` 不会破坏视频渲染器），既支持直接添加子元素也支持与 Avalonia 对称的 `Overlay` 依赖属性。
- **`NativeSurface`**：通过托管在子 HWND 内的 DXGI SwapChain 直接投屏，延迟最低；当存在浮层（`Overlay` 或 `Children`）且控件挂载于顶层 `Window` 时，控件内部会通过 `AllowsTransparency` 透明跟随浮窗托管浮层（支持视口裁切与空白/`IsHitTestVisible="False"` 穿透，退出 `NativeSurface` 或停止时自动归还）；若宿主非顶层 `Window` 或透明浮窗不可用，则自动优雅回退至 `GpuComposition`（再回退 `SoftwareBitmap`）。
- **`SoftwareBitmap`**：基于 `WriteableBitmap` 的 CPU 渲染路径，兼容性最佳，支持浮层与快照。
- **响应式绑定与画面控制**：`PlayerFactory` 支持在 `Source` 之后延迟绑定就绪后自动触发 `AutoPlay`；支持 `IsLooping`、`VideoRotation`（自动纠正源旋转角或显式 0/90/180/270°）、`IsMirrored`（水平镜像）与 `PlaybackCompleted` 事件；`PlaybackRate`、`Position`、`Duration`、`Capabilities`、`Diagnostics`、`StreamInfo`、`NaturalVideoWidth`、`NaturalVideoHeight` 均作为依赖属性暴露，且多路控件共享单一 200ms 刷新调度器。

```csharp
Player.OpenOptions = new MediaOpenOptions
{
    Video = new MediaVideoOptions
    {
        DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred
    }
};
Player.PresentationMode = MediaVideoPresentationMode.GpuComposition;
```

- `Automatic` 在 Windows 支持硬件解码时自动选择 `GpuComposition`，否则选择 `SoftwareBitmap`；显式指定 `NativeSurface` 或 `GpuComposition` 但条件不满足时不会抛异常，而是按 `NativeSurface → GpuComposition → SoftwareBitmap` 优雅降级并更新 `EffectivePresentationMode` 与 `PresentationDiagnostics`。
- 若 `HardwarePreferred` 在运行时回退软解或硬件呈现连续失败，协调器会自动降级并更新 `EffectivePresentationMode` 与 `PresentationDiagnostics`；可通过 `IsHardwareVideoDecodingActive` 与 `VideoDecoderDiagnostics` 获取实时诊断信息。
- `FrameReceived` 会在激活输出投递托管帧时触发，并隔离各个订阅方的异常以免相互阻塞。

底层 Win32 窗口与 D3D11 视频处理资源复用自共享包 `FrameFlux.Rendering.Windows`；完整使用说明请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
