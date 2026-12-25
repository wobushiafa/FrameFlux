# 变更日志（Changelog）

本文档记录 FrameFlux 各版本的主要功能新增、架构调整与缺陷修复。

## [原生资产 ffmpeg-v9.0.1.2] - 2026-12-25（仅原生包独立发布，托管包保持 `0.4.0`）

### 变更

- **Linux 全架构（`ARM64` / `ARM32` / `x86` / `x64`）统一降级至 GLIBC 2.17 基线（`FrameFlux.FFmpeg.NativeAssets.Linux` `9.0.1.2`）**：
  - 使用 Ubuntu 16.04（glibc 2.23 sysroot + GNU binutils 2.26.1）与 Clang 10.0.0 交叉重编 `linux-arm64`、`linux-arm`（ARMv7-A `armhf`）与 `linux-x86`（i386）全部 18 个 FFmpeg 9.0.1 共享库：
    - **`linux-arm64`**：全部 6 个库最高 GLIBC 符号版本由 `2.35` 降至 **`2.17`**（AArch64 Linux 最低原始基线），纯软件解码（启用运行时 NEON 检测），无外部硬件或 TLS 依赖；
    - **`linux-arm`（`armhf`）**：最高 GLIBC 由 `2.35` 降至 **`2.17`**（`libavutil` 为 `2.17`，其余 5 库为 `2.7`/`2.4`），保持 ARMv7-A 硬浮点 ABI 与运行时 VFP/NEON/Thumb-2 检测，无外部依赖；
    - **`linux-x86`（i386）**：最高 GLIBC 由 `2.35` 降至 **`2.17`**（`libavutil` 为 `2.17`，其余 5 库为 `2.7`/`2.1`），保留 32 位 VAAPI（`libva.so.2` / `libva-drm.so.2`）、`libdrm.so.2` 与 GnuTLS 3.4+（`libgnutls.so.30`）。
  - 在 `eng/verify-packages.py` 中将全部 4 个 Linux 架构的 GLIBC 回归校验上限统一收紧至 **`<= 2.17`**，并同步更新 `native/build/*` 构建记录与文档。

## [0.4.0] - 2026-12-25（配套原生包 `ffmpeg-v9.0.1.1`）

### 新增

- **全新 AwAUI 跨平台媒体控件与全平台硬件呈现后端（`FrameFlux.AwAUI`，`net10.0` / `net10.0-android`）**：
  - 新增统一托管包 `FrameFlux.AwAUI`，提供 `MediaView`、`MediaViewController`、`MediaVideoStretch`、`FrameFluxAwAui` 与 `UseFrameFlux()` 启动扩展，原生兼容 `.awaui` 声明式单文件组件、纯 C# 组件与 NativeAOT，完整对齐 `HasPresentedFrame`、`FirstFramePresented`、旋转/镜像、截图、流录制、浮层与实时诊断契约。
  - **Windows**：`GpuComposition` 基于 `FrameFlux.Rendering.Windows` 零 VEBOX 3D Shader 与新增 `KeyedMutexSameKey` 共享 DXGI 纹理直通 AwAUI `GpuInteropFeature`；`NativeSurface` 使用 `WindowsD3D11Presenter` + Win32 `GW_OWNER` 透明跟随浮窗（注入透明 `:root` 样式覆写并禁用系统圆角裁切）承载 `Overlay`；支持双缓冲 `SoftwareBitmap` 兜底。
  - **Linux**：`GpuComposition` 通过离屏 EGL 将 NV12 DMA-BUF 转换为 RGBA DMA-BUF 导入 `GpuInteropFeature`（兼容 GLES / Vulkan 与 X11 / Wayland）；`NativeSurface` 采用共享 X11 / EGL OpenGL ES 3.0 呈现器（支持 YUV420P / NV12 / BGRA32），并引入 `LinuxInlineOverlayRasterizer` 按 `DisplayList.ContentHash` 增量光栅化 `Overlay` 子树后直接在单窗口 EGL 帧缓冲中执行预乘 Alpha 混合，彻底规避 WSLg / 合成器多顶层窗口 Z-order 冲突；支持 `SoftwareBitmap` 兜底。
  - **Android**：API 26+ `MediaCodec` → `SurfaceTexture` → 双缓冲 RGBA `AHardwareBuffer` 直通 `GpuComposition`，API 24+ `SurfaceView` 支撑 `NativeSurface`，`UseFrameFlux()` 自动注册 `FrameFluxAndroidMediaCodec`。
  - `MediaViewController` 内置零分配 UI 线程切回调度与能力安全保护，避免异步切流、切换呈现模式或操作直播源不支持的能力（如倍速/循环）时触发跨线程异常或未处理异常。
  - 新增桌面与 Android 示例应用（`examples/FrameFlux.Demo.AwAUI` / `.Desktop` / `.Android`）及跨平台自动化测试套件 `tests/FrameFlux.AwAUI.Tests`。
