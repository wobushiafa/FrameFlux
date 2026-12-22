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

- 由于 Android 的 `SurfaceView` 在 Avalonia 视觉树之外由系统独立合成且不支持桌面多窗口透明浮窗，在 `NativeSurface` 下设置 `Overlay` 时控件不会抛异常，而是自动优雅降级回退至 `GpuComposition`（`SurfaceTexture` 零拷贝）并在 `EffectivePresentationMode` 与 `PresentationDiagnostics` 中报告回退原因；纯画面展示（无 `Overlay`）时 `NativeSurface` 正常生效，但下拉框/菜单/弹窗等控件仍可能被视频遮挡。
- 若 MediaCodec 运行期间原生 Surface 被销毁，呈现会自动切换至 `GpuComposition` 重启；若 GPU 呈现再次失败则回退至 `SoftwareBitmap`。
- 最终 Android 应用需引用 `FrameFlux.FFmpeg.NativeAssets.Android` 以按 ABI 打包 FFmpeg 共享库。
