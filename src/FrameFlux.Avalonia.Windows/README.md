# FrameFlux.Avalonia.Windows

为 `FrameFlux.Avalonia.MediaView` 提供 Windows D3D11 硬件视频呈现后端。在构建 Avalonia 应用时注册即可生效：

```csharp
AppBuilder.Configure<App>()
    .UsePlatformDetect()
    .UseFrameFluxWindows();
```

- **`NativeSurface`**：使用子 HWND 与 D3D11/DXGI SwapChain，提供最低延迟；在顶层 `Window` 中搭配 `Overlay` 时由控件内部透明跟随浮窗承载，不可用时自动回退至 `GpuComposition` → `SoftwareBitmap`。
- **`GpuComposition`**：通过 Avalonia 合成器绘制共享 D3D11 纹理，在主视觉树内完整支持 `Overlay` 浮层，并响应 `MediaVideoOptions.HardwareMemoryProfile`、`CompositionScalingMode`（含 `ViewportAdaptive` 128px 物理像素分桶与 300ms 缩容防抖）与 `MaximumWidth / MaximumHeight` 硬件缩放。两条路径在连续呈现失败后均会自动按 `NativeSurface → GpuComposition → SoftwareBitmap` 回退，并更新 `EffectivePresentationMode` 与 `PresentationDiagnostics`。

## Direct GPU Drawing（直接 GPU 绘制）

在支持的 ANGLE/EGL 上下文中，默认直接在合成器线程绘制共享纹理，免去 Avalonia 每帧更新的快照纹理分配与拷贝。如需切回原有 GPU 快照合成路径，可在创建应用前设置以下开关：

```csharp
AppContext.SetSwitch("FrameFlux.Windows.DirectGpuDrawing", false);
```

切换后呈现模式仍为 `GpuComposition`，源分辨率、D3D11 色彩转换与默认线性采样保持不变；遇到不支持的上下文或导入失败时亦会自动回退至快照合成路径，不退回子窗口。

帧泵最多保留 2 个待处理解码帧租约以吸收到达抖动；当积压超过 `50 ms` 时优先选取最新帧而非累积延迟，短暂空闲后自动停止轮询。资源释放与入帧串行化，GPU 清理在合成器线程执行。