- **`FrameFlux.WebRtc` Linux VAAPI 硬件解码与 DRM PRIME DMA-BUF 输出**：
  - `FfmpegWebRtcVideoDecoder` 补齐跨平台运行时探测与 `libswresample` 预加载，新增 Linux 共享 VAAPI 硬件设备池及 DRM PRIME DMA-BUF 描述符导出（`WebRtcDmaBufDescriptorReader`），使 Linux 下 WebRTC 视频可直接零拷贝进入 `GpuComposition` 与 `NativeSurface`，不可用时自动回退 CPU 软解。

### 变更

- **Linux x64 原生 FFmpeg 9.0.1 降级重构至 GLIBC 2.17 基线（配套原生包 `ffmpeg-v9.0.1.1`）**：
  - 基于 Ubuntu 16.04 + Clang 10.0.0 + `ld.lld` + NASM 2.16.03 重编全部 6 个 `linux-x64` FFmpeg 9.0.1 共享库，最高所需 GLIBC 符号版本由 `2.35` 降至 **`2.17`**（`libavutil.so.61` 为 `2.17`，其余 5 个库为 `2.14`），保留 VAAPI（`libva.so.2` / `libva-drm.so.2`）、`libdrm.so.2` 与 GnuTLS 3.4+（`libgnutls.so.30`），大幅扩展 Ubuntu 18.04+ / Debian 10+ 等发行版兼容性。
- **CI 与 NuGet 发版流水线扩展**：
  - 托管 NuGet 包清单由 12 个扩展至 **13 个**（纳入 `FrameFlux.AwAUI`），总包数 16 个；Windows / Linux CI 纳入 `FrameFlux.AwAUI` 构建与 `FrameFlux.AwAUI.Tests` 回归测试；`eng/verify-packages.py` 将 `linux-x64` 的 GLIBC 回归上限收紧至 `<= 2.17`。

## [0.3.4] - 2026-12-25

### 新增

- **加密媒体流解密、自定义 HTTP 请求头与透传输入选项（`FrameFlux.Abstractions` + `FrameFlux.FFmpeg`）**：
  - 新增 `MediaDecryptionOptions`（`Key` 对应 FFmpeg `decryption_key`、`Keys` 对应多轨道 `KID -> Key` 的 `decryption_keys`），支持 MP4 / fMP4 CENC（AES-128-CTR / AES-128-CBC）与 `crypto` 协议解密播放及零重编码明文录制。
  - 在 `MediaNetworkOptions` 中新增 `UserAgent` 与 `Headers`（自动校验头名与防 CRLF 注入、规范化 `\r\n` 格式并对 `User-Agent` 去重），在 `MediaOpenOptions` 中新增 `Decryption` 与后端透传字典 `AdditionalInputOptions`。
  - 为包含字典的配置项实现基于内容的值相等性与防御性不可变快照（兼容 `SharedMediaSessionPool`、硬解回退软解及桌面/Android 双解复用路径），并对 `ToString()` 中的密钥与请求头值自动脱敏。
- **`MediaView` 首帧上屏状态（`FrameFlux.Wpf` + `FrameFlux.Avalonia`）**：
  - WPF 与 Avalonia 的 `MediaView` 对称新增只读属性 `HasPresentedFrame` 与 `FirstFramePresented` 事件，并在触发前先刷新 `EffectivePresentationMode` 与播放快照；Android `MediaCodec` 共享 Surface 路径校准为实际渲染出帧后通过 `IAndroidVideoSurfaceOutput.NotifyFrameRendered` 通知。

### 修复

- **起播状态机与 Android 硬解元数据回写**：
  - 解耦 `WebRtcMediaPlayer` 内部运行态与对外 `MediaPlaybackState`，WebRTC 与 FFmpeg 在建连及等待首帧期间保持 `Buffering`，待真实媒体就绪后再进入 `Playing`（兼容纯音频、WHIP `SendOnly` 与共享会话）。
  - 修复 Android `MediaCodec` 直出 Surface 路径丢失 `StreamInfo`（分辨率/编码/帧率）与 `Diagnostics` 统计的问题，覆盖 WebRTC 与 FFmpeg 双引擎。

## [0.3.3] - 2026-12-23（配套原生包 `ffmpeg-v9.0.1`）

### 修复

