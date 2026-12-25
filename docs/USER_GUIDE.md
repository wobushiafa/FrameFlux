# FrameFlux 完整使用手册

> 本文档面向希望全面了解与集成 **FrameFlux** 的 .NET 开发者，系统介绍框架的**全部核心能力、三大播放引擎（FFmpeg / WebRTC / 本地 USB 采集）、多引擎统一路由、多视图同源共享、全平台 UI 集成（WPF / Avalonia / AwAUI）、无界面后台处理与自定义扩展点**。

## 目录

1. [能力全景与 NuGet 包选型](#1-能力全景与-nuget-包选型)
2. [核心抽象与统一播放契约（FrameFlux.Abstractions）](#2-核心抽象与统一播放契约framefluxabstractions)
3. [FFmpeg 媒体引擎（FrameFlux.FFmpeg）](#3-ffmpeg-媒体引擎framefluxffmpeg)
4. [WebRTC 实时引擎（FrameFlux.WebRtc）](#4-webrtc-实时引擎framefluxwebrtc)
5. [本地 USB 视频与音频采集（FrameFlux.Capture）](#5-本地-usb-视频与音频采集framefluxcapture)
6. [多引擎统一路由与多视图同源共享](#6-多引擎统一路由与多视图同源共享)
7. [UI 控件与平台渲染集成（WPF / Avalonia / AwAUI）](#7-ui-控件与平台渲染集成wpf--avalonia--awaui)
8. [无界面后台拉流、逐帧提取与自定义扩展](#8-无界面后台拉流逐帧提取与自定义扩展)
9. [常见问题与排查清单](#9-常见问题与排查清单)

---

## 1. 能力全景与 NuGet 包选型

### 1.1 FrameFlux 能做什么

FrameFlux 将**协议与解码引擎**、**硬件纹理与音频渲染**、**UI 控件**彻底解耦，所有引擎实现同一套 `IMediaPlayer` 契约，可自由组合：

| 使用场景 | 协议 / 来源 | 引擎 | 支持平台 | 核心能力 |
| --- | --- | --- | --- | --- |
| **本地文件与在线点播** | 本地路径、`file://`、`http://`、`https://`（MP4/MKV/MOV/WebM/TS/FLV 等） | `FfmpegMediaPlayer` | Windows / Linux / Android / `.NET Standard 2.1` | 异步预读缓冲、`Buffering` 状态、暂停、`Duration`、毫秒级 `SeekAsync`、0.25x~4.0x 变速不变调（`atempo`）、硬件解码 |
| **RTSP/RTSPS 监控直播** | `rtsp://`、`rtsps://` | `FfmpegMediaPlayer` | Windows / Linux / Android / `.NET Standard 2.1` | TCP / UDP / HTTP(S) 隧道传输、`LatencyMode.Low` 低延迟、指数退避+抖动自动重连、多视图共享同源流 |
| **HLS 直播流** | `http(s)://.../*.m3u8` | `FfmpegMediaPlayer` | Windows / Linux / Android / `.NET Standard 2.1` | 1024 级异步包预取、音频防欠载缓冲、长时音画时钟漂移自动恢复 |
| **WebRTC 超低延迟互动流** | WHEP、WHIP、`webrtc://`、go2rtc WebSocket（含被动 ICE TCP）、Direct SDP / JSON | `WebRtcMediaPlayer` | Windows / Linux / Android / `.NET Standard 2.1` | H.264 / H.265 / VP8 / VP9 / AV1 / JPEG 视频，G.711 PCMA/PCMU 音频，RTCP NACK/PLI 关键帧恢复，有界防阻塞解码队列 |
| **本地 USB 摄像头与采集卡** | `capture://video/<index>`、`deviceId`、物理 `usbPort`/`usbHub` | `CaptureMediaPlayer` | Windows / Linux | Windows Media Foundation（默认）+ 可选用户态 WinUSB UVC；Linux V4L2 + DMA-BUF + TurboJPEG；自定义输出缩放、伴随音频、多视图共享与热拔插重连 |
| **单控件混合播放多协议** | 任意上述 URI 混合切换 | `RoutingMediaPlayerFactory` | 全平台 | 按 URI 规则自动路由至 FFmpeg / WebRTC / Capture，UI 层无需关心底层引擎差异 |
| **无界面后台 / 视觉分析** | 任意上述媒体源 | 任意 `IMediaPlayer` | 全平台 | `FrameReceived` 逐帧 BGRA32 回调、`CaptureSnapshotAsync` 快照、自定义 `IMediaVideoOutput` / `IMediaAudioOutput` |

### 1.2 NuGet 包组合选型表

FrameFlux 托管包采用 **MIT** 许可；原生 FFmpeg 二进制资产包（`FrameFlux.FFmpeg.NativeAssets.*`）内置 FFmpeg 9.0.1，独立采用 **LGPL-3.0-or-later** 许可（亦可不安装资产包，自行提供合规的 FFmpeg 6/7/8/9 动态库并通过 `FFmpegHelper.RegisterFFmpeg` 指定目录）。

| 目标形态 | 必选 UI / 契约包 | 按需选择的引擎包 | 硬件渲染与原生资产包 |
| --- | --- | --- | --- |
| **WPF（Windows）** | `FrameFlux.Wpf` | `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` / `FrameFlux.Capture` | 若用 FFmpeg 或桌面端 WebRTC 解码：`FrameFlux.FFmpeg.NativeAssets.Windows`（含 `win-x64` / `win-x86` / `win-arm64`） |
| **Avalonia Desktop（Windows）** | `FrameFlux.Avalonia` | 同上 | `FrameFlux.Avalonia.Windows`（D3D11 合成）+ `FrameFlux.FFmpeg.NativeAssets.Windows` |
| **Avalonia Desktop（Linux）** | `FrameFlux.Avalonia` | 同上 | `FrameFlux.Avalonia.Linux`（EGL / DMA-BUF）+ `FrameFlux.FFmpeg.NativeAssets.Linux`（含 `linux-x64` / `linux-arm64` / `linux-x86` / `linux-arm`） |
| **Avalonia Android（API 24+）** | `FrameFlux.Avalonia` | `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` | `FrameFlux.Avalonia.Android`（自动引入/注册 `FrameFlux.FFmpeg.Android` MediaCodec 零拷贝）+ `FrameFlux.FFmpeg.NativeAssets.Android`（含 `arm64-v8a` / `x86_64` / `armeabi-v7a` NEON / `x86`） |
| **AwAUI（Windows / Linux / Android，.NET 10）** | `FrameFlux.AwAUI`（内置三端硬件呈现与浮层支持） | 按平台选 `FFmpeg` / `WebRtc` / `Capture` | 对应平台的 `FrameFlux.FFmpeg.NativeAssets.*`（全部 4 个 Linux 架构均为 glibc 2.17 基线） |
| **无 UI 后台 / 服务 / CLI** | `FrameFlux.Abstractions`（引擎包已传递引用） | `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` / `FrameFlux.Capture` | 对应平台的 `FrameFlux.FFmpeg.NativeAssets.*`（仅需本地采集时无需 FFmpeg 原生包） |
| **`.NET Standard 2.1` 共享类库** | `FrameFlux.Abstractions` | `FrameFlux.FFmpeg` / `FrameFlux.WebRtc` / `FrameFlux.Capture` | 由最终宿主应用引用平台渲染包与原生资产包 |

---

## 2. 核心抽象与统一播放契约（`FrameFlux.Abstractions`）

命名空间：`FrameFlux`

### 2.1 `MediaSource`

所有媒体源均封装为 `MediaSource`（支持 XAML 字符串类型转换 `MediaSourceTypeConverter`）：

```csharp
var fromUrl  = MediaSource.Parse("rtsp://192.168.1.100:554/stream1");
var fromFile = MediaSource.FromFile(@"C:\Videos\sample.mp4");
var fromUri  = MediaSource.FromUri(new Uri("https://example.com/live/index.m3u8"));
```

### 2.2 生命周期与状态机（`MediaPlaybackState`）

```text
Idle ──OpenAsync──▶ Opening ──▶ Ready ──PlayAsync──▶ Playing ◀──▶ Buffering / Paused
                                                        │
                                        网络/设备异常 ───┼──▶ Reconnecting ──恢复──▶ Playing
                                                        │
                                       StopAsync / 故障 ─┴──▶ Stopping ──▶ Stopped / Faulted
```

运行时可通过 `player.Capabilities` 动态判断当前媒体源支持哪些操作：

- `IsLive`：是否为直播/采集源
- `CanPause`：是否支持 `PauseAsync()`
- `CanSeek`：是否支持 `SeekAsync(TimeSpan)`（HTTP 点播若服务端不支持随机读取，首次 Seek 失败会自动降级为 `false`）
- `CanChangePlaybackRate`：是否支持修改 `PlaybackRate`（`0.25` ~ `4.0`）
- `CanCaptureSnapshots`：是否允许调用 `CaptureSnapshotAsync()`

### 2.3 `MediaOpenOptions` 全量参数参考

调用 `OpenAsync(source, options)` 或设置 `MediaView.OpenOptions` 时使用，所有值均会在打开前通过 `Validate()` 校验：

| 配置类 / 属性 | 类型 | 默认值 | 取值范围 / 说明 |
| --- | --- | --- | --- |
| `MediaOpenOptions.SessionSharing` | `MediaSessionSharingMode` | `Dedicated` | `Dedicated`（独占物理会话）或 `Shared`（同源多视图共享物理会话） |
| `MediaOpenOptions.Decryption` | `MediaDecryptionOptions?` | `null` | 可选解密配置：`Key`（十六进制默认密钥，对应 FFmpeg `decryption_key`）与 `Keys`（多轨道 `KID -> Key`，对应 FFmpeg `decryption_keys`） |
| `MediaOpenOptions.AdditionalInputOptions` | `IReadOnlyDictionary<string, string>?` | `null` | 可选后端透传输入选项（FFmpeg 写入 `avformat_open_input` 的 `AVDictionary`，如 `probesize`、`analyzeduration`、`cookies`、`http_proxy`；强类型属性优先生效） |
| `Network.Transport` | `MediaTransport` | `Automatic` | `Automatic`、`Tcp`、`Udp`、`HttpTunnel`、`HttpsTunnel`（RTSP 传输方式） |
| `Network.UserAgent` | `string?` | `null` | 自定义 HTTP/HTTPS/RTSP `User-Agent` 请求头 |
| `Network.Headers` | `IReadOnlyDictionary<string, string>?` | `null` | 附加自定义 HTTP 请求头（如 `Referer`、`Cookie`、`Authorization`）；自动按 `\r\n` 规范化拼接并去重 `User-Agent` |
| `Network.OpenTimeout` | `TimeSpan?` | `5s` | 打开超时；`null` 表示不限时，非空须 `> 0` |
| `Network.EndpointProbeTimeout` | `TimeSpan?` | `null` | 端点预探测超时；`null` 禁用，非空须 `> 0` |
| `Network.ReadTimeout` | `TimeSpan?` | `5s` | 读包超时；`null` 禁用，非空须 `> 0` |
| `Network.InitialBufferDuration` | `TimeSpan` | `3s` | `0s ~ 30s`；HTTP/HTTPS 点播首次起播缓冲时长（不影响 RTSP/HLS） |
| `Network.RebufferDuration` | `TimeSpan` | `2s` | `0s ~ 30s`；HTTP/HTTPS 点播缓冲耗尽后的重新缓冲时长 |
| `Network.LatencyMode` | `MediaLatencyMode` | `Default` | `Default` 或 `Low`（对 RTSP 等非 HLS/HTTP 源启用 `low_delay` 与低延迟队列） |
| `Network.Reconnect.IsEnabled` | `bool` | `true` | 是否在可恢复断流时自动重连（适用于 FFmpeg 直播与 Capture 热拔插） |
| `Network.Reconnect.InitialDelay` | `TimeSpan` | `3s` | `>= 0`；首次重连退避延迟 |
| `Network.Reconnect.MaximumDelay` | `TimeSpan` | `1m` | `>= InitialDelay`；指数退避延迟上限（附带随机抖动） |
| `Network.Reconnect.MaximumAttempts` | `int?` | `null` | 最大重连次数；`null` 表示无限重试 |
| `Video.DecodingPolicy` | `MediaVideoDecodingPolicy` | `Automatic` | `Automatic`（Win/Linux/Android 偏向硬解）、`SoftwareOnly`、`HardwarePreferred`（硬解失败回退软解）、`HardwareRequired`（硬解失败即报错） |
| `Video.HardwareMemoryProfile` | `MediaHardwareMemoryProfile` | `Balanced` | `Balanced`（均衡默认，共享硬件设备+紧凑表面池+源分辨率）、`HighQuality`（高冗余优先，共享设备+独立 Scratch 纹理+充裕帧池+源分辨率）、`LowMemory`（多路监控优先，共享设备+最小表面池+视口分桶硬件缩放） |
| `Video.HardwareDeviceSharing` | `MediaHardwareDeviceSharing` | `Automatic` | `Automatic`（默认走共享硬件设备，含故障自动淘汰重建）、`Shared`（多路共享硬件解码设备）、`Dedicated`（每路独立硬件设备隔离） |
| `Video.CompositionScalingMode` | `MediaCompositionScalingMode` | `Automatic` | `Automatic`（跟随 `HardwareMemoryProfile`）、`SourceResolution`（按源分辨率或 `MaximumWidth/Height` 合成）、`ViewportAdaptive`（Windows GPU 合成按控件物理像素 128px 分桶硬件缩放，放大立即生效、缩小 300ms 防抖） |
| `Video.ExtraHardwareFrames` | `int?` | `null` | `0 ~ 32`；可选显式指定硬解额外保留表面数；`null` 时按档位与 `SessionSharing` 自动选择（`Balanced` Dedicated=3/Shared=8，`HighQuality`=8，`LowMemory` Dedicated=2/Shared=4） |
| `Video.MaximumWidth` / `MaximumHeight` | `int?` | `null` | 可选分辨率上限（Windows GPU 硬件合成、CPU 软转与采集格式协商均遵循此上限，等比缩放且永不放大） |
| `Video.MaximumFrameRate` | `double?` | `null` | 可选帧率上限 |
| `Video.SnapshotPolicy` | `MediaSnapshotPolicy` | `Disabled` | `Disabled`（零回读）、`OnDemand`（按需抓单帧，空闲零开销）或 `KeepLatestFrame`（保留最新 BGRA 快照） |
| `Audio.IsEnabled` | `bool` | `true` | 是否启用音频解码与输出 |
| `Audio.GainDecibels` | `double` | `0.0` | `-60 dB ~ +24 dB`；源级前置增益，不影响操作系统全局主音量 |
| `Audio.OutputDeviceId` | `string?` | `null` | 指定平台音频输出设备 ID；`null` 跟随系统默认输出设备 |
| `Audio.BufferDuration` | `TimeSpan` | `100ms` | `10ms ~ 2s`；音频输出目标缓冲延迟（HTTP MP4/HLS 内部至少使用 500ms 以防抖动） |

### 2.4 实时诊断与可观测性（`MediaDiagnostics`）

任意时刻都可通过 `player.Diagnostics` 获取运行状态：

- **视频与性能**：`IsHardwareVideoDecodingActive`、`VideoDecoderDiagnostics`、`ReadMilliseconds`、`DecodeMilliseconds`、`PerformanceSampleCount`、`LastError`
- **音频诊断（`Diagnostics.Audio`）**：`Backend`（WASAPI / waveOut / ALSA / AudioTrack / Custom）、`OutputDeviceId`、`OutputDeviceName`、`SampleRate`、`Channels`、`ConfiguredBufferDuration`、`QueuedDuration`、`IsOperational`、`RecoveryCount`、`LastError`
- **音画同步（`Diagnostics.Synchronization`）**：`AudioPosition`、`VideoPosition`、`AudioVideoOffset`、`DroppedVideoFrames`、`DelayedVideoFrames`、`ClockResetCount`
- **重连统计（`Diagnostics.Reconnect`）**：`ConsecutiveFailures`、`TotalAttempts`、`RecoveryCount`、`NextDelay`
- **OpenTelemetry 指标与追踪**：`FrameFlux.FFmpeg` 内置 `ActivitySource("FrameFlux.FFmpeg")` 与 `Meter("FrameFlux.FFmpeg")`（暴露 `rtsp.sessions.*`、`rtsp.frames.delivered`、`rtsp.reconnect.*`、`rtsp.frame.read.duration`、`rtsp.frame.decode.duration` 等指标）。

---

## 3. FFmpeg 媒体引擎（`FrameFlux.FFmpeg`）

命名空间：`FrameFlux.FFmpeg`（Android 硬件解码扩展：`FrameFlux.FFmpeg.Android`）

### 3.1 原生库加载机制与版本支持

`FrameFlux.FFmpeg` 核心包不包含原生二进制，在运行时动态绑定 `avutil`、`swresample`、`swscale`、`avcodec`、`avformat`、`avfilter` 6 个共享库，严格校验同一主版本 ABI，支持 **FFmpeg 6 / 7 / 8 / 9**：

- **自动查找**：安装了 `FrameFlux.FFmpeg.NativeAssets.*` 后会自动搜索 `<AppBase>`、`native/`、`<RID>/native/`、`runtimes/<RID>/native/` 与系统路径。
- **Linux 重要提示**：在进程启动早期（初始化 UI 或其他多媒体库之前）调用一次 `FFmpegHelper.RegisterFFmpeg()`，确保优先加载打包的 FFmpeg 而非系统同 SONAME 库。
- **自定义 FFmpeg 目录**：

```csharp
// 在创建任何播放器前调用（每进程仅可配置一次）
FFmpegHelper.RegisterFFmpeg(@"C:\custom-ffmpeg\bin");
```

### 3.2 点播（本地文件 / HTTP / HTTPS）示例

```csharp
using FrameFlux;
using FrameFlux.FFmpeg;

var factory = new FfmpegMediaPlayerFactory();
await using var player = factory.Create();

player.StateChanged += (_, e) =>
{
    if (e.NewState == MediaPlaybackState.Buffering)
        Console.WriteLine("正在缓冲网络数据...");
};

await player.OpenAsync(
    MediaSource.Parse("https://example.com/videos/demo.mp4"),
    new MediaOpenOptions
    {
        Network = new MediaNetworkOptions
        {
            InitialBufferDuration = TimeSpan.FromSeconds(3),
            RebufferDuration = TimeSpan.FromSeconds(2),
            ReadTimeout = TimeSpan.FromSeconds(20)
        },
        Video = new MediaVideoOptions
        {
            DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred,
            SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
        }
    });

await player.PlayAsync();

// 变速不变调（0.25x ~ 4.0x，通过 libavfilter atempo 链式滤镜实现）
if (player.Capabilities.CanChangePlaybackRate)
    player.PlaybackRate = 1.5;

// 精准跳转与暂停
if (player.Capabilities.CanSeek)
    await player.SeekAsync(TimeSpan.FromSeconds(30));

if (player.Capabilities.CanPause)
    await player.PauseAsync();
```

### 3.2.1 加密媒体流解密与自定义 HTTP 请求头 / User-Agent

对于需要 CENC 解密密钥（等价于命令行 `ffmpeg -decryption_key <key> -user_agent "<UA>" -i "<play_url>"`）以及鉴权请求头（`Referer` / `Cookie` / `Authorization`）的 MP4 / fMP4 / HLS 源，可直接通过 `MediaOpenOptions` 配置（原生 Windows / Linux / Android FFmpeg 9.0.1 资产已内置 `mov` CENC 解密与 `crypto` 协议支持，且录制 `StartRecordingAsync` 将自动保存解密后的明文文件）：

```csharp
await player.OpenAsync(
    MediaSource.Parse("https://cdn.example.com/encrypted/video.mp4"),
    new MediaOpenOptions
    {
        Network = new MediaNetworkOptions
        {
            UserAgent = "MyAppPlayer/1.0",
            Headers = new Dictionary<string, string>
            {
                ["Referer"] = "https://example.com/",
                ["Authorization"] = "Bearer <token>"
            }
        },
        Decryption = new MediaDecryptionOptions
        {
            // 单密钥（十六进制，映射至 FFmpeg decryption_key）
            Key = "76a6c65c5ea762046bd749a2e632ccbb",
            // 或多轨道 KID -> Key（十六进制，映射至 FFmpeg decryption_keys）
            // Keys = new Dictionary<string, string> { ["<kid_hex>"] = "<key_hex>" }
        },
        // 可选：透传其他 FFmpeg avformat_open_input 参数
        AdditionalInputOptions = new Dictionary<string, string>
        {
            ["probesize"] = "5000000"
        }
    });
await player.PlayAsync();
```

### 3.3 RTSP / HLS 直播与并发开流限流

当大量监控通道同时启动时，可通过 `FfmpegMediaPlayerFactoryOptions.MaximumConcurrentOpenOperations` 控制并发探测与开流数（默认按 CPU 核数在 `2 ~ 4` 之间自动选择；设为 `null` 取消限制）：

```csharp
var factory = new FfmpegMediaPlayerFactory(new FfmpegMediaPlayerFactoryOptions
{
    MaximumConcurrentOpenOperations = 4,
    // 可选：注入自定义 PCM 音频输出（仅 Dedicated 会话支持）
    // AudioOutputFactory = (sampleRate, channels) => new MyCustomAudioOutput(sampleRate, channels)
});

var liveOptions = new MediaOpenOptions
{
    SessionSharing = MediaSessionSharingMode.Shared, // 多视图共享同一条拉流
    Network = new MediaNetworkOptions
    {
        Transport = MediaTransport.Tcp,
        LatencyMode = MediaLatencyMode.Low,
        OpenTimeout = TimeSpan.FromSeconds(5),
        ReadTimeout = TimeSpan.FromSeconds(5),
        Reconnect = new MediaReconnectOptions
        {
            IsEnabled = true,
            InitialDelay = TimeSpan.FromSeconds(1),
            MaximumDelay = TimeSpan.FromSeconds(30),
            MaximumAttempts = null // 持续自动重连
        }
    },
    Video = new MediaVideoOptions
    {
        DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred
    }
};
```

### 3.4 各平台硬件解码说明

- **Windows**：`D3D11VA`，支持 FFmpeg 7/8/9 x64，直接输出 `D3D11Texture` 供 WPF/Avalonia 零拷贝渲染。
- **Linux**：`VAAPI`，导出 DRM PRIME `DmaBuf` 交由 EGLImage 直通渲染，不可用时在 `HardwarePreferred` / `Automatic` 下自动回退软解。
- **Android**：`FrameFlux.FFmpeg.Android` 的 `FrameFluxAndroidMediaCodec.Register()`（调用 `UseFrameFluxAndroid()` 时自动注册）将 FFmpeg 解复用的 H.264/HEVC Annex-B 帧送入 Android `MediaCodec` 硬件解码并直出至 `SurfaceTexture` 外部 OES 纹理。

---

## 4. WebRTC 实时引擎（`FrameFlux.WebRtc`）

命名空间：`FrameFlux.WebRtc`

基于 `SIPSorcery` 实现 ICE / DTLS-SRTP / RTP / RTCP / SDP，支持多种信令方式与可插拔编解码器：

### 4.1 支持的信令与源构造（`WebRtcSource` / `WebRtcEndpointResolver`）

| 源形式 | 示例 | 识别为 |
| --- | --- | --- |
| WHEP 端点 | `WebRtcSource.FromWhep("https://host/stream/whep")` 或 `webrtc://host/stream/whep` | `WebRtcEndpointKind.Whep`（关闭时自动 HTTP `DELETE` 清理会话） |
| WHIP 端点 | `https://host/stream/whip` | `WebRtcEndpointKind.Whip` |
| go2rtc WebSocket | `ws://host:1984/api/ws?src=cam1` 或 `http://host:1984/stream.html?src=cam1` | `WebRtcEndpointKind.Go2RtcWebSocket`（支持 Trickle ICE 及 RFC 4571 被动 ICE TCP 候选） |
| Direct SDP | `WebRtcSource.FromSdp("v=0\r\n...")` 或 `.sdp` 文件 | `WebRtcEndpointKind.DirectSdp` |
| JSON 配置 | `WebRtcSource.FromJson("{\"sdp\":\"...\",\"type\":\"offer\",\"iceServers\":[...]}")` 或 `.json` 文件 | `WebRtcEndpointKind.JsonConfig` |

### 4.2 配置项（`WebRtcPlayerOptions`）与示例

```csharp
using FrameFlux;
using FrameFlux.WebRtc;
using SIPSorcery.Net;

var webRtcFactory = new WebRtcMediaPlayerFactory(new WebRtcPlayerOptions
{
    IceServers = [new RTCIceServer { urls = "stun:stun.l.google.com:19302" }],
    AuthToken = "optional-bearer-token",
    CustomHeaders = { ["X-Client"] = "FrameFlux" },
    SignalingTimeout = TimeSpan.FromSeconds(30),
    VideoRtpReorderTimeout = TimeSpan.FromMilliseconds(80), // 设为 Zero 可关闭乱序重排
    MaxPendingVideoFrames = 64,                             // 有界解码队列，防止慢解码阻塞网络接收
    MaxPendingVideoBytes = 16 * 1024 * 1024,
    MaxPendingVideoAge = TimeSpan.FromSeconds(2),
    // 可选：注入自定义视频解码器或音频输出
    // VideoDecoder = new MyCustomWebRtcVideoDecoder(),
    // AudioOutput = new MyCustomWebRtcAudioOutput()
});

await using var player = (WebRtcMediaPlayer)webRtcFactory.Create();
player.AudioSamplesReceived += (_, pcm16) =>
{
    // 可实时订阅解码后的 G.711 -> 16-bit PCM 音频样本
};

await player.OpenAsync(WebRtcSource.FromWhep("https://example.com/live/whep"));
await player.PlayAsync();

// 需要时可主动向远端发送 RTCP PLI 请求关键帧
player.RequestKeyFrame();
```

### 4.3 音视频解码说明

- **视频**：协商 H.264 / H.265 / VP8 / VP9 / AV1 / JPEG，支持 `MediaVideoOptions.MaximumWidth` / `MaximumHeight` / `MaximumFrameRate` 约束。桌面端通过 `FfmpegWebRtcVideoDecoder` 动态加载 FFmpeg 解码（Windows 支持 D3D11VA 直出 `D3D11Texture`，Linux 支持 VAAPI 共享硬件设备池与 DRM PRIME DMA-BUF 直出，不可用时自动回退 CPU 软解）；Android 端 H.264/H.265 默认优先使用 `MediaCodec` 硬件解码直出 Surface，其余编码自动回退至 FFmpeg 或自定义 `IWebRtcVideoDecoder`。
- **音频**：支持 **Opus**（通过 `FfmpegWebRtcOpusAudioDecoder` 复用已加载的 FFmpeg `libavcodec`，无 FFmpeg 时自动回退，或通过 `WebRtcPlayerOptions.AudioDecoder` 注入自定义 `IWebRtcAudioDecoder`）与零分配 `G711Decoder`（PCMA / PCMU），并支持 `MediaAudioOptions.GainDecibels`、`OutputDeviceId` 与 `BufferDuration`。默认输出分别为 Windows `waveOut`、Linux `ALSA`、Android `AudioTrack`，也可通过 `IWebRtcAudioOutput` 替换。
- **自动重连与同源共享**：遵循 `MediaNetworkOptions.Reconnect` 进行指数退避断线重连（通过 `Diagnostics.Reconnect` 暴露状态），并支持 `MediaSessionSharingMode.Shared` 多视图共享同一物理 WebRTC 连接。

### 4.4 双向对讲（音频回传）与 WHIP 推流

所有上行能力均遵循**“不用即零开销”**原则：默认 `AudioDirection` 与 `VideoDirection` 均为 `WebRtcMediaDirection.ReceiveOnly`，不打开麦克风、不加载编码器、不产生额外线程或带宽。

- **双向语音对讲 / 按键说话（Push-to-Talk）**：
  ```csharp
  var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
  {
      AudioDirection = WebRtcMediaDirection.SendReceive, // 协商 audio sendrecv
      // 可选：指定麦克风设备名或索引，或注入自定义 IWebRtcAudioInput / IWebRtcAudioEncoder
      AudioInputDeviceId = null
  });

  await player.OpenAsync(WebRtcSource.FromWhep("https://example.com/cam1/whep"));
  await player.PlayAsync();

  // 此时尚未开启麦克风（零采集开销）；按下对讲键时才按需打开麦克风与编码器：
  await player.StartAudioTransmitAsync();

  // 或直接推送自定义 16-bit PCM（例如 TTS 语音播报）：
  player.SendAudioSamples(pcmSamples, sampleRate: 48000, channels: 1);

  // 松开对讲键立即释放麦克风句柄并重置编码器：
  await player.StopAudioTransmitAsync();
  ```
  内置编码器按 SDP 协商结果懒加载：协商为 **Opus** 时使用 `FfmpegWebRtcOpusAudioEncoder`（20ms 低延迟实时帧），协商为 **PCMA / PCMU** 时使用纯托管零依赖 `G711WebRtcAudioEncoder`；默认采集后端分别为 Windows `NAudio.WinMM` (`WaveInEvent`)、Linux `ALSA` (`libasound.so.2`)、Android `AudioRecord`。
- **WHIP 推流（RFC 9725）**：
  当源为 `/whip` 端点且未显式指定方向时，自动以 `SendOnly` 协商视频与音频轨道，关闭时自动向 `Location` 发送 HTTP `DELETE` 结束会话。可通过 `SendEncodedVideoFrame(durationRtpUnits, annexBFrame)` 与 `SendAudioSamples(...)` / `SendEncodedAudioFrame(...)` 推送音视频流。

---

## 5. 本地 USB 视频与音频采集（`FrameFlux.Capture`）

命名空间：`FrameFlux.Capture`

支持 **Windows**（Media Foundation 默认 + 可选用户态 WinUSB UVC + WASAPI）与 **Linux**（V4L2 + DMA-BUF + `libturbojpeg.so.0` + ALSA）。

### 5.1 枚举设备、格式与 USB 物理拓扑

```csharp
using FrameFlux.Capture;

var videoDevices = MediaCaptureDevices.GetVideoDevices(includeFormats: true);
foreach (var cam in videoDevices)
{
    Console.WriteLine(
        $"{cam.UniqueDisplayName} | Hub={cam.UsbHubInstanceId ?? "-"} | Port={cam.UsbPortNumber?.ToString() ?? "-"} | Audio={cam.PairedAudioDeviceId ?? "None"}");
    foreach (var fmt in cam.Formats)
    {
        Console.WriteLine($"  - {fmt.Width}x{fmt.Height} @ {fmt.FrameRate:F1}fps ({fmt.PixelFormat})");
    }
}

var audioDevices = MediaCaptureDevices.GetAudioDevices();
```

- 在 Windows 上，设备会自动读取 `UsbHubInstanceId` 与 1-based `UsbPortNumber` 并按物理拓扑稳定排序；多台同名设备自动按端口号去重命名（如 `USB Camera (Port 1)`、`USB Camera (Port 2)`）。

### 5.2 构造 `capture://` 源与常用参数

```csharp
// 1. 按索引打开（支持指定目标宽高、帧率、像素格式与伴随音频）
var byIndex = CaptureSource.FromDeviceIndex(
    index: 0,
    width: 1280,
    height: 720,
    frameRate: 30,
    pixelFormat: MediaCapturePixelFormat.Nv12,
    enablePairedAudio: true);

// 2. 按发现的设备信息打开，并显式控制音频模式（AutoPaired / Disabled / SpecificDevice / DefaultSystemInput）
var byDevice = CaptureSource.FromDeviceWithAudioMode(
    videoDevices[0],
    CaptureAudioMode.Disabled,
    width: 640,
    height: 480);

// 3. 按物理 USB 端口号定位（当同型号摄像头无唯一序列号时推荐）
var byPort = CaptureSource.FromUsbPort(
    usbPortNumber: 1,
    usbHubInstanceId: videoDevices[0].UsbHubInstanceId,
    width: 1280,
    height: 720);
```

- **任意自定义输出尺寸**：若指定的 `width`/`height` 不在设备原生格式列表中，引擎会选取最匹配的原生流，并在 Windows 上优先通过 Media Foundation Video Processor MFT（XVP）或池化 CPU `ResizeBgra32`（盒式平均降采样 / 双线性缩放）、在 Linux 上通过池化 CPU 缩放输出精确尺寸。
- **采集选项（`CapturePlayerOptions`）**：可全局配置默认 `PreferredWidth`/`Height`/`FrameRate`/`PixelFormat`、`EnableHardwareVideoOutput`（默认 `true`）、帧缓冲池上限（`MaxPoolBufferCount = 8`、`MaxPoolRetainedBytes = 64 MiB`），以及 Windows 可选 WinUSB UVC 参数。

### 5.3 Windows 可选用户态 WinUSB UVC 后端（进阶）

默认情况下 Windows 始终使用系统原生 Media Foundation（`usbvideo.sys`）。仅当业务侧需要显式控制 USB UVC 等时传输的 `AlternateSetting`、单微帧包大小或带宽上限时，才需主动选择 `CaptureBackendPreference.WinUsbUvc`（或 URI 参数 `backend=winusb`）：

- **无显式约束时遵循标准 UVC**：不传 `alt` / `maxPacketSize` / `maxBandwidthMbps` 时严格采用设备 `VS_PROBE` 返回的 `dwMaxPayloadTransferSize`，不做隐式降档（`AllowAlternateSettingFallback` 默认 `false`）。
- **I/O 与解码渲染解耦**：独立的等时 I/O + 组帧线程通过非阻塞、零拷贝最新帧邮箱（drop-oldest）将数据交给独立解码/缩放/GPU 上传线程，防止渲染或业务回调阻塞 USB 传输。
- **驱动管理与独占边界**：
  - 绑定到 `winusb.sys` 期间，对应摄像头接口不可同时被 Media Foundation / DirectShow / OpenCV / Windows 相机使用，且 `winusb.sys` 每接口仅允许单句柄打开。
  - 驱动切换封装在独立的 `WindowsWinUsbDeviceBinder`（`EnumerateUvcUsbDevices`、`BindToWinUsbAsync`、`RestoreNativeDriverAsync`、`RestoreAllManagedDevicesAsync`、`AcquireTemporaryBindingAsync`），采用跨进程命名互斥锁、无损追加/移除 `DeviceInterfaceGUIDs` 以及内核级 `DeleteOnClose` 跨进程租约，支持业务主进程以普通权限拉流。
  - 若在提权进程中希望由播放器按需自动绑定并在最后租约释放后恢复 `usbvideo.sys`，可显式开启 `CapturePlayerOptions.AutoManageWinUsbDriver = true`（或 URI 参数 `autoBindWinUsb=true`，默认 `false`）。

完整 `capture://` URI 参数表与代码示例请参阅 [src/FrameFlux.Capture/README.md](../src/FrameFlux.Capture/README.md)。

---

## 6. 多引擎统一路由与多视图同源共享

### 6.1 单控件多协议路由（`RoutingMediaPlayerFactory`）

使用 `FrameFlux.Abstractions` 提供的 `RoutingMediaPlayerFactory`（`FrameFlux` 命名空间，无需额外引入 `FrameFlux.Capture` 即可自由组合任意引擎），只需一个 `MediaView` 即可同时播放本地摄像头、WebRTC、RTSP、HLS 与本地文件：

```csharp
using FrameFlux;
using FrameFlux.Capture;
using FrameFlux.FFmpeg;
using FrameFlux.WebRtc;

var ffmpegFactory  = new FfmpegMediaPlayerFactory();
var webRtcFactory  = WebRtcMediaPlayerFactory.Instance;
var captureFactory = CaptureMediaPlayerFactory.Instance;

IMediaPlayerFactory unifiedFactory = new RoutingMediaPlayerFactory(
    fallbackFactory: ffmpegFactory,
    new MediaPlayerRoute(CaptureSource.IsCaptureSource, captureFactory),
    new MediaPlayerRoute(WebRtcSource.IsWebRtcSource, webRtcFactory));

// 注入到 WPF 或 Avalonia 的 MediaView
Player.PlayerFactory = unifiedFactory;
```

### 6.2 多视图共享同一物理流（`MediaSessionSharingMode.Shared`）

当界面需要同时在**主视图 + 缩略图 / 画中画 / 多分屏**展示同一路直播流或同一个 USB 摄像头时，将 `MediaOpenOptions.SessionSharing` 设为 `MediaSessionSharingMode.Shared`：

- **工作原理**：
  - `FfmpegMediaPlayerFactory`：在**同一个 Factory 实例**内按 `(Source.Uri, 流相关选项)` 引用计数复用同一条物理拉流与解码器（适用于直播源；可 Seek 点播源需使用 `Dedicated`）。
  - `WebRtcMediaPlayer`：通过进程内 `WebRtcSessionPool.Shared` 按 `(Source.Uri, 编解码/音频/认证选项)` 复用同一条物理 WebRTC 连接并向多视图扇出视频与音频帧，按订阅方输出能力自动协调 D3D11 零拷贝或 CPU 帧路径。
  - `CaptureMediaPlayer`：通过进程内 `CaptureSessionPool.Shared` 按规范化设备 ID / USB 端口及采集选项共享同一个物理摄像头会话，支持混合 `GpuComposition`、`NativeSurface` 与 `SoftwareBitmap` 视图同时消费且各自独立停止。
- **使用要点**：
  - 多个视图务必复用同一个 `FfmpegMediaPlayerFactory` 实例，并保持相同的 `Source` 与流选项。
  - 各逻辑播放器拥有独立事件和生命周期，只有当最后一个引用释放时才关闭底层物理采集/拉流连接。

```csharp
var sharedFactory = new FfmpegMediaPlayerFactory();
var sharedOptions = new MediaOpenOptions
{
    SessionSharing = MediaSessionSharingMode.Shared,
    Video = new MediaVideoOptions { DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred }
};

MainView.PlayerFactory = sharedFactory;
PreviewView.PlayerFactory = sharedFactory;
MainView.OpenOptions = sharedOptions;
PreviewView.OpenOptions = sharedOptions;

var live = MediaSource.Parse("rtsp://192.168.1.100:554/stream1");
MainView.Source = live;
PreviewView.Source = live; // 复用同一物理连接与解码结果
```

---

## 7. UI 控件与平台渲染集成（WPF / Avalonia / AwAUI）

### 7.1 呈现模式与解码策略组合

| 呈现模式（`MediaVideoPresentationMode`） | 底层机制 | 是否支持 XAML/AXAML 浮层 | 适用场景 |
| --- | --- | --- | --- |
| `Automatic`（默认） | 平台 GPU 呈现可用且非 `SoftwareOnly` 时选 `GpuComposition`，否则选 `SoftwareBitmap` | 是 | 绝大多数应用的推荐默认值 |
| `GpuComposition` | Windows：D3D11 共享纹理（WPF `D3DImage` / Avalonia ANGLE 直接合成）；Linux：EGLImage + VAAPI DMA-BUF；Android：`SurfaceTexture` + `GL_TEXTURE_EXTERNAL_OES` | **是** | 硬件零拷贝且需要在视频上方叠加控制条、字幕、识别框等 UI 元素 |
| `NativeSurface` | Windows：子 HWND + DXGI SwapChain；Linux：X11 子窗口 + 独立 EGL Surface；Android：`SurfaceView` | **条件支持**（桌面端 Windows / 合成器 X11 下由内部透明跟随浮窗承载并支持空区穿透；Android / Wayland / 无合成器 / 非顶层窗体环境下自动降级回退至 `GpuComposition` → `SoftwareBitmap`，不抛异常） | 追求最低合成开销的画面展示（注意：浮窗模式下 `Overlay` 脱离主逻辑树，适合独立控制条与 OSD） |
| `SoftwareBitmap` | CPU 内存 `Bgra32` 写入 `WriteableBitmap` | **是** | 无 GPU / 远程桌面 / 强制要求软解与便携截图的场景 |

- **启动期与运行时自动容灾**：显式指定 `NativeSurface` 或 `GpuComposition` 时采用“优先 + 优雅降级”策略——若平台后端未注册、配置为 `SoftwareOnly` 或当前宿主不支持原生透明浮窗（如 Android、Wayland/XWayland、无合成器 X11 或未挂载到顶层 `Window`），会自动按 `NativeSurface → GpuComposition → SoftwareBitmap` 降级而不抛出异常阻断渲染；运行时连续 3 次硬件呈现失败也会沿同一链路降级。可通过只读属性 `EffectivePresentationMode`、`PresentationDiagnostics`、`IsHardwareVideoDecodingActive`、`VideoDecoderDiagnostics` 实时观察实际生效路径与回退原因。
- **`NativeSurface` 浮窗资源与绑定边界**：透明跟随浮窗仅在实际进入 `NativeSurface` 且存在浮层时按需创建，切离 `NativeSurface`、清空 `Overlay` 或调用 `StopAsync()` 时会立即销毁浮窗（零残留 HWND/显存）；最小化、祖先隐藏或替换浮层时仅隐藏复用。由于浮窗是独立顶层 `Window`，经由 `DataContext` 的标准 MVVM 绑定、事件回调、`StaticResource` 与 `Application` 级全局样式/资源均正常工作，但请避免在 `Overlay` 内使用 `ElementName` / `#Name`、`FindAncestor` / `$parent[...]` 或局部窗体 `DynamicResource`；多路分屏（如 9/16 路监控墙）或需圆角/应用内遮罩弹窗场景建议保持默认 `Automatic`（`GpuComposition`）。

### 7.2 WPF（`FrameFlux.Wpf.MediaView`）

`MediaView` 继承自 `Grid`，其内部渲染表面宿主与公开的 `Children` 视觉隔离（调用 `MediaView.Children.Clear()` 不会破坏内部视频渲染器）。既可以直接在 `<ff:MediaView>...</ff:MediaView>` 内放置子元素，也可以使用与 Avalonia 对称的 `Overlay` 依赖属性：

```xml
<Window x:Class="MyApp.MainWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:ff="clr-namespace:FrameFlux.Wpf;assembly=FrameFlux.Wpf">
    <ff:MediaView x:Name="Player"
                  AutoPlay="True"
                  KeepPlaybackAlive="False"
                  PresentationMode="GpuComposition"
                  Stretch="Uniform"
                  Volume="1.0"
                  IsMuted="False">
        <!-- GpuComposition / SoftwareBitmap 内联合成；NativeSurface 在 Windows 桌面窗体内由内部透明浮窗承载 -->
        <Border HorizontalAlignment="Left" VerticalAlignment="Top" Margin="12"
                Background="#88000000" CornerRadius="6" Padding="8,4">
            <TextBlock Text="LIVE" Foreground="White" />
        </Border>
    </ff:MediaView>
</Window>
```

**常用属性、事件与方法**：
- 依赖属性：`Source`、`OpenOptions`、`PresentationMode`、`PlayerFactory`（支持在 `Source` 之后通过绑定延迟注入，就绪后自动触发 `AutoPlay`）、`AutoPlay`（默认 `true`）、`KeepPlaybackAlive`（默认 `false`，控件卸载时自动停止）、`Volume`（`0..1`，自动钳位，双向绑定）、`IsMuted`（双向绑定）、`PlaybackRate`（`0.25..4.0`，双向绑定）、`IsLooping`（点播无缝循环，双向绑定）、`VideoRotation`（`Auto` 自动跟随源 `displaymatrix` 旋转或显式指定 0/90/180/270°）、`IsMirrored`（水平镜像，适合摄像头自拍预览）、`Stretch`（默认 `Uniform`）、`Overlay`。
- 只读可绑定依赖属性：`State`（含点播结束 `Completed`）、`LastError`、`Position`、`Duration`、`Capabilities`、`Diagnostics`、`StreamInfo`、`IsRecording`、`RecordingStatistics`、`NaturalVideoWidth`、`NaturalVideoHeight`、`IsHardwareVideoDecodingActive`、`VideoDecoderDiagnostics`、`EffectivePresentationMode`、`PresentationDiagnostics`。
- 事件：`PlaybackStateChanged`、`PlaybackCompleted`、`PlaybackError`（均自动切回 UI 线程）、`FrameReceived`（各订阅方异常隔离）。
- 方法：`StartAsync`（`Paused` / `Completed` 状态下自动续播/重播）、`StopAsync`、`PauseAsync`、`ResumeAsync`、`SeekAsync`、`CaptureSnapshotAsync`、`SaveSnapshotAsync`、`StartRecordingAsync`、`StopRecordingAsync`、`DisposeAsync`（须在 UI 线程调用生命周期方法；显式 `StartAsync` / `StopAsync` 会自动取消挂起的异步重启；多路控件共享单一 200ms 刷新调度器）。

### 7.3 Avalonia（`FrameFlux.Avalonia.MediaView`）

#### 启动注册（`Program.cs` / `MainActivity.cs`）

```csharp
using Avalonia;
using FrameFlux.Avalonia;

// Desktop (Windows / Linux)
public static AppBuilder BuildAvaloniaApp() =>
    AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .UseFrameFluxWindows()   // 来自 FrameFlux.Avalonia.Windows
        .UseFrameFluxLinux();    // 来自 FrameFlux.Avalonia.Linux

// Android (MainActivity.cs)
// builder.UseFrameFluxAndroid(); // 来自 FrameFlux.Avalonia.Android，自动注册 MediaCodec
```

> **Windows 高级开关**：`UseFrameFluxWindows()` 默认启用直接 GPU 合成绘制；如遇特殊显卡驱动兼容问题，可在应用启动前调用 `AppContext.SetSwitch("FrameFlux.Windows.DirectGpuDrawing", false)` 回退至纹理快照合成路径。

#### AXAML 浮层用法（注意使用 `Overlay` 属性）

与 WPF 不同，Avalonia `MediaView` 继承自 `Control`，请通过显式 `Overlay` 属性放置上层控件；支持 `Background` 背景画刷、`IsLooping`、`VideoRotation`（自动纠正源旋转角或手动 0/90/180/270°）、`IsMirrored`（水平镜像），并提供与 WPF 一致的可绑定属性（`PlaybackRate`、`Position`、`Duration`、`Capabilities`、`Diagnostics`、`StreamInfo`、`NaturalVideoWidth`、`NaturalVideoHeight`、`State`、`LastError`、`EffectivePresentationMode`、`PresentationDiagnostics`、`IsHardwareVideoDecodingActive`、`VideoDecoderDiagnostics`）与 `PlaybackCompleted` 事件（多路控件共享单一 200ms 心跳调度器）：

```xml
<UserControl xmlns="https://github.com/avaloniaui"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:ff="clr-namespace:FrameFlux.Avalonia;assembly=FrameFlux.Avalonia">
    <ff:MediaView x:Name="Player"
                  AutoPlay="True"
                  PresentationMode="Automatic"
                  Stretch="Uniform">
        <ff:MediaView.Overlay>
            <Border HorizontalAlignment="Left" VerticalAlignment="Top" Margin="12"
                    Background="#88000000" CornerRadius="6" Padding="8,4">
                <TextBlock Text="LIVE" Foreground="White" />
            </Border>
        </ff:MediaView.Overlay>
    </ff:MediaView>
</UserControl>
```

#### Avalonia 桌面端 NativeAOT 发布

`FrameFlux.Abstractions`、`FrameFlux.FFmpeg`、`FrameFlux.WebRtc`、`FrameFlux.Capture` 与 `FrameFlux.Avalonia.*` 均针对 `net8.0` / `net10.0-android` 启用了 AOT 兼容标记。仓库内 Avalonia 桌面示例支持一键发布 Windows x64 NativeAOT：

```powershell
dotnet publish examples/FrameFlux.Demo.Avalonia.Desktop -c Release -p:EnableNativeAot=true -p:DesktopRuntimeIdentifier=win-x64
```

### 7.4 AwAUI（`FrameFlux.AwAUI.MediaView`）

`FrameFlux.AwAUI` 面向 `.NET 10`（`net10.0` 与 `net10.0-android`），在单包内统一集成 Windows D3D11、Linux DMA-BUF/X11 与 Android HardwareBuffer/SurfaceView 渲染后端，支持 `.awaui` 单文件组件、纯 C# 组件与 NativeAOT：

```csharp
// Program.cs（桌面端）或 AwAUIActivity.ConfigureApp（Android）
using FrameFlux.AwAUI;

builder.UseFrameFlux(); // 自动注册当前平台 GPU/NativeSurface 呈现与 Android MediaCodec
```

- **Windows**：`GpuComposition` 通过零 VEBOX 3D Shader 与 `KeyedMutexSameKey` 共享纹理直通 `GpuInteropFeature`；`NativeSurface` 使用 `WindowsD3D11Presenter` + Win32 `GW_OWNER` 透明跟随浮窗承载 `Overlay`。
- **Linux**：`GpuComposition` 通过离屏 EGL 将 NV12 DMA-BUF 转为 RGBA DMA-BUF 导入 `GpuInteropFeature`（需支持 `EGL_MESA_image_dma_buf_export` + `EGL_EXT_image_dma_buf_import`）；`NativeSurface` 采用共享 X11/EGL OpenGL ES 3.0 呈现器与单窗口离屏光栅化预乘 Alpha 浮层合成（兼容 X11、XWayland 与 WSLg）。
- **Android**：API 26+ 支持 `MediaCodec` → `SurfaceTexture` → 双缓冲 `AHardwareBuffer` 直通 `GpuComposition`，API 24+ 支持 `SurfaceView` `NativeSurface`。

完整用法与 Linux 运行说明请参阅 [src/FrameFlux.AwAUI/README.md](../src/FrameFlux.AwAUI/README.md) 与 [examples/FrameFlux.Demo.AwAUI/README.md](../examples/FrameFlux.Demo.AwAUI/README.md)。

### 7.5 单路高清播放器 vs 多路监控面板显存配置指南

不同业务对硬件隔离、画质与显存密度的诉求完全不同。FrameFlux 通过 `MediaVideoOptions.HardwareMemoryProfile` 提供三档开箱即用预设，并允许按需单独覆写 `HardwareDeviceSharing`、`CompositionScalingMode`、`ExtraHardwareFrames` 与 `MaximumWidth/MaximumHeight`：

| 档位（`HardwareMemoryProfile`） | 硬件设备共享（`HardwareDeviceSharing`） | 硬件解码 DPB 表面池（`get_format` 自适应 / `ExtraHardwareFrames`） | Windows 中间纹理缩放（`CompositionScalingMode`） | Windows 渲染管线 / Capture 切片数 | 适用场景 |
| --- | --- | --- | --- | --- | --- |
| **`Balanced`**（默认，零改动兼容） | `Shared`（共享设备，含故障自动淘汰重建） | 按 SPS 实际 `refs`/`has_b_frames` 安全缩池（下限 `10`，IPPP 流由 20+ 张降至 `10` 张；Dedicated `extra=3` / Shared `extra=8`） | `SourceResolution`（遵循 `MaximumWidth/Height`） | 零 VEBOX 共享 3D Shader（非 SRV 回退共享 VideoProcessor + 共享 Scratch）/ `6` 切片 | 通用默认、中小路数播放 |
| **`HighQuality`** | `Shared`（默认共享，避免误选导致多路设备暴涨；如需彻底故障隔离可显式设为 `Dedicated`） | 保留 FFmpeg 完整保守 DPB（不做缩池，`extra=8`），仍启用 `BindFlags.ShaderResource` | `SourceResolution`（遵循 `MaximumWidth/Height`） | 零 VEBOX 共享 3D Shader（回退路径采用独立 Scratch）/ `12` 切片 | 高码率 4K/HDR 点播、非标准高 ref 片源与充裕缓冲余量 |
| **`LowMemory`** | `Shared`（共享设备） | 按 SPS 实际 `refs`/`has_b_frames` 紧凑缩池（下限 `6`，监控/WebRTC IPPP 流降至 `6~7` 张；Dedicated `extra=2` / Shared `extra=4`） | `ViewportAdaptive`（128px 物理像素分桶 + 放大即时/缩小 300ms 防抖） | 零 VEBOX 共享 3D Shader（非 SRV 回退共享 VideoProcessor + 共享 Scratch）/ `4` 切片 | 9/16/32 路监控墙、低显存核显/工业多相机 |

#### 示例 A：单路高清点播播放器

> 注：`Balanced` 与 `HighQuality` 在 1:1 / 源分辨率下像素画质完全一致，两者默认均走零 VEBOX 共享 3D Pixel Shader；区别仅在于 `HighQuality` 保留 FFmpeg 完整保守 DPB 与更充裕的缓冲余量。如需单路彻底隔离硬件设备，可额外显式指定 `HardwareDeviceSharing = MediaHardwareDeviceSharing.Dedicated`。

```csharp
Player.OpenOptions = new MediaOpenOptions
{
    Video = new MediaVideoOptions
    {
        DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred,
        HardwareMemoryProfile = MediaHardwareMemoryProfile.HighQuality
    }
};
```

#### 示例 B：16/32 路监控面板（NVR / VMS 分屏）

```csharp
var wallOptions = new MediaOpenOptions
{
    Network = new MediaNetworkOptions
    {
        Transport = MediaTransport.Tcp,
        LatencyMode = MediaLatencyMode.Low
    },
    Video = new MediaVideoOptions
    {
        DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred,
        HardwareMemoryProfile = MediaHardwareMemoryProfile.LowMemory,
        // 可选：进一步为小分屏设定硬性分辨率上限（双击全屏时切回更高上限或 null）
        MaximumWidth = 960,
        MaximumHeight = 540
    },
    Audio = new MediaAudioOptions { IsEnabled = false } // 监控墙仅对选中通道开音频
};
```

#### 跨平台多路监控实践要点

- **Windows（WPF / Avalonia）**：
  - 全档位默认使用设备级共享 3D-Engine Pixel Shader（`NV12`/`P010`/`BGRA` → `BGRA`，含边缘防绿边 Clamp 与 >2x 降采样 4-tap 抗锯齿），绕开 Intel 核显每路独立 `ID3D11VideoProcessor` 的 VEBOX 堆并省去中间 BGRA 纹理拷贝；老旧驱动或非 SRV 纹理自动回退至同设备共享的单一 `ID3D11VideoProcessor`。
  - `LowMemory` 同步启用共享 `ID3D11Device`（FFmpeg / WebRTC / Capture）、SPS 自适应紧凑 DPB（IPPP 1080p 单路从 ~75 MB 降至 ~20 MB）以及 `ViewportAdaptive` 硬件缩放；双击放大单路时会立即切至全分辨率，切回分屏 300ms 后自动缩容回收显存。
- **Linux（Avalonia Linux）**：`GpuComposition`（VAAPI DMA-BUF + EGL/OpenGL）天然按控件视口 FBO 渲染且无全分辨率 BGRA 中间纹理；`FFmpeg` VAAPI 同样遵循 `HardwareDeviceSharing` 共享 `VADisplay`，`NativeSurface`（X11/EGL）在 `Balanced`/`LowMemory` 下自动共享单一 X11 `Display` 与 `EGLContext`。
- **Android（Avalonia Android）**：`GpuComposition`（MediaCodec + `SurfaceTexture` OES）共享单一 GLES 上下文且无中间 BGRA 纹理；多路并发路数主要受限于芯片硬件 `MediaCodec` 实例上限（常见 4~16 路），超限时在 `HardwarePreferred` 下自动回退软解。
- **非标码流自愈与主/子码流建议**：自适应 DPB 会同时结合 SPS 的 `refs` 与 `has_b_frames`（不破坏 HEVC/B 帧流），并在运行时对 FFmpeg 7/8/9 `AVHWFramesContext` 布局做双重自校验；若遇极少数违规编码器谎报 SPS 触发 `ENOMEM`，解码器会自动扩回 FFmpeg 完整保守池并重放数据包。在 32+ 路极高密监控墙下，仍建议**分屏态优先拉摄像头子码流（D1/720p），双击全屏再切换主码流（1080p/4K）**，并配合 `FfmpegMediaPlayerFactoryOptions.MaximumConcurrentOpenOperations` 平滑开流峰值。

---

## 8. 无界面后台拉流、逐帧提取与自定义扩展

### 8.1 后台逐帧提取、零开销快照与流录制

不依赖任何 UI 框架即可直接消费每一帧 `Bgra32` 图像、按需截取 PNG/BMP 快照以及执行零重编码流录制：

```csharp
using FrameFlux;
using FrameFlux.FFmpeg;

await using IMediaPlayer player = new FfmpegMediaPlayer();

await player.OpenAsync(
    MediaSource.Parse("rtsp://192.168.1.100:554/stream1"),
    new MediaOpenOptions
    {
        Video = new MediaVideoOptions
        {
            DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred,
            SnapshotPolicy = MediaSnapshotPolicy.OnDemand // 零空闲开销：仅调用 CaptureSnapshotAsync 时抓单帧
        }
    });

await player.PlayAsync();

// 1. 按需截取快照并直接保存为 PNG / BMP（内置纯托管零依赖编码器，支持 NativeAOT 与 netstandard2.1）
MediaSnapshot? snapshot = await player.CaptureSnapshotAsync();
if (snapshot is not null)
{
    await snapshot.SavePngAsync("snapshots/frame.png");
    // 或 snapshot.SaveBmpAsync(...) / snapshot.SaveAsync("frame.png") / snapshot.EncodePng()
}

// 2. 启动录制（不录制时仅一次空指针判断，零克隆/零线程/零额外内存）
await player.StartRecordingAsync(new MediaRecordingOptions
{
    OutputPath = "recordings/clip.mp4",
    IncludeAudio = true,
    MaxDuration = TimeSpan.FromMinutes(10)
});

// ... 播放期间随时查看 player.IsRecording / player.RecordingStatistics ...

MediaRecordingStatistics stats = await player.StopRecordingAsync();
Console.WriteLine($"Recorded {stats.VideoFramesWritten} frames ({stats.BytesWritten} bytes) to {stats.OutputPath}");
```

> **快照策略与性能说明**：
> - `MediaSnapshotPolicy.Disabled`：关闭快照能力，零开销。
> - `MediaSnapshotPolicy.OnDemand`（推荐）：**空闲零开销**——CPU 与 GPU 路径平时均不做逐帧内存拷贝或显存回读，仅在调用 `CaptureSnapshotAsync()` 时抓取下一帧（最长等待 500ms）且不长期滞留帧内存。
> - `MediaSnapshotPolicy.KeepLatestFrame`：在 CPU 路径缓存最新一帧，便于在点播 `Paused` 状态或任意瞬间直接返回快照。
> - WPF / Avalonia `MediaView` 同时提供一键 `SaveSnapshotAsync(path)`、`StartRecordingAsync(options)`、`StopRecordingAsync()` 以及可绑定的 `IsRecording` / `RecordingStatistics` 属性。
>
> **三大引擎录制机制（未开启录制时均为零开销）**：
> - **`FrameFlux.FFmpeg`**：基于 `libavformat` 的包级零重编码直通复写（Remux），有界后台写盘队列避免慢磁盘阻塞播放；自动等待首个视频关键帧、PTS/DTS 归零重算，且在 MP4 不兼容 G.711 等音频编码时自动降级为纯视频写入（MKV 可完整保留）。
> - **`FrameFlux.WebRtc`**：仅在 `StartRecordingAsync` 时按需加载 `avformat`，主动请求关键帧（RTCP PLI），将接收到的 H.264/H.265/VP8/VP9 压缩帧及兼容音频包直接零重编码写入 MKV/MP4。
> - **`FrameFlux.Capture`**：平时保持 D3D11/DMA-BUF 零拷贝预览；仅在录制期间按需加载 FFmpeg 并开启有界后台编码线程（`libx264` → `h264_mf` → `h264_nvenc` → `mpeg4` → `mjpeg` 自动择优），停止录制立即恢复零拷贝路径。

### 8.2 自定义扩展接口一览

| 扩展点 | 所在包 | 作用与注入方式 |
| --- | --- | --- |
| `IMediaVideoOutput` | `FrameFlux.Abstractions` | 接管视频帧呈现（支持声明偏好 `CpuMemory` / `D3D11Texture` / `DmaBuf`，通过 `TryPresent(IMediaFrameLease)` 零拷贝获取帧并自行 `Dispose` 归还租约）。赋值给 `player.VideoOutput`。 |
| `IMediaAudioOutput` | `FrameFlux.Abstractions` | 接管 FFmpeg 解码后的 48 kHz 立体声 16-bit PCM 流（如写入文件、推流或送入自定义声卡引擎）。通过 `FfmpegMediaPlayerFactoryOptions.AudioOutputFactory` 注入（仅 `Dedicated` 会话）。 |
| `IWebRtcVideoDecoder` | `FrameFlux.WebRtc` | 替换 WebRTC 视频解码实现。通过 `WebRtcPlayerOptions.VideoDecoder` 注入。 |
| `IWebRtcAudioOutput` | `FrameFlux.WebRtc` | 替换 WebRTC PCM 音频输出实现（或使用内置 `NullWebRtcAudioOutput.Instance` 静音）。通过 `WebRtcPlayerOptions.AudioOutput` 注入。 |
| `CapturePixelConverter` | `FrameFlux.Capture` | 公开的高性能 SIMD 像素转换工具（`Nv12ToBgra32`、`Yuy2ToBgra32`、`Yuv420PToBgra32`、`Rgb32ToBgra32`、`Rgb24ToBgra32`、`Bgr24ToBgra32`，支持正/负步幅与 BT.601/BT.709 限幅/全幅色彩空间）。 |

---

## 9. 常见问题与排查清单

1. **提示找不到 FFmpeg 动态库或版本不匹配**：
   - 确认已引用对应平台的 `FrameFlux.FFmpeg.NativeAssets.*` 包，或已调用 `FFmpegHelper.RegisterFFmpeg("<目录>")`；
   - 确认目录内 `avutil`、`swresample`、`swscale`、`avcodec`、`avformat`、`avfilter` 6 个库齐全且属于同一 FFmpeg 主版本（6/7/8/9），不可混放不同版本；
   - Linux 应用请在进程启动入口第一时间调用 `FFmpegHelper.RegisterFFmpeg()`。
2. **显式指定 `NativeSurface` 或 `GpuComposition` 但实际未生效（出现回退）**：
   - 控件不会因呈现模式冲突抛异常阻断播放，而是自动按 `NativeSurface → GpuComposition → SoftwareBitmap` 优雅降级，请查看只读属性 `EffectivePresentationMode` 与 `PresentationDiagnostics` 获取具体回退原因；
   - Avalonia 端需先在 `AppBuilder` 中注册 `UseFrameFluxWindows()` / `UseFrameFluxLinux()` / `UseFrameFluxAndroid()`；
   - `DecodingPolicy` 设为 `SoftwareOnly` 时会自动回退到 `SoftwareBitmap`；
   - 在 Android、Wayland/XWayland、无合成器 X11 或未挂载至顶层 `Window` 的宿主中使用 `NativeSurface` + 浮层时，会自动回退至 `GpuComposition`（再回退 `SoftwareBitmap`）。
3. **Linux VAAPI 硬件解码未生效**：
   - 确认宿主机已安装 `libva`（>= 2.14）、`libva-drm`、`libdrm` 及对应显卡 VAAPI 驱动，且当前用户对 `/dev/dri/renderD*` 具备访问权限；查看 `player.Diagnostics.VideoDecoderDiagnostics` 获取实际回退原因。
4. **`CaptureSnapshotAsync()` 返回 `null`**：
   - 确认播放已进入 `Playing` 状态且已有首帧到达；
   - FFmpeg 引擎需显式设置 `OpenOptions.Video.SnapshotPolicy = MediaSnapshotPolicy.OnDemand`（推荐，零空闲开销）或 `MediaSnapshotPolicy.KeepLatestFrame`（支持暂停态抓帧）。
5. **Windows `backend=winusb` 报错找不到 WinUSB 设备或权限不足**：
   - 默认不自动切换驱动；需预先将摄像头接口绑定到 WinUSB（如 `WindowsWinUsbDeviceBinder.BindToWinUsbAsync`、自定义 INF 或 Zadig），或在管理员权限进程中显式启用 `AutoManageWinUsbDriver = true` / `autoBindWinUsb=true`。
   - 若提示设备被占用，说明已有其他进程/播放器打开了同一 WinUSB 摄像头接口（`winusb.sys` 单句柄独占）。
