# FrameFlux

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-8.0%20%7C%2010.0-purple.svg)](https://dotnet.microsoft.com/)
[![Platforms](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20Android-blue.svg)]()

**FrameFlux** 是一个专为 .NET 生态（WPF、Avalonia Desktop、Avalonia Android 及无界面后端）打造的现代化、高性能、跨平台多媒体播放与采集框架。提供 **FFmpeg**、**WebRTC** 与 **本地 USB 采集（Capture）** 三大统一引擎，支持多引擎自动路由与多视图同源共享，针对实时监控、超低延迟互动直播、本地摄像头/采集卡与高清点播进行了深度的架构解耦与硬件零拷贝渲染优化。

> 📖 **完整使用手册**：关于全部能力全景、NuGet 包选型矩阵、全量 `MediaOpenOptions` 参数与默认值、多视图同源共享、单控件多协议路由、自定义音视频输出扩展与排错清单，请直接阅读 **[FrameFlux 完整使用手册（docs/USER_GUIDE.md）](docs/USER_GUIDE.md)**。

---

## 核心特性

- **三引擎全场景覆盖**：
  - **FFmpeg 后端（`FrameFlux.FFmpeg`）**：支持本地多媒体文件、RTSP/RTSPS 实时监控流（TCP/UDP/HTTP(S) 隧道）、HLS（`.m3u8`）直播流，以及 **HTTP/HTTPS 在线音视频点播**（动态绑定 FFmpeg 6/7/8/9 ABI，支持并发开流限流）。
  - **WebRTC 后端（`FrameFlux.WebRtc`）**：基于 SIPSorcery 实现，原生支持 WHEP、WHIP、go2rtc WebSocket 信令（含 RFC 4571 被动 ICE TCP）、`webrtc://` 协议及 Direct SDP/JSON，支持 H.264/H.265/VP8/VP9/AV1/JPEG 视频、G.711 PCMA/PCMU 音频与 RTCP NACK/PLI 关键帧恢复。
  - **本地 USB 采集后端（`FrameFlux.Capture`）**：支持 Windows（Media Foundation 默认 + 可选用户态 WinUSB UVC + WASAPI）与 Linux（V4L2 + DMA-BUF + TurboJPEG + ALSA），支持设备与格式枚举、USB 物理端口拓扑定位、自定义输出缩放、伴随音频与热拔插重连。
- **多引擎统一路由与多视图同源共享**：
  - **`RoutingMediaPlayerFactory`**：单播放器 / 单 `MediaView` 自动按 URI 分发至 FFmpeg、WebRTC 或 Capture，无需业务层手动切换控件。
  - **`MediaSessionSharingMode.Shared`**：同一路直播流或本地 USB 摄像头可同时共享给多个视图（支持混合 `GpuComposition` / `NativeSurface` / `SoftwareBitmap` 模式），大幅降低解码与带宽开销。
- **异步预读缓冲与断线自动恢复**：
  - 底层解复用与解码渲染完全解耦，内置 1024 级异步包预取队列、HTTP 起播/重缓冲（`Buffering` 状态）与指数退避+抖动断线重连。
- **全平台硬件加速与零拷贝呈现**：
  - **Windows**：支持 D3D11VA 硬件解码与 Media Foundation / WinUSB 纹理直出，提供支持 XAML 浮层的 `GpuComposition` 与极低延迟 `NativeSurface`。
  - **Linux**：支持 VAAPI 硬件解码与 V4L2 采集，通过 DRM PRIME / DMA-BUF 和 EGLImage 直通 GPU 合成。
  - **Android**：MediaCodec 硬件解码与 `GL_TEXTURE_EXTERNAL_OES` / `SurfaceTexture` 零拷贝渲染（支持 16 KB 页对齐，API 24+）。
- **完整的播放控制与音画同步**：
  - 精确 PTS 时间轴同步，点播源支持暂停、毫秒级 Seek、Duration 获取与 **0.25x ~ 4.0x 变速不变调**（FFmpeg `atempo` 滤镜）。
  - 运行时音量、静音、源级前置增益（`-60 dB ~ +24 dB`）与音频输出设备选择（Windows WASAPI/waveOut、Linux ALSA、Android AudioTrack）。
- **实时诊断、快照与可扩展接口**：
  - 实时暴露硬件解码状态、解码器详情、音画同步偏移、音频缓冲与重连统计，以及 `FrameFlux.FFmpeg` 的 `ActivitySource` / `Meter` 遥测。
  - 支持 `CaptureSnapshotAsync` 快照、`FrameReceived` 后台逐帧提取，以及自定义 `IMediaVideoOutput`、`IMediaAudioOutput`、`IWebRtcVideoDecoder`、`IWebRtcAudioOutput` 扩展。

---

## 项目架构

| 模块 / 项目 | 程序集 / NuGet 包 | 说明 |
| --- | --- | --- |
| `src/FrameFlux.Abstractions` | `FrameFlux.Abstractions` | 与 UI/底层解耦的核心契约（`IMediaPlayer`、`MediaSource`、配置项、能力、诊断与帧租约）。 |
| `src/FrameFlux.FFmpeg` | `FrameFlux.FFmpeg` | FFmpeg 独立媒体播放引擎，负责解复用、音视频解码、时钟同步与多视图共享（不含原生二进制）。 |
| `src/FrameFlux.Capture` | `FrameFlux.Capture` | 本地 USB 摄像头与采集卡媒体引擎（Windows Media Foundation / 可选用户态 WinUSB UVC + WASAPI，Linux V4L2 + ALSA），并包含多引擎路由器 `RoutingMediaPlayerFactory`。 |
| `src/FrameFlux.WebRtc` | `FrameFlux.WebRtc` | 基于 SIPSorcery 的 WebRTC 信令与传输，支持 WHEP、WHIP、go2rtc 及 Direct SDP/JSON；桌面端视频解码使用原生 FFmpeg 库或自定义解码器。 |
| `src/FrameFlux.FFmpeg.Android` | `FrameFlux.FFmpeg.Android` | 接收 FFmpeg 解复用 H.264/HEVC 数据的 Android MediaCodec 硬件解码器。 |
| `src/FrameFlux.Presentation` | `FrameFlux.Presentation` | UI 控件共享的播放控制、呈现策略与生命周期调度层。 |
| `src/FrameFlux.Rendering.Windows` | `FrameFlux.Rendering.Windows` | Windows 平台专用的 D3D11 与 Win32 视频渲染共享管道。 |
| `src/FrameFlux.Wpf` | `FrameFlux.Wpf` | 面向 **WPF** 的播放器控件 `MediaView`。 |
| `src/FrameFlux.Avalonia` | `FrameFlux.Avalonia` | 面向 **Avalonia** 的跨平台播放器控件 `MediaView`。 |
| `src/FrameFlux.Avalonia.Windows` | `FrameFlux.Avalonia.Windows` | Avalonia 在 Windows 下的 D3D11 合成与原生交换链后端。 |
| `src/FrameFlux.Avalonia.Linux` | `FrameFlux.Avalonia.Linux` | Avalonia 在 Linux 下的 EGL / DMA-BUF 合成与 X11 原生后端。 |
| `src/FrameFlux.Avalonia.Android` | `FrameFlux.Avalonia.Android` | Avalonia 在 Android 下的 MediaCodec / SurfaceTexture OES 零拷贝后端。 |
| `src/FrameFlux.FFmpeg.NativeAssets.*` | 平台 Native 运行库 | 包含 Windows（x64/x86/ARM64）、Linux（x64/ARM64/x86/ARM32）、Android（arm64-v8a/x86_64/armeabi-v7a NEON/x86）共 11 个 RID 的 FFmpeg 9.0.1 动态库（LGPL-3.0-or-later）。 |

---

## 快速上手

### 1. WPF 项目集成

在 `.csproj` 中引用 `FrameFlux.Wpf` 以及所需引擎与原生包（完整组合表见 [docs/USER_GUIDE.md](docs/USER_GUIDE.md#12-nuget-包组合选型表)）：

```xml
<PackageReference Include="FrameFlux.Wpf" Version="0.2.1" />
<PackageReference Include="FrameFlux.FFmpeg" Version="0.2.1" />
<PackageReference Include="FrameFlux.FFmpeg.NativeAssets.Windows" Version="0.2.1" />
```

#### XAML 界面定义
```xml
<Window x:Class="MyApp.MainWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:ff="clr-namespace:FrameFlux.Wpf;assembly=FrameFlux.Wpf"
        Title="FrameFlux Player" Height="600" Width="900">
    <Grid>
        <!-- 播放器控件（GpuComposition / SoftwareBitmap 下可直接嵌套浮层子元素） -->
        <ff:MediaView x:Name="Player"
                      AutoPlay="False"
                      PresentationMode="GpuComposition"
                      Stretch="Uniform" />
    </Grid>
</Window>
```

#### 代码逻辑绑定
```csharp
using FrameFlux;
using FrameFlux.FFmpeg;

// 1. 指定播放器工厂（可注入 FfmpegMediaPlayerFactory / WebRtcMediaPlayerFactory / CaptureMediaPlayerFactory / RoutingMediaPlayerFactory）
Player.PlayerFactory = new FfmpegMediaPlayerFactory();

// 2. 配置播放选项（可选）
Player.OpenOptions = new MediaOpenOptions
{
    Network = new MediaNetworkOptions
    {
        LatencyMode = MediaLatencyMode.Default, // 点播建议 Default，RTSP 监控可设为 Low
        Transport = MediaTransport.Tcp
    },
    Video = new MediaVideoOptions
    {
        DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred
    }
};

// 3. 设置媒体源并启动（支持本地文件、HTTP/HTTPS、HLS、RTSP 等）
Player.Source = MediaSource.Parse("https://example.com/videos/sample.mp4");
await Player.StartAsync();
```

---

### 2. Avalonia 项目集成

在 `Program.cs`（或 Android `MainActivity.cs`）初始化时注册当前操作系统的渲染后端：

```csharp
public static AppBuilder BuildAvaloniaApp()
    => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .UseFrameFluxWindows()   // Windows 平台 D3D11 渲染
        .UseFrameFluxLinux();    // Linux 平台 EGL / DMA-BUF 渲染
        // Android 端请调用 .UseFrameFluxAndroid()
```

在 AXAML 中使用 `MediaView`（浮层使用显式 `Overlay` 属性）：

```xml
<UserControl xmlns="https://github.com/avaloniaui"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:ff="clr-namespace:FrameFlux.Avalonia;assembly=FrameFlux.Avalonia">
    <ff:MediaView x:Name="Player"
                  PresentationMode="Automatic"
                  Stretch="Uniform" />
</UserControl>
```

---

### 3. 无 UI / 后台纯代码调用（Core API）

`FrameFlux` 的引擎完全独立于界面，可直接在后台服务中拉流、抽帧与截图：

```csharp
using FrameFlux;
using FrameFlux.FFmpeg;

await using IMediaPlayer player = new FfmpegMediaPlayer();

player.StateChanged += (_, e) => Console.WriteLine($"State: {e.NewState}");
player.FrameReceived += (_, frame) =>
{
    Console.WriteLine($"Received {frame.Width}x{frame.Height} ({frame.PixelFormat})");
};

// 点播源示例（支持 Pause / Seek / 0.25x~4.0x 倍速）
await player.OpenAsync(
    MediaSource.Parse("https://example.com/videos/sample.mp4"),
    new MediaOpenOptions
    {
        Video = new MediaVideoOptions
        {
            DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly,
            SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
        }
    });
await player.PlayAsync();

if (player.Capabilities.CanSeek)
    await player.SeekAsync(TimeSpan.FromSeconds(30));
if (player.Capabilities.CanChangePlaybackRate)
    player.PlaybackRate = 1.5;

player.Volume = 0.8;
var snapshot = await player.CaptureSnapshotAsync();
```

---

## 媒体源与模式参考

### 媒体源类型与协议支持

| 源类型 | 协议示例 | 推荐后端 | 具备能力 |
| --- | --- | --- | --- |
| **在线音视频点播** | `http://.../movie.mp4`<br/>`https://.../video.mkv` | `FfmpegMediaPlayer` | 异步预读缓冲、`Buffering` 状态、Seek、Pause、Duration、0.25x~4.0x 倍速 |
| **本地文件** | `C:\Videos\demo.mp4`<br/>`file:///home/user/test.mkv` | `FfmpegMediaPlayer` | 本地高速 I/O、Seek、Pause、Duration、0.25x~4.0x 倍速 |
| **HLS 直播流** | `http://.../live.m3u8` | `FfmpegMediaPlayer` | 异步切片预取、音频防欠载、直播时钟同步与自动重连 |
| **RTSP 监控流** | `rtsp://camera.local:554/stream` | `FfmpegMediaPlayer` | TCP/UDP/HTTP(S) 隧道、`LatencyMode.Low` 低延迟、自动重连与多视图共享 |
| **WebRTC 实时流** | `https://.../whep`<br/>`ws://.../api/ws`<br/>`webrtc://...` | `WebRtcMediaPlayer` | WHEP/WHIP/go2rtc/Direct SDP 协商、超低延迟互动直播与 NACK/PLI 恢复 |
| **本地 USB 采集设备** | `capture://video/0`<br/>`capture://video/device?deviceId=...`<br/>`capture://video/device?usbPort=1` | `CaptureMediaPlayer` | Windows（Media Foundation 默认 / 可选 WinUSB UVC）与 Linux（V4L2）本地采集、自定义缩放输出、硬件纹理直出、伴随音频、多视图共享与热拔插重连 |

HTTP 点播的实际 Seek 能力取决于服务器是否支持随机访问及媒体容器索引；首次 Seek 失败会报告错误并关闭当前媒体的 Seek 能力。WebRTC 当前内置 G.711 PCMA/PCMU 音频解码。

> 本地 USB 采集（`FrameFlux.Capture`）默认使用系统原生驱动（Windows Media Foundation / Linux V4L2），支持 `width` / `height` / `fps` / `format`、自定义输出分辨率缩放及按 USB 物理端口（`usbPort` / `usbHub`）定位设备。Windows 平台另提供**显式可选**的用户态 WinUSB UVC 采集后端（`backend=winusb`，支持自定义 `alt`、`maxPacketSize`、`maxBandwidthMbps`、`allowAltFallback` 及需管理员权限的 `autoBindWinUsb` / `WindowsWinUsbDeviceBinder`）；完整参数与风险说明请参阅 [src/FrameFlux.Capture/README.md](src/FrameFlux.Capture/README.md)。

---

### 呈现模式与解码策略

#### 呈现模式（`MediaVideoPresentationMode`）
- **`Automatic`（默认）**：平台 GPU 呈现可用且未禁用硬件解码时自动选择 `GpuComposition`，否则回退 `SoftwareBitmap`。
- **`GpuComposition`**：将显卡解码后的 GPU 纹理直接共享给 WPF / Avalonia UI 合成引擎，零 CPU 拷贝且**支持在其上方叠加原生 XAML/AXAML 浮层**。
- **`NativeSurface`**：使用独立原生交换链/子窗口（DirectX SwapChain / X11 Visual / Android SurfaceView）直接呈现，延迟最低，但不支持上层 UI 浮层覆盖。
- **`SoftwareBitmap`**：写入软件位图渲染，兼容无 GPU 加速环境与便携快照。

#### 解码策略（`MediaVideoDecodingPolicy`）
- `Automatic`：在 Windows / Linux / Android 上默认倾向硬件解码，失败自动回退软解。
- `HardwarePreferred`：优先硬件解码，初始化或运行时不可用时平滑回退软解。
- `HardwareRequired`：强制硬件解码，硬件不可用时直接报错。
- `SoftwareOnly`：强制仅使用 CPU 软解。

---

## 文档导航

- **[docs/USER_GUIDE.md](docs/USER_GUIDE.md)**：完整使用手册（能力全景、NuGet 包选型表、全量 `MediaOpenOptions` 参数参考、FFmpeg/WebRTC/Capture 详解、统一路由、多视图同源共享、WPF/Avalonia 全平台集成、无 UI 扩展与排错清单）。
- **模块专题文档**：
  - [FrameFlux.FFmpeg](src/FrameFlux.FFmpeg/README.md) · [FrameFlux.WebRtc](src/FrameFlux.WebRtc/README.md) · [FrameFlux.Capture](src/FrameFlux.Capture/README.md)
  - [FrameFlux.Wpf](src/FrameFlux.Wpf/README.md) · [FrameFlux.Avalonia](src/FrameFlux.Avalonia/README.md) · [Avalonia Demo](examples/FrameFlux.Demo.Avalonia/README.md) · [发布指南](docs/RELEASING.md)

---

## 示例程序运行

仓库内置演示 Demo，涵盖多后端切换、模式切换、倍速/音量控制、本地摄像头与底层诊断展示：

```powershell
# 运行 WPF 示例 (Windows)
dotnet run --project examples/FrameFlux.Demo.Wpf

# 运行 Avalonia 跨平台桌面示例 (Windows / Linux)
dotnet run --project examples/FrameFlux.Demo.Avalonia.Desktop
# 发布 Avalonia Windows x64 NativeAOT 桌面示例
dotnet publish examples/FrameFlux.Demo.Avalonia.Desktop -c Release -p:EnableNativeAot=true -p:DesktopRuntimeIdentifier=win-x64

# 构建 Android 示例
dotnet build examples/FrameFlux.Demo.Avalonia.Android -c Release -p:FrameFluxAllowUnsupportedAndroidPageAlignment=true
```

---

## 构建与测试

编译整个解决方案：
```powershell
dotnet build FrameFlux.slnx -c Release -p:FrameFluxAllowUnsupportedAndroidPageAlignment=true
```

运行各模块自动化单元测试（包含会话生命周期、时钟同步、预读机制、WebRTC 信令/解码、本地 USB 采集与呈现策略）：
```powershell
dotnet test tests/FrameFlux.FFmpeg.Tests/FrameFlux.FFmpeg.Tests.csproj -c Release
dotnet test tests/FrameFlux.WebRtc.Tests/FrameFlux.WebRtc.Tests.csproj -c Release
dotnet test tests/FrameFlux.Capture.Tests/FrameFlux.Capture.Tests.csproj -c Release
dotnet test tests/FrameFlux.Presentation.Api.Tests/FrameFlux.Presentation.Api.Tests.csproj -c Release
```

---

## 许可证

本项目托管代码基于 [MIT License](LICENSE) 协议开源。第三方依赖及 LGPL-3.0-or-later FFmpeg 原生组件许可说明请参阅 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