- **Android 全链路 HTTPS / HLS / RTSPS 支持（`FrameFlux.FFmpeg` + `FrameFlux.FFmpeg.NativeAssets.Android`）**：
  - 使用 Android NDK `27.3.13750724`（API 24）重编全部 4 个 Android ABI（`arm64-v8a`、`x86_64`、`armeabi-v7a` NEON、`x86`）的 FFmpeg 9.0.1 原生库，启用静态链接 **OpenSSL 3.5.7**（Apache 2.0，无 GPL/nonfree，仍保持每 ABI 仅 6 个 `.so` 且无 `libc++_shared.so` 依赖）与 Android 系统 **`libz.so`**（`--enable-zlib`），完整启用 `https`、`tls`、`dtls`、`rtmps`、`rtmpts` 与 `gophers` 协议，并保持 64 位 16 KB ELF LOAD 页对齐。
  - 在 `FrameFlux.FFmpeg` 中新增内部 `AndroidTlsTrustStore`：在 Android 上通过 `KeyStore.GetInstance("AndroidCAStore")`（兜底扫描 `/apex/com.android.conscrypt/cacerts` 与 `/system/etc/security/cacerts`）将系统/APEX/用户受信任 CA 去重导出为缓存 PEM 文件，同时通过 `Android.Systems.Os.Setenv("SSL_CERT_FILE", ..., true)` 写入 Bionic `libc` 原生环境变量并为顶层 `https`/`rtsps`/`HttpsTunnel` 传入 `ca_file`，解决 FFmpeg 9.0.1 默认 `tls_verify=1` 下 Android 证书校验与 HLS 多级嵌套 HTTPS 子清单/分片访问失败问题。
  - 修复 `native/licenses/FFMPEG-KIT-NEXT-LOCAL.patch` 在 Linux 大小写敏感文件系统下 `openssl.sh` 检测 `configure` 失败的问题，补充 OpenSSL 3.5.7 源码归档与许可证，并在 `eng/verify-packages.py` 中新增原生 `libavformat` TLS 后端回归校验。

## [0.3.2] - 2026-12-23

### 优化与新增

- **Windows 零 VEBOX 3D-Engine Pixel Shader 与设备级共享 `ID3D11VideoProcessor` 兜底（`FrameFlux.Rendering.Windows`）**：
  - 新增按 `ID3D11Device` 引用计数共享的 `WindowsD3D11ShaderRenderer`（内嵌预编译 SM4.0 DXBC 字节码，零新依赖、兼容 NativeAOT，全设备总开销 < 64 KB），在 `GpuComposition`（`WindowsD3D11CompositionTexture`）与 `NativeSurface`（`WindowsD3D11Presenter`）主路径中直接通过 3D 引擎完成 `NV12` / `P010` / `BGRA` → `BGRA` 转换与硬件缩放（内置对齐边缘半像素 UV Clamp 防绿边渗色、BT.709/BT.601 色彩矩阵与 >2x 降采样 4-tap 抗锯齿过滤）。
  - 彻底绕开 Intel 核显每路独立 `ID3D11VideoProcessor` 产生的 VEBOX 驱动巨型实例堆，并同步省去中间 BGRA Staging 纹理与二次全帧拷贝。
  - 新增 `WindowsD3D11SharedVideoProcessorPool`，当遇到未带 `BindFlags.ShaderResource` 的纹理或非常规像素格式时自动回退至同设备共享的单一 `ID3D11VideoProcessor`（严格驱动下再按需回退尺寸匹配实例），确保全硬件兼容性。
- **FFmpeg 与 WebRTC 自校验 `AVHWFramesContext`（`BindFlags.ShaderResource` + SPS 自适应 DPB 池 + 越界自愈）**：
  - 在 `FrameFlux.FFmpeg`（`HardwareDecoderContext` / `DirectFfmpegSession`）与 `FrameFlux.WebRtc`（`FfmpegWebRtcVideoDecoder`）的 `get_format` 回调中引入官方 `avcodec_get_hw_frames_parameters` + `av_hwframe_ctx_init`，通过 `AVBufferRef.size`（精确区分 FFmpeg 8/9 的 80 字节与 FFmpeg 7 的 88 字节）与字段双重自校验安全配置硬件表面池（未知 ABI 自动无感退回 FFmpeg 默认路径）。
  - 为 D3D11VA 解码纹理自动启用 `D3D11_BIND_SHADER_RESOURCE`（极老驱动失败自动去位重试），与 `WindowsCaptureD3D11TexturePool` 的 NV12 `ShaderResource | Decoder` 协同直通零 VEBOX 3D Shader 渲染链路。
  - 新增 `HardwareDecodeSurfacePoolPolicy`，根据码流 SPS 实际 `refs` 与 `has_b_frames` 按档位动态打破 FFmpeg 20+ 张表面下限：`HighQuality` 保留完整保守 DPB；`Balanced`（默认）下监控/WebRTC IPPP 流自动降至 10 张；`LowMemory` 下 IPPP 流降至 6~7 张，而高参考帧 / HEVC 深 B 帧流与无 SPS 元数据的码流（如 VP9/AV1）仍按实际需求完整保留。
  - 新增违规码流自愈安全网：当极少数非标编码器谎报 SPS 导致触发 `ENOMEM`（`Static surface pool size exceeded`）时，自动将当前会话扩回 FFmpeg 完整保守池并无缝重放数据包。

