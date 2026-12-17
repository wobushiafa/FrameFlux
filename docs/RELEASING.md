# FrameFlux 发布指南

0.2.1 版本共发布 **12 个托管 NuGet 包** 与 **3 个可选原生 FFmpeg 资产包**。托管包采用 MIT 许可；原生包许可记录在 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) 及各自包内许可文件中。

## 校验与打包

发布前需执行完整 Release 构建、单元测试及必要的原生播放冒烟测试。Android 64 位二进制必须在不启用豁免开关的前提下通过 16 KB ELF LOAD 页对齐校验；Windows 与 Linux 包必须包含完整匹配的 FFmpeg ABI 家族以及记录在案的源码与构建配方。

```powershell
./eng/prepare-native-sources.ps1
dotnet build FrameFlux.slnx -c Release
dotnet test FrameFlux.slnx -c Release --no-build
./eng/pack-managed.ps1
```

- `eng/prepare-native-sources.ps1` 会下载固定版本源码归档并校验 SHA-256；原生包打包时必须具备对应源码。
- CI 发布流水线（`.github/workflows/publish-nuget.yml`）会拉取 Git LFS 二进制、打包全部 15 个项目并执行 `eng/verify-packages.py`，校验包标识、精确内部依赖版本、许可文件、源码随包、原生架构、Android 对齐与 Linux glibc 要求。示例项目（`examples/*`）绝不可被打包为 NuGet 包。

## 原生运行时支持范围

- **Windows**：`x64`、`x86`、`ARM64`，FFmpeg 9.0.1，启用 D3D11VA/DXVA2 与 Schannel，静态链接 MinGW/llvm-mingw 运行时。
- **Linux**：`x64`、`ARM64`、`x86`、`ARM32`（`armhf`），要求 glibc 2.35 及以上。`x64`/`x86` 另需宿主机提供 `libva`、`libva-drm`、`libdrm` 与 GnuTLS（VAAPI 需可用驱动与渲染节点）；`ARM64`/`ARM32` 为纯软件解码构建。
- **Android**：`arm64-v8a` 与 `x86_64`（API 24+，16 KB 页对齐），以及 `armeabi-v7a` NEON 与 `x86`（API 24+，4 KB 对齐）。Android 原生库已预构建入库，发布流水线不会重新编译；包内排除了非 NEON `armv7a`、`libc++_shared.so`、`avdevice` 与 FFmpegKit 封装库。

## 正式发布流程

同步更新 `CHANGELOG.md` 与 `Directory.Build.props` 中的版本号。获得授权后提交并推送发布改动，再推送对应的 `v<version>` 标签。`publish-nuget.yml` 会通过 NuGet Trusted Publishing 自动认证并上传全部 `.nupkg` 与 `.snupkg` 符号包；请确认流水线成功并在 NuGet.org 核对每个包版本后再宣告完成。

## 外部集成测试环境变量

- WebRTC 外部集成测试：设置 `FRAMEFLUX_GO2RTC_URL` 指向可访问的 go2rtc `stream.html?src=...` 端点。
- FFmpeg HTTP 播放与 Seek 原生测试：设置 `FRAMEFLUX_RUN_NATIVE_HTTP_TESTS=1` 与 `FRAMEFLUX_FFMPEG_LIBRARY_DIR`（需 `PATH` 中具备 `ffmpeg` 可执行文件）。
