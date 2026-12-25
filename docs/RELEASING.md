# FrameFlux 发布指南

FrameFlux 采用 **托管包与原生 FFmpeg 资产包解耦发布** 策略：
- **13 个托管 NuGet 包**（MIT 许可）：跟随主版本号（如 `0.4.0`）发布，并附带 `.snupkg` 符号包。
- **3 个可选原生 FFmpeg 资产包**（`FrameFlux.FFmpeg.NativeAssets.*`，LGPL-3.0-or-later 许可）：仅在升级 FFmpeg 版本、增减 RID 或调整编译参数时独立发布；托管包小版本迭代无需重复发布体积庞大的原生资产包。

## 校验与打包

### 托管包发布校验（常规 `v*` 发版）

```powershell
dotnet build FrameFlux.slnx -c Release -p:FrameFluxAllowUnsupportedAndroidPageAlignment=true
dotnet test tests/FrameFlux.Capture.Tests/FrameFlux.Capture.Tests.csproj -c Release
dotnet test tests/FrameFlux.FFmpeg.Tests/FrameFlux.FFmpeg.Tests.csproj -c Release
dotnet test tests/FrameFlux.WebRtc.Tests/FrameFlux.WebRtc.Tests.csproj -c Release
dotnet test tests/FrameFlux.AwAUI.Tests/FrameFlux.AwAUI.Tests.csproj -c Release
dotnet test tests/FrameFlux.Presentation.Api.Tests/FrameFlux.Presentation.Api.Tests.csproj -c Release
./eng/pack-managed.ps1 -Version 0.4.0
python eng/verify-packages.py artifacts/packages/managed --mode managed
```

### 原生资产包发布校验（仅在原生库变动时）

原生二进制需先确保 Git LFS 已拉取并准备好对应源码归档：

```powershell
./eng/prepare-native-sources.ps1
dotnet pack src/FrameFlux.FFmpeg.NativeAssets.Windows/FrameFlux.FFmpeg.NativeAssets.Windows.csproj -c Release -o artifacts/packages/native -p:Version=9.0.1.1
dotnet pack src/FrameFlux.FFmpeg.NativeAssets.Linux/FrameFlux.FFmpeg.NativeAssets.Linux.csproj -c Release -o artifacts/packages/native -p:Version=9.0.1.1
dotnet pack src/FrameFlux.FFmpeg.NativeAssets.Android/FrameFlux.FFmpeg.NativeAssets.Android.csproj -c Release -o artifacts/packages/native -p:Version=9.0.1.1
python eng/verify-packages.py artifacts/packages/native --mode native
```

- `eng/verify-packages.py` 支持 `--mode managed`（13 托管 + 13 符号包）、`--mode native`（3 原生包：源码 SHA-256、PE/ELF 架构、`linux-x64` glibc <= 2.17 / 其余 Linux glibc <= 2.35、Android 64 位 16 KB 页对齐）与 `--mode all`（全部 16 包）。
- 示例项目（`examples/*`）绝不可被打包为 NuGet 包。

## 原生运行时支持范围

- **Windows**：`x64`、`x86`、`ARM64`，FFmpeg 9.0.1，启用 D3D11VA/DXVA2 与 Schannel，静态链接 MinGW/llvm-mingw 运行时。
- **Linux**：`x64`（最高依赖 **glibc 2.17**，Ubuntu 16.04/18.04+ 兼容，另需宿主机提供 `libva.so.2`、`libva-drm.so.2`、`libdrm.so.2` 与 `libgnutls.so.30`）、`x86`（glibc 2.35+，`libva` / `libva-drm` / `libdrm` / GnuTLS）、`ARM64` 与 `ARM32`（`armhf`，glibc 2.35+ 纯软件解码构建）。
- **Android**：`arm64-v8a` 与 `x86_64`（API 24+，16 KB 页对齐），以及 `armeabi-v7a` NEON 与 `x86`（API 24+，4 KB 对齐），启用静态链接 OpenSSL 3.5.7（Apache 2.0）与 Android 系统 `libz.so`（支持 HTTPS / TLS / HLS / RTSPS）；排除非 NEON `armv7a`、`libc++_shared.so`、`avdevice` 与 FFmpegKit 封装库。

## 正式发布触发方式（`.github/workflows/publish-nuget.yml`）

1. **常规托管版本发布**：同步更新 `Directory.Build.props` 与 `CHANGELOG.md`，提交并推送 `main`，再推送 `v<version>` 标签（例如 `v0.4.0`）——工作流仅打包校验并发布 **13 个托管包 + 13 个符号包**（跳过 LFS 拉取与原生源码下载）。
2. **原生资产独立发布**：推送 `ffmpeg-v<version>` 标签（例如 `ffmpeg-v9.0.1.1`）——工作流拉取 Git LFS、准备源码归档，并仅打包校验与发布 **3 个原生 FFmpeg 包**。
3. **手动触发**：在 GitHub Actions 的 `workflow_dispatch` 中可手动填写 `version` 并选择 `scope`（`managed` / `native` / `all`）。

流水线通过 NuGet Trusted Publishing 自动认证上传；发布完成后请确认 Actions 成功并在 NuGet.org 核对对应包版本。

## 外部集成测试环境变量

- WebRTC 外部集成测试：设置 `FRAMEFLUX_GO2RTC_URL` 指向可访问的 go2rtc `stream.html?src=...` 端点。
- FFmpeg HTTP 播放与 Seek 原生测试：设置 `FRAMEFLUX_RUN_NATIVE_HTTP_TESTS=1` 与 `FRAMEFLUX_FFMPEG_LIBRARY_DIR`（需 `PATH` 中具备 `ffmpeg` 可执行文件）。