## [0.3.1] - 2026-12-23

### 新增

- **灵活硬件显存与渲染分级配置（`FrameFlux.Abstractions`）**：新增 `MediaHardwareMemoryProfile`（`Balanced` 默认 / `HighQuality` 高冗余 / `LowMemory` 多路监控）、`MediaHardwareDeviceSharing`（`Automatic` / `Shared` / `Dedicated`）与 `MediaCompositionScalingMode`（`Automatic` / `SourceResolution` / `ViewportAdaptive`），并在 `MediaVideoOptions` 增加对应可选属性、`ExtraHardwareFrames`（`0..32`）及策略解析方法，保持 100% 向后兼容；`Automatic` 统一默认共享硬件设备（含 `HighQuality`），显式设为 `Dedicated` 时按路隔离。
- **跨引擎进程级共享硬件设备池**：
  - `FrameFlux.FFmpeg` 新增 `HardwareDeviceContextPool`，支持 Windows D3D11VA 与 Linux VAAPI 引用计数共享 `AVHWDeviceContext`（归零自动释放、故障按代际淘汰并在 `avcodec_open2` 失败时自动重试一次），并按档位与 `SessionSharing` 动态配置 `extra_hw_frames`（替代固定 `8`）。
  - `FrameFlux.WebRtc` 新增 `SharedWebRtcHardwareDevicePool` 并为 `FfmpegWebRtcVideoDecoder` 开放 `HardwareMemoryProfile` / `HardwareDeviceSharing` / `ExtraHardwareFrames` 配置。
  - `FrameFlux.Capture` 新增 `SharedCaptureD3D11DevicePool`（含 `DeviceRemovedReason` 健康检查）并按档位动态调整 `WindowsCaptureD3D11TexturePool` 切片数（`LowMemory = 4`、`Balanced = 6`、`HighQuality = 12`，替代固定 `16`）。
- **Windows 中间纹理共享与视口分桶硬件缩放**：
  - `FrameFlux.Rendering.Windows` 新增 `WindowsD3D11SharedStagingTexturePool`，在保留 Intel 跨引擎同步屏障的前提下，同设备同输出尺寸的多路流复用单张 Scratch BGRA 纹理（`HighQuality` 仍支持独立 Scratch）。
  - `FrameFlux.Presentation` 新增 `MediaCompositionOutputSizePolicy`（128px 物理像素分桶 + 放大立即生效 + 缩小 300ms 防抖），并在 WPF `D3D11ImageMediaOutput` 与 Avalonia Windows `WindowsD3D11DirectMediaOutput` / `WindowsD3D11CompositionMediaOutput` 中打通 `MaximumWidth / MaximumHeight` 与 `ViewportAdaptive` 硬件缩放，大幅降低多路分屏显存与 GPU 带宽占用。
- **Linux `NativeSurface` 共享 X11 / EGL 上下文池**：`FrameFlux.Avalonia.Linux` 新增 `SharedLinuxX11EglDisplayPool`，多路 `LinuxX11EglPresenter` 默认共享单一 X11 `Display` 与 `EGLContext`（显式设置 `HardwareDeviceSharing = Dedicated` 可切回独立上下文）。
- **零空闲开销按需快照与纯托管编码**：新增 `MediaSnapshotPolicy.OnDemand` 按需单帧抓取与零依赖 `MediaSnapshotEncoder`（PNG/BMP 编码保存，支持 NativeAOT 与 `netstandard2.1`），双端 `MediaView` 提供 `SaveSnapshotAsync`。
- **三引擎流录制**：扩展 `IMediaPlayer`、`RoutingMediaPlayerFactory`、`MediaPlaybackController` 与 WPF / Avalonia `MediaView` 录制契约（`StartRecordingAsync` / `StopRecordingAsync` / `IsRecording` / `RecordingStatistics`）；FFmpeg 与 WebRTC 采用包级零重编码后台队列复写（MP4/MKV/TS），Capture 采用按需后台编码并在停止后立即恢复零拷贝路径。
- **WebRTC 双向音频对讲与 WHIP 推流**：新增 `WebRtcMediaDirection`、`IWebRtcAudioInput`、`IWebRtcAudioEncoder`、`G711WebRtcAudioEncoder` 与 `FfmpegWebRtcOpusAudioEncoder`，支持按键按需启停麦克风、`SendAudioSamples` / `SendEncodedVideoFrame` 及 WHIP `SendOnly` 推流与自动会话清理。

