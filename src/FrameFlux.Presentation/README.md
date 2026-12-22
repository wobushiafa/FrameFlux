# FrameFlux.Presentation

供 FrameFlux 的 WPF 与 Avalonia 控件复用的共享播放生命周期编排、呈现模式策略及硬件到软件帧回退组件。各框架特有的输出控件、可见性、缩放、浮层与释放逻辑保存在对应平台的呈现协调器中，而非堆积在公开的 `MediaView` 控件里。

当请求呈现模式在当前宿主或解码策略下不可用（例如 `SoftwareOnly`、未注册平台后端、或在不支持原生透明浮窗的平台上使用 `NativeSurface` + `Overlay`）时，呈现策略不会抛出异常阻断播放，而是按 `NativeSurface → GpuComposition → SoftwareBitmap` 优雅降级并输出可读的 `PresentationDiagnostics` 诊断原因。

当 GPU 输出发生呈现错误时会自动重建设备相关资源；连续失败 3 次将耗尽重试预算并由平台协调器自动沿 `NativeSurface → GpuComposition → SoftwareBitmap` 回退重启；只要成功呈现一帧硬件画面即重置失败计数。

应用代码通常只需引用对应的 UI 包（`FrameFlux.Wpf` / `FrameFlux.Avalonia`）并注入 `IMediaPlayerFactory`，无需直接使用本包。
