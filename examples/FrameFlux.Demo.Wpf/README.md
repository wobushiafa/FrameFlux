# FrameFlux WPF 示例

本 Windows 示例程序基于协议中立的 `FrameFlux.Wpf.MediaView` 控件构建，演示播放生命周期、硬件/软件呈现切换、音量/静音、倍速、截图、本地 USB 摄像头采集及实时诊断展示。

输入 RTSP/RTSPS/HLS/HTTP/WebRTC/Capture 地址，或点击 **Open file** 选择本地视频即可播放；在 **Player** 下拉框中可选择 **Auto**、**Media (FFmpeg)**、**WebRTC** 或 **USB Capture**。

```powershell
dotnet run --project examples/FrameFlux.Demo.Wpf
```
