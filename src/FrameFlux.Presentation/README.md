# FrameFlux.Presentation

供 FrameFlux 的 WPF 与 Avalonia 控件复用的共享播放生命周期编排、呈现模式策略及硬件到软件帧回退组件。各框架特有的输出控件、可见性、缩放、浮层与释放逻辑保存在对应平台的呈现协调器中，而非堆积在公开的 `MediaView` 控件里。

当 GPU 输出发生呈现错误时会自动重建设备相关资源；连续失败 3 次将耗尽重试预算并由平台协调器自动回退重启为软件位图呈现（`SoftwareBitmap`）；只要成功呈现一帧 GPU 画面即重置失败计数。

应用代码通常只需引用对应的 UI 包（`FrameFlux.Wpf` / `FrameFlux.Avalonia`）并注入 `IMediaPlayerFactory`，无需直接使用本包。
