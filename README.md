<div align="center">

# FrameFlux

**面向 .NET 生态的现代化、高性能、跨平台多媒体播放与本地采集框架**

[![NuGet](https://img.shields.io/nuget/v/FrameFlux.Abstractions?label=NuGet&color=0078D4)](https://www.nuget.org/packages/FrameFlux.Abstractions)
[![License: MIT](https://img.shields.io/badge/License-MIT-22C55E.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-8.0%20%7C%2010.0%20%7C%20netstandard2.1-512BD4.svg)](https://dotnet.microsoft.com/)
[![Platforms](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20Android-0EA5E9.svg)](#-包选型与架构)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-Compatible-F59E0B.svg)](#-示例运行与构建测试)

[📖 完整使用手册](docs/USER_GUIDE.md) · [⚡ 快速上手](#-快速上手) · [📦 包选型与架构](#-包选型与架构) · [🖥️ 示例与测试](#-示例运行与构建测试) · [📝 变更日志](CHANGELOG.md)

</div>

---

**FrameFlux** 将 **协议与解码引擎**、**平台硬件呈现** 与 **UI 控件** 彻底解耦，提供 **FFmpeg**、**WebRTC** 与 **本地 USB 采集（Capture）** 三大统一引擎，支持 **WPF**、**Avalonia（Windows / Linux / Android）**、**AwAUI（Windows / Linux / Android）** 以及 **无界面后台服务**。

> [!TIP]
> 想一次看全所有能力、NuGet 包组合、`MediaOpenOptions` 全量默认值、多视图同源共享、单控件多协议路由、自定义输出接口与排错指南？直接查阅 **[📖 FrameFlux 完整使用手册（docs/USER_GUIDE.md）](docs/USER_GUIDE.md)**。

---

## ✨ 核心特性

| 能力维度 | 核心特性 |
| --- | --- |
| **🎬 三引擎统一契约** | **FFmpeg**（本地文件、HTTP/HTTPS 点播、HLS、RTSP/RTSPS，兼容 FFmpeg 6/7/8/9 ABI）、**WebRTC**（WHEP、WHIP 推流、双向语音对讲、go2rtc WebSocket 含被动 ICE TCP、`webrtc://`、Direct SDP/JSON、Opus/G.711、自动重连与同源共享）、**本地 USB 采集**（Windows Media Foundation / 可选 WinUSB UVC + WASAPI，Linux V4L2 + DMA-BUF + ALSA）。 |
| **🔀 统一路由与同源共享** | `FrameFlux.Abstractions` 内置 `RoutingMediaPlayerFactory` 让单个 `MediaView` 自动按 URI 分发到不同引擎；`MediaSessionSharingMode.Shared` 支持 FFmpeg、WebRTC 与 Capture 多视图共享同一物理流。 |
| **🚀 全平台硬件零拷贝与显存分级** | **Windows**：D3D11VA / 共享 D3D11 设备池、SPS 自适应 DPB 表面池、零 VEBOX 3D Pixel Shader（共享 `ID3D11VideoProcessor` 兜底）、视口分桶硬件缩放与 DXGI SwapChain；**Linux**：FFmpeg / WebRTC VAAPI 与 V4L2 DRM PRIME DMA-BUF + EGLImage、共享 X11/EGL 上下文及 AwAUI 单窗口内联透明浮层合成；**Android**：MediaCodec + `SurfaceTexture` 外部 OES / `AHardwareBuffer`（API 24+，64 位 16 KB 页对齐）；内置 `Balanced` / `HighQuality` / `LowMemory` 三档硬件显存策略，兼顾单路 4K 高清与多路监控墙；`NativeSurface` 桌面端支持透明浮层与优雅降级。 |
| **🎛️ 完整播放、录制与采集控制** | 1024 级异步预读队列、HTTP 起播/重缓冲（`Buffering`）、点播 `Completed` 语义与无缝循环（`IsLooping`）、0.25x~4.0x `atempo` 变速不变调、毫秒级 Seek、自动解析旋转角与水平镜像、三引擎流录制（FFmpeg/WebRTC 零重编码复写、Capture 按需编码）、自定义采集输出缩放与 USB 物理端口拓扑定位。 |
| **📊 诊断与高度可扩展** | 实时暴露结构化 `MediaStreamInfo`、硬解状态、音画同步偏移、音频缓冲与重连统计、`ILoggerFactory` 与 OpenTelemetry 指标；开放 `FrameReceived` 逐帧抽帧、`MediaSnapshotPolicy.OnDemand` 零空闲开销按需快照（内置零依赖 PNG/BMP 编码）以及自定义 `IMediaVideoOutput` / `IMediaAudioOutput` / `IWebRtcVideoDecoder` / `IWebRtcAudioDecoder` / `IWebRtcAudioOutput` / `IWebRtcAudioInput` / `IWebRtcAudioEncoder`。 |

---

## 🧩 整体架构

```mermaid
flowchart LR
    subgraph UI["应用与界面层"]
        WPF["FrameFlux.Wpf<br/>MediaView"]
        AVA["FrameFlux.Avalonia<br/>MediaView"]
        AWA["FrameFlux.AwAUI<br/>MediaView"]
        HEADLESS["无界面后台 / CLI / AI 抽帧"]
    end

    subgraph CORE["统一契约与编排层"]
        ABS["FrameFlux.Abstractions<br/>IMediaPlayer · MediaSource · Options"]
        ROUTE["RoutingMediaPlayerFactory<br/>多协议路由 / Shared 同源共享"]
    end

    subgraph ENGINE["三大播放与采集引擎"]
        FF["FrameFlux.FFmpeg<br/>RTSP · HLS · HTTP · Local"]
        RTC["FrameFlux.WebRtc<br/>WHEP · WHIP · go2rtc · SDP"]
        CAP["FrameFlux.Capture<br/>Windows MF / WinUSB · Linux V4L2"]
    end

    subgraph RENDER["平台硬件呈现与音频输出"]
        WIN["Windows<br/>D3D11 / DXGI · WASAPI"]
        LIN["Linux<br/>VAAPI · DMA-BUF · EGL · ALSA"]
        AND["Android<br/>MediaCodec · OES · AudioTrack"]
    end

    WPF & AVA & AWA & HEADLESS --> ABS --> ROUTE
    ROUTE --> FF & RTC & CAP
    FF & RTC & CAP --> WIN & LIN & AND
```

---

## 🌐 支持的媒体源与协议

| 源类型 | URI / 来源示例 | 引擎 | 核心能力 |
| --- | --- | --- | --- |
| **本地文件与在线点播** | `C:\Videos\demo.mp4`<br/>`https://.../video.mp4` | `FfmpegMediaPlayer` | 异步预读、`Buffering` 状态、暂停、Seek、Duration、0.25x~4.0x 变速不变调 |
| **RTSP / RTSPS 监控流** | `rtsp://camera.local:554/stream` | `FfmpegMediaPlayer` | TCP / UDP / HTTP(S) 隧道、`LatencyMode.Low`、自动重连、多视图同源共享 |
| **HLS 直播流** | `https://.../live/index.m3u8` | `FfmpegMediaPlayer` | 1024 级异步预取、防欠载音频缓冲、长时音画时钟漂移恢复 |
| **WebRTC 实时流** | `https://.../whep` · `webrtc://...`<br/>`ws://.../api/ws?src=cam1` | `WebRtcMediaPlayer` | WHEP / WHIP / go2rtc（UDP & 被动 ICE TCP）/ Direct SDP、RTCP NACK & PLI 恢复 |
| **本地 USB 采集设备** | `capture://video/0`<br/>`capture://video/device?usbPort=1` | `CaptureMediaPlayer` | Windows（MF 默认 / 可选 WinUSB UVC）与 Linux（V4L2）、自定义缩放、伴随音频、热拔插重连 |

> [!NOTE]
> HTTP 点播的实际 Seek 能力取决于服务端是否支持随机读取与容器索引；WebRTC 内置 Opus（复用 FFmpeg `libavcodec`）与 G.711 PCMA/PCMU 音频解码，并支持按 `MediaReconnectOptions` 断线重连与多视图同源共享。本地 USB 采集默认采用系统原生驱动，Windows 平台另提供显式可选的用户态 WinUSB UVC 后端，完整参数与注意事项请参阅 [FrameFlux.Capture 说明](src/FrameFlux.Capture/README.md)。

---

## 📦 包选型与架构

> **版本解耦策略**：13 个托管包随框架版本同步发布（当前 **`0.4.0`**，MIT 许可）；3 个可选原生 FFmpeg 资产包（`FrameFlux.FFmpeg.NativeAssets.*`，当前 **`9.0.1.2`**，FFmpeg 9.0.1，LGPL-3.0-or-later，全部 4 个 Linux 架构均已统一降至 GLIBC 2.17 基线）仅在原生二进制升级或新增架构时独立发布，升级托管包无需重复下载原生库。

### 按目标平台快速选包

| 目标平台 | UI / 契约包（`0.4.0`） | 按需选择引擎包（`0.4.0`） | 平台渲染与原生 FFmpeg 包 |
| --- | --- | --- | --- |
| **WPF（Windows）** | `FrameFlux.Wpf` | `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` / `FrameFlux.Capture` | `FrameFlux.FFmpeg.NativeAssets.Windows`（`9.0.1.2`） |
| **Avalonia（Windows）** | `FrameFlux.Avalonia` | 同上 | `FrameFlux.Avalonia.Windows`（`0.4.0`）+ `NativeAssets.Windows`（`9.0.1.2`） |
| **Avalonia（Linux）** | `FrameFlux.Avalonia` | 同上 | `FrameFlux.Avalonia.Linux`（`0.4.0`）+ `NativeAssets.Linux`（`9.0.1.2`） |
| **Avalonia（Android API 24+）** | `FrameFlux.Avalonia` | `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` | `FrameFlux.Avalonia.Android`（`0.4.0`）+ `NativeAssets.Android`（`9.0.1.2`） |
| **AwAUI（Windows / Linux / Android，.NET 10）** | `FrameFlux.AwAUI`（内置三端渲染） | 按平台选 `FFmpeg` / `WebRtc` / `Capture` | 对应平台 `NativeAssets.*`（`9.0.1.2`） |
| **无 UI 后台 / 服务 / CLI** | `FrameFlux.Abstractions` | `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` / `FrameFlux.Capture` | 按需引用对应平台 `NativeAssets.*`（仅用本地采集时无需 FFmpeg 包） |

<details>
<summary><b>展开查看全部 16 个 NuGet 包清单与模块职责</b></summary>

| 模块目录 | NuGet 包 | 说明 |
| --- | --- | --- |
| `src/FrameFlux.Abstractions` | `FrameFlux.Abstractions` | 核心契约：`IMediaPlayer`、`RoutingMediaPlayerFactory`、`MediaSource`、`MediaOpenOptions`、`MediaStreamInfo`、能力、诊断与帧租约（`net8.0` / `netstandard2.1`）。 |
| `src/FrameFlux.FFmpeg` | `FrameFlux.FFmpeg` | FFmpeg 独立播放引擎：解复用、音视频解码、时钟同步、预读缓冲、循环/完成状态与共享会话（不含原生二进制）。 |
| `src/FrameFlux.WebRtc` | `FrameFlux.WebRtc` | 基于 SIPSorcery 的 WebRTC 实时引擎，支持 WHEP、WHIP、go2rtc、Direct SDP/JSON、Opus/G.711、自动重连与同源共享。 |
| `src/FrameFlux.Capture` | `FrameFlux.Capture` | Windows（MF / 可选 WinUSB UVC + WASAPI）与 Linux（V4L2 + ALSA）本地采集引擎（`net8.0` / `netstandard2.1`）。 |
| `src/FrameFlux.FFmpeg.Android` | `FrameFlux.FFmpeg.Android` | Android MediaCodec 硬件解码器，承接 FFmpeg 解复用的 H.264/HEVC 帧。 |
| `src/FrameFlux.Presentation` | `FrameFlux.Presentation` | UI 控件共享的生命周期调度、呈现策略与故障回退组件。 |
| `src/FrameFlux.Rendering.Windows` | `FrameFlux.Rendering.Windows` | Windows 共享 D3D11 视频处理、共享纹理合成与 DXGI SwapChain 管线。 |
| `src/FrameFlux.Wpf` | `FrameFlux.Wpf` | WPF 媒体控件 `MediaView`（支持子元素浮层、`GpuComposition` / `NativeSurface` / `SoftwareBitmap`）。 |
| `src/FrameFlux.Avalonia` | `FrameFlux.Avalonia` | Avalonia 跨平台媒体控件 `MediaView`（支持 `Overlay` 浮层）。 |
| `src/FrameFlux.Avalonia.Windows` | `FrameFlux.Avalonia.Windows` | Avalonia Windows D3D11 直接 GPU 绘制与原生交换链后端。 |
| `src/FrameFlux.Avalonia.Linux` | `FrameFlux.Avalonia.Linux` | Avalonia Linux EGL / VAAPI DMA-BUF 与 X11 原生后端。 |
| `src/FrameFlux.Avalonia.Android` | `FrameFlux.Avalonia.Android` | Avalonia Android MediaCodec / SurfaceTexture OES 零拷贝后端。 |
| `src/FrameFlux.AwAUI` | `FrameFlux.AwAUI` | AwAUI 跨平台媒体控件 `MediaView` 与全平台硬件渲染后端（Windows D3D11、Linux DMA-BUF/X11 单窗口内联浮层、Android HardwareBuffer/SurfaceView，`net10.0` / `net10.0-android`）。 |
| `src/FrameFlux.FFmpeg.NativeAssets.*` | `Windows` / `Linux` / `Android` | 覆盖 11 个 RID 的 FFmpeg 9.0.1 原生共享库（独立版本 `9.0.1.2` 发布，LGPL-3.0-or-later；全部 4 个 Linux 架构均为 GLIBC 2.17 基线）。 |

</details>

---

## ⚡ 快速上手

### 1. WPF 集成

```xml
<!-- .csproj -->
<PackageReference Include="FrameFlux.Wpf" Version="0.4.0" />
<PackageReference Include="FrameFlux.FFmpeg" Version="0.4.0" />
<PackageReference Include="FrameFlux.FFmpeg.NativeAssets.Windows" Version="9.0.1.2" />
```

```xml
<!-- MainWindow.xaml -->
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:ff="clr-namespace:FrameFlux.Wpf;assembly=FrameFlux.Wpf"
        Title="FrameFlux Player" Height="600" Width="900">
    <ff:MediaView x:Name="Player"
                  AutoPlay="False"
                  PresentationMode="GpuComposition"
                  Stretch="Uniform" />
</Window>
```

```csharp
using FrameFlux;
using FrameFlux.FFmpeg;

Player.PlayerFactory = new FfmpegMediaPlayerFactory();
Player.OpenOptions = new MediaOpenOptions
{
    Network = new MediaNetworkOptions { Transport = MediaTransport.Tcp, LatencyMode = MediaLatencyMode.Default },
    Video   = new MediaVideoOptions   { DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred }
};

Player.Source = MediaSource.Parse("https://example.com/videos/sample.mp4");
await Player.StartAsync();
```

### 2. Avalonia 跨平台集成

```csharp
// Program.cs（桌面端）
public static AppBuilder BuildAvaloniaApp()
    => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .UseFrameFluxWindows()   // Windows D3D11
        .UseFrameFluxLinux();    // Linux EGL / DMA-BUF
        // Android 宿主在 MainActivity 中调用 .UseFrameFluxAndroid()
```

```xml
<!-- MainView.axaml（支持通过 Overlay 属性在视频上方叠加 UI） -->
<UserControl xmlns="https://github.com/avaloniaui"
             xmlns:ff="clr-namespace:FrameFlux.Avalonia;assembly=FrameFlux.Avalonia">
    <ff:MediaView x:Name="Player"
                  PresentationMode="Automatic"
                  Stretch="Uniform" />
</UserControl>
```

### 3. AwAUI 跨平台集成（Windows / Linux / Android）

```csharp
// Program.cs（桌面端）或 MainActivity.ConfigureApp（Android）
using AwAUI.Desktop;
using FrameFlux.AwAUI;

return AwAppBuilder.Create()
    .UseFrameFlux()
    .Run<MainPage>(args);
```

```xml
<!-- MainPage.awaui -->
<MediaView Controller="@_controller"
           PlayerFactory="@_playerFactory"
           Source="@_source.Value"
           PresentationMode="@_presentationMode.Value"
           Stretch="@_stretch.Value"
           AutoPlay="true"
           Style="width: 100%; height: 100%;" />
```

### 4. 单控件多协议路由 & 无 UI 后台抽帧

<details>
<summary><b>展开查看 RoutingMediaPlayerFactory 多协议路由与后台抽帧代码</b></summary>

```csharp
using FrameFlux;
using FrameFlux.Capture;
using FrameFlux.FFmpeg;
using FrameFlux.WebRtc;

// 单控件自动路由 capture://、WebRTC 与 FFmpeg 源
Player.PlayerFactory = new RoutingMediaPlayerFactory(
    fallbackFactory: new FfmpegMediaPlayerFactory(),
    new MediaPlayerRoute(CaptureSource.IsCaptureSource, CaptureMediaPlayerFactory.Instance),
    new MediaPlayerRoute(WebRtcSource.IsWebRtcSource, WebRtcMediaPlayerFactory.Instance));
```

```csharp
// 无界面后台抽帧与快照（不依赖任何 UI 框架）
await using IMediaPlayer player = new FfmpegMediaPlayer();
player.FrameReceived += (_, frame) =>
    Console.WriteLine($"Frame #{frame.Sequence}: {frame.Width}x{frame.Height} ({frame.PixelFormat})");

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

if (player.Capabilities.CanSeek) await player.SeekAsync(TimeSpan.FromSeconds(30));
if (player.Capabilities.CanChangePlaybackRate) player.PlaybackRate = 1.5;
var snapshot = await player.CaptureSnapshotAsync();
```

</details>

---

## 🎨 呈现模式与解码策略

| 呈现模式（`MediaVideoPresentationMode`） | 特点 | 浮层支持 | 推荐场景 |
| --- | --- | :---: | --- |
| `Automatic`（默认） | 硬件呈现可用时选 `GpuComposition`，否则选 `SoftwareBitmap` | ✅ | 绝大多数业务默认推荐 |
| `GpuComposition` | 零 CPU 回读 GPU 纹理共享合成 | ✅ | 需要叠加控制条、字幕、识别框等 UI |
| `NativeSurface` | 原生子窗口 / 独立交换链，最低合成开销 | ⚠️ 条件支持（桌面透明浮窗，否则自动降级） | 追求最低合成开销的画面展示 |
| `SoftwareBitmap` | CPU `Bgra32` 软件位图渲染 | ✅ | 无 GPU 环境或便携截图与兼容性兜底 |

> 解码策略（`MediaVideoDecodingPolicy`）与呈现模式解耦配置：`Automatic`（平台默认偏向硬解）、`HardwarePreferred`（硬解优先，失败自动回退软解）、`HardwareRequired`（强制硬解）、`SoftwareOnly`（强制软解）。硬件显存与多路缩放可通过 `MediaVideoOptions.HardwareMemoryProfile`（`Balanced` 默认 / `HighQuality` / `LowMemory`）一键切换，并支持 `HardwareDeviceSharing`、`CompositionScalingMode` 与 `ExtraHardwareFrames` 精细覆写。

---

## 📚 文档导航

| 文档 | 内容说明 |
| --- | --- |
| **[📖 完整使用手册](docs/USER_GUIDE.md)** | 全量能力全景、包选型矩阵、`MediaOpenOptions` 参数默认值表、三引擎用法、多视图同源共享、自定义扩展与排错指南 |
| **引擎模块文档** | [FrameFlux.Abstractions](src/FrameFlux.Abstractions/README.md) · [FrameFlux.FFmpeg](src/FrameFlux.FFmpeg/README.md) · [FrameFlux.WebRtc](src/FrameFlux.WebRtc/README.md) · [FrameFlux.Capture](src/FrameFlux.Capture/README.md) · [FrameFlux.FFmpeg.Android](src/FrameFlux.FFmpeg.Android/README.md) |
| **UI 与渲染文档** | [FrameFlux.Wpf](src/FrameFlux.Wpf/README.md) · [FrameFlux.Avalonia](src/FrameFlux.Avalonia/README.md) · [Avalonia.Windows](src/FrameFlux.Avalonia.Windows/README.md) · [Avalonia.Linux](src/FrameFlux.Avalonia.Linux/README.md) · [Avalonia.Android](src/FrameFlux.Avalonia.Android/README.md) · [FrameFlux.AwAUI](src/FrameFlux.AwAUI/README.md) |
| **示例与发版文档** | [WPF 示例](examples/FrameFlux.Demo.Wpf/README.md) · [Avalonia 示例](examples/FrameFlux.Demo.Avalonia/README.md) · [AwAUI 示例](examples/FrameFlux.Demo.AwAUI/README.md) · [发布指南](docs/RELEASING.md) · [变更日志](CHANGELOG.md) |

---

## 🖥️ 示例运行与构建测试

```powershell
# 运行示例程序
dotnet run --project examples/FrameFlux.Demo.Wpf
dotnet run --project examples/FrameFlux.Demo.Avalonia.Desktop
dotnet run --project examples/FrameFlux.Demo.AwAUI.Desktop

# 发布 Avalonia / AwAUI Windows x64 NativeAOT 桌面示例
dotnet publish examples/FrameFlux.Demo.Avalonia.Desktop -c Release -p:EnableNativeAot=true -p:DesktopRuntimeIdentifier=win-x64
dotnet publish examples/FrameFlux.Demo.AwAUI.Desktop -c Release -p:EnableNativeAot=true -p:DesktopRuntimeIdentifier=win-x64

# 编译全量解决方案（含 Android 示例）
dotnet build FrameFlux.slnx -c Release -p:FrameFluxAllowUnsupportedAndroidPageAlignment=true

# 运行自动化单元测试
dotnet test tests/FrameFlux.FFmpeg.Tests/FrameFlux.FFmpeg.Tests.csproj -c Release
dotnet test tests/FrameFlux.WebRtc.Tests/FrameFlux.WebRtc.Tests.csproj -c Release
dotnet test tests/FrameFlux.Capture.Tests/FrameFlux.Capture.Tests.csproj -c Release
dotnet test tests/FrameFlux.AwAUI.Tests/FrameFlux.AwAUI.Tests.csproj -c Release
dotnet test tests/FrameFlux.Presentation.Api.Tests/FrameFlux.Presentation.Api.Tests.csproj -c Release
```

---

## 📄 许可证

本项目托管代码基于 **[MIT License](LICENSE)** 协议开源；第三方依赖与可选的 LGPL-3.0-or-later FFmpeg 原生组件许可声明请参阅 **[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)**。