### 变更

- `SharedMediaSessionPool` 在计算共享会话键时忽略纯呈现侧的 `CompositionScalingMode` 差异，使同一摄像头的缩略图与全屏预览可继续复用同一物理硬解会话。

### 修复

- 修复 `FfmpegWebRtcVideoDecoder` 在 Linux（如 Ubuntu 24.04 默认 FFmpeg 6）下缺少 `libavutil.so.58` / `libavcodec.so.60` 探测名及 Linux CI 缺少 Android workload 导致还原失败的问题。

## [0.3.0] - 2026-12-22

### 新增

- **`NativeSurface` 透明跟随浮窗与优雅降级**：Avalonia 与 WPF 在 `NativeSurface` + 浮层下自动通过透明跟随浮窗托管上层控件（支持视口裁切、空白/`IsHitTestVisible="False"` 点击穿透、动态增删与退出/停播即销毁）；在不支持浮窗的平台或软件解码场景下沿 `NativeSurface → GpuComposition → SoftwareBitmap` 优雅降级并通过 `PresentationDiagnostics` 报告原因。
- **点播播放完成（`Completed`）语义与无缝循环（`IsLooping`）**：新增 `MediaPlaybackState.Completed`、`IMediaPlayer.IsLooping` 与双端 `MediaView.IsLooping` / `PlaybackCompleted` 事件；支持 EOF 自动循环或从 `Completed` 状态一键从头重播。
- **结构化流元数据与画面旋转/镜像**：新增 `MediaStreamInfo`（原生分辨率、帧率、音视频编解码器、采样率、声道与源旋转角）与 `MediaVideoRotation`；FFmpeg 自动解析 `displaymatrix` 旋转元数据，双端 `MediaView` 暴露 `StreamInfo`、`NaturalVideoWidth`、`NaturalVideoHeight`、`VideoRotation` 与 `IsMirrored`（水平镜像）。
- **WebRTC Opus 解码、自动重连与同源共享**：`FrameFlux.WebRtc` 新增 `IWebRtcAudioDecoder` 与基于 FFmpeg `libavcodec` 的 `FfmpegWebRtcOpusAudioDecoder`（自动优先协商 Opus 并兼容 PCMA/PCMU）、按 `MediaReconnectOptions` 指数退避重连、进程内 `WebRtcSessionPool`（真正实现 `SessionSharing = Shared`），并对齐 `Audio.GainDecibels`、`Audio.OutputDeviceId`、`Audio.BufferDuration`、`Network.OpenTimeout`、`Video.MaximumWidth/Height/MaximumFrameRate` 与 `ILoggerFactory`。
- **多路视图共享心跳调度器与自动化 CI**：Avalonia / WPF 引入 `MediaViewRefreshScheduler` 共享单一 200ms 刷新定时器以降低多路监控墙开销；新增 `.github/workflows/ci.yml` 自动在 Windows 与 Linux 执行多目标构建、全量单测与公共 API 基线校验。

### 变更（含破坏性变更）

- **BREAKING CHANGE**：将 `RoutingMediaPlayerFactory` 与 `MediaPlayerRoute` 从 `FrameFlux.Capture` 迁移至 `FrameFlux.Abstractions`（`FrameFlux` 命名空间），并在 `FrameFlux.WebRtc` 新增 `WebRtcSource.IsWebRtcSource`。
- **BREAKING CHANGE**：`WebRtcMediaPlayer.Volume` 越界或非有限值改为抛出 `ArgumentOutOfRangeException`（与 FFmpeg/Capture 保持一致，UI 钳位统一由 `MediaView` 负责）。
- **依赖图与打包清理**：移除 `FrameFlux.WebRtc` 对 `FrameFlux.Presentation` 的冗余引用；将 `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` / `FrameFlux.Capture` 在 `net8.0` 下的 `NAudio` 元包拆细为最小子包（`NAudio.Core` / `NAudio.Wasapi` / `NAudio.WinMM`）；移除 `FrameFlux.Capture` 暂无实现的 `net10.0-android` 空壳目标框架；`CapturePlayerOptions` 新增可选 `ILoggerFactory`。
- **双端 `MediaView` 可绑定性与视觉隔离**：Avalonia / WPF 暴露 `PlaybackRate`、`Position`、`Duration`、`Capabilities`、`Diagnostics`、`Overlay`（WPF 对称属性）与 `Background`（Avalonia），WPF 通过 `AddVisualChild` 隔离内部视频宿主与公开 `Children`。

### 修复

