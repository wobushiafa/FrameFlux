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

- **`GpuComposition`（Windows 默认推荐）**：将解码器 D3D11 纹理转换为共享 BGRA 纹理并通过 D3D9Ex 提供给 WPF `D3DImage`。由于 `MediaView` 继承自 `Grid`，直接在其内部声明的 WPF 子元素均可叠加渲染在视频上方。
- **`NativeSurface`**：通过托管在子 HWND 内的 DXGI SwapChain 直接投屏，延迟最低；受 HWND Airspace 规则限制不支持在其上方覆盖 WPF 控件，若存在浮层子元素会拒绝显式 `NativeSurface`。
- **`SoftwareBitmap`**：基于 `WriteableBitmap` 的 CPU 渲染路径，兼容性最佳，支持浮层与快照。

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

- `Automatic` 在 Windows 支持硬件解码时自动选择 `GpuComposition`，否则选择 `SoftwareBitmap`。
- 若 `HardwarePreferred` 在运行时回退软解，自适应输出会将只读属性 `EffectivePresentationMode` 更新为 `SoftwareBitmap`；可通过 `IsHardwareVideoDecodingActive` 与 `VideoDecoderDiagnostics` 获取实时诊断信息。
- `FrameReceived` 会在激活输出投递托管帧时触发，并隔离各个订阅方的异常以免相互阻塞。

底层 Win32 窗口与 D3D11 视频处理资源复用自共享包 `FrameFlux.Rendering.Windows`；完整使用说明请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
