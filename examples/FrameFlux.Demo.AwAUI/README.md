# FrameFlux.Demo.AwAUI

跨平台 AwAUI 声明式播放器示例，展示 `FrameFlux.AwAUI` 的 `.awaui` 单文件组件集成、三引擎多协议路由（FFmpeg / WebRTC / Capture）、呈现模式切换、旋转/镜像、零 Airspace 浮层、截图与实时诊断。

## 运行示例

```powershell
# 桌面端（Windows / Linux，GPU 默认启用，F12 可打开 AwAUI DevTools）
dotnet run --project examples/FrameFlux.Demo.AwAUI.Desktop

# 桌面端强制软件渲染对比
dotnet run --project examples/FrameFlux.Demo.AwAUI.Desktop -- --software

# 指定平台构建/发布（不带 DesktopRuntimeIdentifier 时默认开启 AwAUIDesktopTargetOS=All，Windows 编译的产物也可直接在 WSL/Linux 下运行）
dotnet build examples/FrameFlux.Demo.AwAUI.Desktop -p:DesktopRuntimeIdentifier=linux-x64
dotnet publish examples/FrameFlux.Demo.AwAUI.Desktop -c Release -p:EnableNativeAot=true -p:DesktopRuntimeIdentifier=win-x64
```

> **WSL / Linux 说明**：
> - 未指定 `-r` 构建时，Demo 会保留全平台 AwAUI 窗口后端并附带 `runtimes/linux-x64/native/` 的 FFmpeg 依赖；若在 glibc `< 2.34` 的旧版发行版（如 Ubuntu 16.04/20.04）下运行，会自动回退到 X11（避免 `AwAUI.Wayland` 在 `libc.so.6` 中查找 `dlopen` 失败），也可通过 `AWAUI_LINUX_BACKEND=x11` 手动指定。
> - 仓库预编译的 `linux-x64` FFmpeg 原生库（`runtimes/linux-x64/native/lib*.so`）最高仅依赖 `glibc 2.17`（Ubuntu 16.04+ 兼容），并保留 VAAPI / libdrm / GnuTLS；目标机需具备 `libva.so.2`、`libva-drm.so.2`、`libdrm.so.2` 与 `libgnutls.so.30`（Ubuntu 18.04+ 原生提供；Ubuntu 16.04 若未安装 `libva.so.2`，可通过 `LD_LIBRARY_PATH` 指向自编译的 `libva 2.x`）。