- 修复 `MediaView` 忽略 `PlayerFactory` 延迟绑定变更、`StartAsync`/`StopAsync` 未取消挂起 `ScheduleRestart`、`ScheduleRestart` 在无 `SynchronizationContext` 场景误切线程池，以及等值 `OpenOptions` 触发无效重启的问题。
- 对齐三引擎硬件纹理输出下的按需单帧快照（零常规 GPU→CPU 回读）、逐订阅方 `FrameReceived` 异常隔离、软件输出 `ClipToBounds`/`IsHitTestVisible` 以及 `NativeSurfaceFailed`/`GpuCompositionFailed` 精确错误码。

## [0.2.2] - 2026-12-17

### 新增

- **`FrameFlux.Capture` 自定义输出分辨率缩放**：在 Windows（优先通过 Media Foundation Video Processor MFT，不支持时回退至池化 CPU `ResizeBgra32` 盒式平均/双线性缩放）与 Linux（池化 CPU 缩放）上支持请求任意目标 `width`/`height` 尺寸。
- **`FrameFlux.Capture` Windows USB 物理拓扑发现与寻址**：`MediaCaptureDeviceInfo` 新增向后兼容的 `UsbHubInstanceId` 与 `UsbPortNumber` 属性，Windows 设备按物理 Hub 与端口号稳定排序并在重名时按端口区分；`CaptureSource` 新增 `FromUsbPort(...)` 及 `usbPort` / `usbHub` URI 参数。
- **`FrameFlux.Capture` Windows 可选用户态 WinUSB UVC 后端**：新增通用 UVC 1.0/1.1/1.5 及 USB 3.0 SuperSpeed 描述符解析、标准 `VS_PROBE`/`VS_COMMIT` 协商、显式带宽与 `AlternateSetting` 约束规划（`backend=winusb`、`alt`、`maxPacketSize`、`maxBandwidthMbps`/`bandwidth`、`allowAltFallback`）、零 GDI+ WIC MJPEG 解码（自动注入 Annex K Huffman 表），以及 I/O 组帧线程与解码/上传线程零拷贝最新帧邮箱解耦。
- **`FrameFlux.Capture` 独立驱动管理工具 `WindowsWinUsbDeviceBinder`**：提供 `EnumerateUvcUsbDevices`、`BindToWinUsbAsync`、`RestoreNativeDriverAsync`、`RestoreAllManagedDevicesAsync`、`AcquireTemporaryBindingAsync` 及默认关闭的 `AutoManageWinUsbDriver` / `autoBindWinUsb` 开关，具备跨进程命名互斥锁、无损追加/移除 `DeviceInterfaceGUIDs` 与内核级 `DeleteOnClose` 跨进程租约保护。
- **完善中文文档与示例 NativeAOT 发布支持**：新增全景使用手册 [docs/USER_GUIDE.md](docs/USER_GUIDE.md)，统一全仓库模块与构建文档为简体中文，为 `FrameFlux.Demo.Avalonia.Desktop` 增加条件式 NativeAOT 发布支持。

### 变更

- **托管包与原生 FFmpeg 资产包解耦发版**：改造 `.github/workflows/publish-nuget.yml` 与 `eng/verify-packages.py`（支持 `--mode managed|native|all`），`v*` 标签仅发布 12 个托管包及符号包，原生 FFmpeg 资产包（`FrameFlux.FFmpeg.NativeAssets.*`）维持 `0.2.1` 并在未来通过 `ffmpeg-v*` 标签或手动指定 `scope` 独立发布。

### 修复

- 修复 Windows Media Foundation 采集配置输出媒体类型时丢失显式分辨率、`CaptureFormatSelector` 帧率档位覆盖显式宽高，以及 `CaptureSessionKey` 遗漏采集选项的问题。
- 修复 Windows D3D11 共享纹理合成与采集池跨设备同步竞态（Avalonia `WindowsD3D11DirectVisualHandler` 仅在全量失效时推进新帧并追踪 KeyedMutex 状态、`WindowsD3D11CompositionTexture` 经私有渲染目标中转 `VideoProcessorBlt` 并在释放锁前 Flush、`WindowsCaptureD3D11TexturePool` 等待 GPU 拷贝完成事件后再归还样本缓冲）。

## [0.2.1] - 2026-12-08

### 新增

