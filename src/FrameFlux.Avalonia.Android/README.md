# FrameFlux.Avalonia.Android

面向 `FrameFlux.Avalonia` 的 Android 硬件视频呈现后端。

在 Android 应用构建时调用 `UseFrameFluxAndroid()`（内部自动调用 `FrameFluxAndroidMediaCodec.Register()` 并注册两条 MediaCodec 呈现路径）：

- **`GpuComposition`（`Automatic` 默认）**：基于 `SurfaceTexture` 与 `GL_TEXTURE_EXTERNAL_OES`，完整支持 Avalonia `Overlay` 浮层与所有 `Stretch` 模式。
- **`NativeSurface`**：将 MediaCodec 输出直连托管的 Android `SurfaceView`，绕过 FrameFlux OpenGL 合成步骤。

```csharp
protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
    base.CustomizeAppBuilder(builder).UseFrameFluxAndroid();
```

如需显式指定 `NativeSurface`：

```csharp
Player.PresentationMode = MediaVideoPresentationMode.NativeSurface;
```

- `NativeSurface` 要求独占会话与支持硬件解码的配置；由于 `SurfaceView` 在 Avalonia 视觉树之外由 Android 系统独立合成，因此不支持 `Overlay` 浮层、透明度、任意变换或圆角裁剪，下拉框/菜单/弹窗等控件可能被视频遮挡。需要 UI 叠加时请使用 `GpuComposition`。
- 若 MediaCodec 运行期间原生 Surface 被销毁，呈现会自动切换至 `GpuComposition` 重启；若 GPU 呈现再次失败则回退至 `SoftwareBitmap`。
- 最终 Android 应用需引用 `FrameFlux.FFmpeg.NativeAssets.Android` 以按 ABI 打包 FFmpeg 共享库。
