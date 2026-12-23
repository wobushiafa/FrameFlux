# FrameFlux.Rendering.Windows

供 FrameFlux 的 WPF 与 Avalonia Windows 后端复用的共享 D3D11 视频呈现管线，包含两条独立输出路径：

- **原生交换链呈现器（`NativeSurface`）**：基于 Win32 子窗口与 DXGI SwapChain，提供最低延迟。
- **共享 BGRA 纹理生成器（`GpuComposition`）**：支持 Keyed-Mutex 与 D3D9Ex 兼容模式，提供设备级共享 Scratch 纹理池（规避多引擎驱动竞态并减少多路显存占用）与 `VideoProcessorBlt` 硬件缩放输出（支持视口分桶与 `MaximumWidth/MaximumHeight`），将硬件帧转换为共享纹理供 UI 框架直接合成。

两条路径均直接消费解码器或采集后端提供的 D3D11 纹理，无需回读至 CPU 内存。

应用代码通常只需引用 `FrameFlux.Wpf` 或 `FrameFlux.Avalonia.Windows`，无需直接使用本包。
