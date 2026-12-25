# FrameFlux.FFmpeg

`FrameFlux.FFmpeg` 提供与 UI 无关的 `FfmpegMediaPlayer`、`FfmpegMediaPlayerFactory` 与 FFmpeg 媒体播放引擎，向上暴露协议中立的媒体源、配置项、状态机、能力查询、逐帧回调、快照与实时诊断接口。

```csharp
await using IMediaPlayer player = new FfmpegMediaPlayer();
await player.OpenAsync(
    MediaSource.Parse("https://example.com/live/channel.m3u8"),
    new MediaOpenOptions
    {
        SessionSharing = MediaSessionSharingMode.Shared,
        Network = new MediaNetworkOptions
        {
            Transport = MediaTransport.Tcp,
            LatencyMode = MediaLatencyMode.Low,
            Reconnect = new MediaReconnectOptions
            {
                IsEnabled = true,
                InitialDelay = TimeSpan.FromSeconds(1),
                MaximumDelay = TimeSpan.FromSeconds(30),
                MaximumAttempts = 5
            }
        },
        Video = new MediaVideoOptions
        {
            DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred,
            SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
        },
        Audio = new MediaAudioOptions
        {
            IsEnabled = true,
            GainDecibels = 0,
            OutputDeviceId = null,
            BufferDuration = TimeSpan.FromMilliseconds(100)
        }
    });
await player.PlayAsync();
```

## 会话共享、解码策略与快照

- **同源流共享（`SessionSharing`）**：默认 `Dedicated` 为每个播放器保持独立物理连接；显式设为 `Shared` 且复用同一个 `FfmpegMediaPlayerFactory` 实例时，媒体源与流相关配置一致的多个逻辑播放器将共享同一条物理拉流与解码会话（仅直播源支持），各自保有独立事件并可独立停止，待最后一个引用释放后才关闭底层连接与音频输出。
- **视频解码策略与显存档位（`Video.DecodingPolicy` / `Video.HardwareMemoryProfile`）**：`DecodingPolicy` 控制软硬解选择（`Automatic` / `SoftwareOnly` / `HardwarePreferred` / `HardwareRequired`）；Windows D3D11VA 与 Linux VAAPI 默认按进程共享硬件设备池（带故障自动淘汰重试），在 `get_format` 中通过 `avcodec_get_hw_frames_parameters` 自校验按码流 SPS（`refs` + `has_b_frames`）动态裁剪硬件 DPB 表面池（`HighQuality` 保留完整保守池，`Balanced` / `LowMemory` 打破 20+ 张默认下限，遇非标流 `ENOMEM` 自动扩回完整池）并为 D3D11VA 启用 `D3D11_BIND_SHADER_RESOURCE` 直通零 VEBOX 3D Shader；亦可显式设置 `HardwareDeviceSharing = Dedicated` 或 `ExtraHardwareFrames`。呈现方式独立于 `MediaOpenOptions`，由 WPF / Avalonia 的 `MediaView.PresentationMode` 控制。
- **快照与零重编码录制**：`Video.SnapshotPolicy` 支持 `Disabled`（零回读）、`OnDemand`（空闲零开销，调用 `CaptureSnapshotAsync` 时抓取单帧并支持内置 PNG/BMP 编码保存）与 `KeepLatestFrame`；支持通过 `StartRecordingAsync` / `StopRecordingAsync` 对流进行包级零重编码复写录制（MP4 / MKV / TS）。

## 音频输出与音画同步

- `Audio.GainDecibels` 为源级前置增益（默认 `0 dB`，范围 `-60 dB ~ +24 dB`），在运行时 `Volume` 之前生效，仅影响当前播放器，绝不修改操作系统主音量。
- `Audio.OutputDeviceId` 用于选择平台音频输出设备，`null` 跟随系统默认输出；`Audio.BufferDuration` 控制目标输出延迟（范围 `10 ms ~ 2 s`；HTTP/HTTPS MP4 与 HLS 内部至少使用 `500 ms` 以吸收网络和解码抖动）。
- 平台默认后端：Windows 使用共享模式 WASAPI（初始化失败自动回退 `waveOut`），Linux 使用 ALSA PCM，Android 使用 `AudioTrack`；亦可通过 `FfmpegMediaPlayerFactoryOptions.AudioOutputFactory` 注入自定义 `IMediaAudioOutput`（仅 `Dedicated` 会话支持）。可通过 `player.Diagnostics.Audio` 查看生效后端、输出设备、队列缓冲时长、恢复次数与最近错误。
- 存在音频流时以音频作为播放主时钟：迟到超过 `100 ms` 的视频帧会被丢弃，过早到达的帧最多等待 `500 ms`；遇到时间戳跳变会自动重基准时钟而非永久卡死。同步指标见 `player.Diagnostics.Synchronization`。

