# FrameFlux Avalonia 示例

本跨平台示例直接承载协议中立的 `FrameFlux.Avalonia.MediaView` 控件，共享 `App.axaml` 与 `Views/MainView.axaml` 界面，并分别由桌面端（Windows / Linux）与 Android 宿主项目复用。

在桌面端可输入 RTSP/RTSPS、HLS（`.m3u8`）、HTTP/HTTPS、WHEP/WebRTC 或 `capture://` 地址，也可通过 **Open file** 打开本地文件，并在 **Player** 下拉框选择 **Auto**、**Media (FFmpeg)**、**WebRTC** 或 **USB Capture**。Android 端提供相同的媒体与 WebRTC 后端选择（通过文档选择器选取的文件会复制到应用临时目录后使用 FFmpeg 播放）。

```powershell
# 运行桌面端示例（Windows / Linux）
dotnet run --project examples/FrameFlux.Demo.Avalonia.Desktop

# 发布 Windows x64 NativeAOT 桌面端示例
dotnet publish examples/FrameFlux.Demo.Avalonia.Desktop -c Release -p:EnableNativeAot=true -p:DesktopRuntimeIdentifier=win-x64

# 构建 Android 示例
dotnet build examples/FrameFlux.Demo.Avalonia.Android -c Release
```

- **Windows**：注册 `FrameFlux.Avalonia.Windows`，支持 `SoftwareBitmap`、`GpuComposition` 与 `NativeSurface`，D3D11VA 解码纹理直接经由 D3D11/DXGI 呈现，无需 CPU 回读。
- **Linux**：注册 `FrameFlux.Avalonia.Linux`，支持 VAAPI 硬解并通过 Avalonia OpenGL / EGLImage 纹理呈现。
- **Android**：注册 `FrameFlux.Avalonia.Android`，通过 MediaCodec 与 `SurfaceTexture` 外部 OES 纹理实现零 CPU 回读渲染。
