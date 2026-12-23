# FrameFlux.Rendering.Windows

供 FrameFlux 的 WPF 与 Avalonia Windows 后端复用的共享 D3D11 视频呈现管线，包含两条独立输出路径：

- **原生交换链呈现器（`NativeSurface`）**：基于 Win32 子窗口与 DXGI SwapChain，提供最低延迟；默认使用设备级共享 3D-Engine Pixel Shader 直出至 BackBuffer，绕开每路独立 `ID3D11VideoProcessor` 的 VEBOX 驱动堆。
- **共享 BGRA 纹理生成器（`GpuComposition`）**：支持 Keyed-Mutex 与 D3D9Ex 兼容模式，主路径使用内嵌预编译 SM4.0 3D Pixel Shader（`NV12` / `P010` / `BGRA` → `BGRA`，支持对齐边缘 UV Clamp、BT.709/BT.601 色彩矩阵、>2x 降采样 4-tap 抗锯齿及视口分桶 / `MaximumWidth/MaximumHeight` 硬件缩放），直接渲染至最终共享纹理并免除中间 BGRA 拷贝；遇到非 SRV 纹理或非常规格式时自动回退至设备级共享 `ID3D11VideoProcessor` + 共享 Scratch 纹理池。

两条路径均直接消费解码器或采集后端提供的 D3D11 纹理，无需回读至 CPU 内存。

应用代码通常只需引用 `FrameFlux.Wpf` 或 `FrameFlux.Avalonia.Windows`，无需直接使用本包。