- 将 FFmpeg 9.0.1（LGPL-3.0-or-later）原生资产包从 5 个 RID 扩展至覆盖 Windows、Linux 与 Android 的 **11 个 RID**：
  - **Android**（`FrameFlux.FFmpeg.NativeAssets.Android`）：新增 32 位 `android-arm`（`armeabi-v7a` NEON）与 `android-x86`（`x86`），基于 FFmpegKitNext 9.0.0 与 Android NDK 27.3.13750724（API 24）构建，替换旧版 FFmpeg 6 资产并排除 `libc++_shared.so` 与 FFmpegKit 封装库。
  - **Windows**（`FrameFlux.FFmpeg.NativeAssets.Windows`）：新增 `win-x86`（MinGW-w64 i686 GCC）与 `win-arm64`（`llvm-mingw` UCRT Clang）DLL，启用 D3D11VA/DXVA2 硬件解码、Schannel TLS，静态链接运行时，零外部运行库依赖。
  - **Linux**（`FrameFlux.FFmpeg.NativeAssets.Linux`）：新增 `linux-x86`（Ubuntu 22.04 multilib，含 VAAPI/libdrm/GnuTLS）与 `linux-arm`（`armhf` 软件解码构建，支持运行时 VFP/NEON/Thumb 检测），均基于 glibc 2.35 基线。
- 为 `FrameFlux.Capture` 新增 Linux V4L2 与 ALSA 本地 USB 音视频采集支持，包括 DMA-BUF 零拷贝导出、可选 `libturbojpeg.so.0` MJPEG SIMD 解码以及基于 `sysfs` 的 USB 音视频配对。
- 为 Linux `NativeSurface` 渲染（`LinuxNativeSurfaceMediaOutput` / `LinuxX11EglPresenter`）新增 OpenGL ES 3.0 CPU BGRA32 纹理上传支持。

### 变更

- 在 `FrameFlux.FFmpeg.NativeAssets.Android.targets` 中增加显式 `Abi` 元数据（`arm64-v8a`、`x86_64`、`armeabi-v7a`、`x86`），确保 .NET Android 构建严格按目标 `RuntimeIdentifier`/`RuntimeIdentifiers` 过滤原生库。
- 更新 `eng/verify-packages.py`、`THIRD-PARTY-NOTICES.md`、`native/licenses/FFMPEG-SOURCE.txt` 与平台构建配方记录（`native/build/*`），全面覆盖并校验全部 11 个原生 RID 与 `LLVM-MINGW-LICENSE.txt`。

## [0.2.0] - 2026-11-25

### 新增

- 新增托管 NuGet 包 `FrameFlux.Capture`，用于本地 USB 摄像头与采集卡（Windows Media Foundation + WASAPI），支持设备枚举、格式评分协商、同源采集会话池、热拔插指数退避重连、VID/PID 配对音频、`IMFDXGIDeviceManager` GPU 纹理拷贝、D3D11 NV12 纹理上传，以及 WPF/Avalonia 示例集成。

### 变更

- 全面优化采集、解码、音频输出与多平台渲染的端到端性能：
  - **Capture**：新增 SIMD 像素转换（`CapturePixelConverter`）、零闭包帧租约（`CaptureMediaFrameLease`）、`readonly record struct` 帧投递、无锁 Copy-on-Write 订阅快照，以及 64 字节对齐内存池与动态 2 帧保留策略。
  - **FFmpeg**：启用多线程软件视频解码，对不透明 YUV 源跳过冗余 `forceOpaqueAlpha` 扫描，仅在保留硬件帧时分配 `extra_hw_frames`，消除 `FfmpegDecoder` 每帧 `SafeHandle` 封装，将 `FrameLayout` 改为 `readonly record struct`，将 `NetworkPacketPrefetchBuffer` 重构为原生包对象池，引入高精度 `WaitableTimer` 等待（`HighResolutionWait`），优化 Windows/Linux/Android 音频缓冲复用，并引入零分配/池化的共享会话扇出（`MediaFrameDelivery`、`ReferenceCountedMediaFrameLease`、`SharedMediaSessionPool`）。
  - **WebRTC**：新增 AVX2/SSSE3 SIMD 像素转换（`WebRtcPixelConverter`）、带静态释放委托的多线程 FFmpeg 软解、Android MediaCodec 硬件编解码器缓存与 `DirectByteBuffer` 输入写入、改进 RTP 丢包关键帧恢复与连续 GPU 失败回退阈值，以及池化 ALSA 音频缓冲。
  - **渲染与 UI**：在 `WindowsD3D11Presenter` 中缓存 `ID3D11VideoProcessorInputView` 并启用快速 `ResizeBuffers`，为 `WindowsD3D11DeviceSynchronizer.DeviceLocks` 增加引用计数清理，将 `WindowsD3D11DirectVisualHandler` 切换为帧驱动按需刷新，为 WPF `D3D11ImageMediaOutput` 增加 `SharedD3D9DevicePool` 并减少 GPU Flush，加固跨 D3D11/D3D9Ex/MIL 合成同步，缓存 OpenGL/EGL/DMA-BUF 与 Android SurfaceTexture/NativeSurface 状态与顶点，并通过 `TopLevel.ScalingChanged` 缓存 `RenderScaling`。