## HTTP/HTTPS 点播缓冲与 HLS 直播

- HTTP/HTTPS 文件点播默认先缓冲 `3 s` 视频包再起播，队列耗尽时等待 `2 s` 重新缓冲，可通过 `Network.InitialBufferDuration` 和 `Network.RebufferDuration`（`0 ~ 30 s`）调节（不影响 RTSP/HLS）。Seek 会重建缓冲区；短文件或队列满时会按可用数据直接恢复播放。
- 缓冲期间 `IMediaPlayer.State` 变为 `MediaPlaybackState.Buffering` 并触发 `StateChanged`，UI 控件可在 `PlaybackStateChanged` 中展示加载指示器：

```csharp
mediaView.PlaybackStateChanged += (_, args) =>
    loadingIndicator.IsVisible = args.NewState == MediaPlaybackState.Buffering;
loadingIndicator.IsVisible = mediaView.State == MediaPlaybackState.Buffering;
```

- HLS（`.m3u8`）作为直播源处理，内置 1024 级异步包预取队列与防欠载音频缓冲。

## 加密媒体解密、自定义 HTTP 请求头与透传输入选项

- **自定义 `User-Agent` 与 HTTP 请求头**：通过 `MediaNetworkOptions.UserAgent` 与 `MediaNetworkOptions.Headers` 传递（自动按 `\r\n` 规范化格式化并去重 `User-Agent`），同时覆盖桌面与 Android 两条解复用路径，断线重连与硬件回退软解时自动保持。
- **CENC 媒体解密**：通过 `MediaOpenOptions.Decryption` 设置 `Key`（映射 FFmpeg `decryption_key`）或 `Keys`（多轨道 `KID -> Key`，映射 FFmpeg `decryption_keys`）；解密在解复用阶段完成，播放与 `StartRecordingAsync` 录制均自动获得明文音视频包。
- **高级透传选项**：通过 `MediaOpenOptions.AdditionalInputOptions` 直接透传其他 `avformat_open_input` 选项（如 `probesize`、`analyzeduration`、`cookies`、`http_proxy`），强类型属性优先生效，且对象 `ToString()` 会自动脱敏密钥与请求头值。

## 并发开流限流

同时启动大量通道时，可通过 `FfmpegMediaPlayerFactoryOptions.MaximumConcurrentOpenOperations` 限制并发探测与开流数（默认按逻辑处理器数自动取 `2 ~ 4`，设为 `null` 取消限制）：

```csharp
var factory = new FfmpegMediaPlayerFactory(
    new FfmpegMediaPlayerFactoryOptions
    {
        MaximumConcurrentOpenOperations = 4
    });
```

## 原生 FFmpeg 库加载与平台硬解

原生二进制库单独发布在 `FrameFlux.FFmpeg.NativeAssets.Windows`、`FrameFlux.FFmpeg.NativeAssets.Linux` 与 `FrameFlux.FFmpeg.NativeAssets.Android` 中，核心包不含原生二进制。

- **Linux 重要提示**：使用原生资产包时，请在进程启动早期、初始化 UI 或其他媒体库之前调用 `FFmpegHelper.RegisterFFmpeg()`，确保优先加载随包分发的 FFmpeg 库而非系统同 SONAME 库：

```csharp
FFmpegHelper.RegisterFFmpeg();
// 或指定自定义 FFmpeg 共享库目录（每进程仅可配置一次）：
// FFmpegHelper.RegisterFFmpeg(@"C:\ffmpeg\bin");
```

- 加载器支持 **FFmpeg 6 / 7 / 8 / 9** 四代主版本 ABI，要求 `avutil`、`avcodec`、`avformat`、`swscale`、`swresample`、`avfilter` 6 个组件齐全且主版本一致，无自研 C/C++ 桥接库。
- **Windows**：支持 D3D11VA 硬件解码与 `D3D11Texture` 零拷贝直出。
- **Linux**：`Automatic` / `HardwarePreferred` 请求 VAAPI 并导出 DRM PRIME `DmaBuf` 供 EGLImage 零拷贝呈现，不可用时回退软解。
- **Android**：引用 `FrameFlux.FFmpeg.Android` 并注册 `FrameFluxAndroidMediaCodec.Register()`（`UseFrameFluxAndroid()` 会自动调用），将 FFmpeg 解复用的 H.264/HEVC 帧送入 Android `MediaCodec` 硬件解码并输出至 `IAndroidVideoSurfaceOutput`。

更多完整用法请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