- 更新 NuGet 发布打包与校验流程（`publish-nuget.yml`、`eng/pack-managed.ps1`、`eng/verify-packages.py`），支持 12 个托管包（新增 `FrameFlux.Capture`）与 3 个原生 FFmpeg 包。

### 修复

- 修复 `CaptureSessionSubscriber.WantsCpuFrame` 在优先 D3D11 输出时仍触发冗余 GPU→CPU 回读与 BGRA 转换的问题。
- 修复 FFmpeg GPU 播放开启 `SnapshotPolicy.KeepLatestFrame` 时产生无用回读与每帧 LOH 分配的问题。
- 修复 Windows Media Foundation 采集同步 `IMFSourceReader.ReadSample` 与 `Stop()` 之间的 COM 生命周期竞态。
- 修复 `WindowsD3D11DirectVisualHandler` 遇到短暂 GPU 竞争时永久降级为软件渲染的问题。

### 移除

- 移除预览版 Unity 2022.3 LTS 集成工程、包资源与相关文档。

## [0.1.4] - 2026-11-20

### 新增

- 在全部视频呈现模式（`Automatic`、`GpuComposition`、`NativeSurface`、`SoftwareBitmap`）下提供跨平台 `MediaSessionSharingMode.Shared` 支持，支持混合模式多视图投递与动态挂载/卸载（Windows WPF/Avalonia D3D11、Linux Avalonia X11/EGL/DMA-BUF、Android Avalonia MediaCodec/EGL/SurfaceTexture）。
- 公开 `IMediaAudioOutput` 契约与 `FfmpegMediaPlayerFactoryOptions.AudioOutputFactory`，支持自定义 PCM 音频输出。
- 为 `FrameFlux.Abstractions`、`FrameFlux.Presentation`、`FrameFlux.FFmpeg` 与 `FrameFlux.WebRtc` 新增 `.NET Standard 2.1` 目标框架支持。

### 变更

- 同步共享 D3D11 设备与视频上下文操作（`WindowsD3D11DeviceSynchronizer`），并为 Windows 并发共享硬件渲染预留额外硬解表面（`extra_hw_frames`）。
- 并发 `DisposeAsync` 调用共享同一释放任务；软件解码回退时保留注入的音频工厂，并在 WebRTC 诊断中上报注入的音频输出。
- 移除 Avalonia 桌面端示例中冗余的启动期 FFmpeg 预注册调用。

### 修复

- 为 Linux X11 `NativeSurface` 呈现器设置 `eglSwapInterval(..., 0)`，避免多视图呈现阻塞。

## [0.1.3] - 2026-10-08

### 修复

- 通过通告兼容的 SDP Profile 与打包参数，恢复 go2rtc/Pion WebRTC 源的 H.264 视频播放。

### 变更

- 将 Windows x64 运行时升级为 FFmpeg 9.0.1（启用 D3D11VA/DXVA2 硬解与 Schannel HTTPS）。
- 在 Ubuntu 22.04（glibc 2.35 基线）重新构建 Linux x64 FFmpeg 9.0.1，保留 VAAPI、libdrm 与 HTTPS 支持。
- 随 Windows、Linux、Android 原生资产包提供对应源码、构建说明与 LGPL 许可文本（Android 包含 16 KB 页对齐的 arm64/x64 库）。

## [0.1.2] - 2026-09-20

### 新增

- 为 FFmpeg 引擎增加稳定的 HLS（`.m3u8`）直播播放支持，包含包预取与音频缓冲输出。
- 增加长时运行 HLS 音视频时钟恢复机制以及音频缓冲/同步诊断。

### 变更

- 将 FFmpeg 媒体会话处理从仅限 RTSP 泛化为通用媒体源模型。
- 保持示例默认源增益为 `0 dB`；单播放器增益不影响系统主音量。
- 更新 RTSP/RTSPS、HLS、WebRTC 与本地文件源的包文档与集成说明。

## [0.1.1] - 2026-09-08

### 变更

- 改进 Avalonia 直接 GPU 媒体渲染与 Windows D3D11 合成启动表现。
- 降低并发媒体操作启动时的锁竞争。

## [0.1.0] - 2026-09-01

### 新增

- 跨平台媒体抽象契约与基于 FFmpeg 的 RTSP 播放器。
- 音频播放、音画同步、音量、静音、实时诊断与断线重连支持。
- WPF 与 Avalonia 媒体播放控件及软件/平台 GPU 呈现路径。
- Windows D3D11、Linux EGL/VAAPI/DMA-BUF 与 Android MediaCodec 呈现后端。
- 面向 Windows、Linux 与 Android 的独立 FFmpeg 原生资产包。
- 本地文件播放（含总时长、Seek 与 0.25x~4x 变速不变调）。
- MIT 开源许可与标准化 NuGet 包元数据。
