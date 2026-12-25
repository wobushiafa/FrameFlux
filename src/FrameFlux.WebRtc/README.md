# FrameFlux.WebRtc

基于 SIPSorcery 实现的 FrameFlux 实时 WebRTC 媒体播放引擎。

## 核心特性

- 实现统一的 `IMediaPlayer` 与 `IMediaPlayerFactory` 契约，提供 `WebRtcSource.IsWebRtcSource` 源识别辅助方法，可无缝接入 WPF / Avalonia / AwAUI `MediaView`（或通过 `RoutingMediaPlayerFactory` 与其他引擎混用），并在硬件纹理输出路径下支持按需单帧快照。
- 支持 WHEP（`http(s)://.../whep`）、WHIP 推流（`SendOnly`）、双向音频对讲（`SendReceive` + 按需麦克风采集与 Opus/G.711 编码）、go2rtc WebSocket 信令、Direct SDP 与 JSON 端点配置，以及包级零重编码流录制（MKV / MP4）。
- go2rtc WebSocket 信令在桌面端与 Android 上均同时支持 UDP 与被动 ICE TCP 候选（基于 RFC 4571 封装，保留完整的 ICE 认证、DTLS 与 SRTP 加密）。
- 视频解码运行在有界后台工作队列中，慢解码不会阻塞网络接收；遇到丢包或解码输入丢弃时通过 RTCP NACK / PLI 触发新关键帧恢复，避免花屏。
- 内置非托管帧内存池（`WebRtcFrameBufferPool`）与可复用 `IMediaFrameLease`。

## 音视频解码与输出后端

- **音频**：支持 **Opus**（内置 `FfmpegWebRtcOpusAudioDecoder` 复用已加载的 FFmpeg `libavcodec`，也可通过 `WebRtcPlayerOptions.AudioDecoder` 注入自定义 `IWebRtcAudioDecoder`）与零分配 `G711Decoder`（PCMA / PCMU），并支持 `MediaAudioOptions.GainDecibels`、`OutputDeviceId` 与 `BufferDuration`。默认输出分别为 Windows `waveOut`、Linux `ALSA` 与 Android `AudioTrack`，也可通过 `WebRtcPlayerOptions.AudioOutput` 注入自定义 `IWebRtcAudioOutput`（或使用 `NullWebRtcAudioOutput.Instance`）。
- **自动重连、同源共享与日志**：支持遵循 `MediaNetworkOptions.Reconnect` 的指数退避断线重连、`MediaSessionSharingMode.Shared` 多视图同源连接共享、`MediaVideoOptions.MaximumWidth/Height/MaximumFrameRate` 约束、`MediaStreamInfo` 流元数据，以及通过 `WebRtcPlayerOptions.LoggerFactory` 接入标准 `ILogger`。
- **Android 视频**：H.264 与 H.265 优先通过 Android `MediaCodec` 直出至 `IAndroidVideoSurfaceOutput`（硬件不可用时在 `HardwarePreferred` 下自动回退软件或 FFmpeg）；VP8、VP9、AV1 与 JPEG 使用 FFmpeg 或自定义 `IWebRtcVideoDecoder`。
- **桌面端视频**：H.264、H.265、VP8、VP9、AV1 与 JPEG 通过 `FfmpegWebRtcVideoDecoder`（需可加载的原生 FFmpeg 库）或自定义 `IWebRtcVideoDecoder` 解码：Windows 支持 D3D11VA 共享硬件设备池、`D3D11_BIND_SHADER_RESOURCE` 与按 SPS 自适应 DPB 表面池及 `ENOMEM` 越界自愈直出 `D3D11Texture`；Linux 支持 VAAPI 共享硬件设备池与 DRM PRIME DMA-BUF 零拷贝帧输出（不可用时自动回退 CPU 软解），均遵循 `HardwareMemoryProfile` / `HardwareDeviceSharing` / `ExtraHardwareFrames`。
- 支持目标框架：`net8.0`、`netstandard2.1` 与 `net10.0-android`（API 24+）。

## 解码队列限流参数

`WebRtcPlayerOptions` 中的 `MaxPendingVideoFrames`（默认 `64`）、`MaxPendingVideoBytes`（默认 `16 MiB`）与 `MaxPendingVideoAge`（默认 `2 s`）用于约束待解码压缩帧队列上限，既允许吸收短时 TCP 突发包而不轻易破坏参考帧链，又不会引入固定播放延迟；对极端低延迟场景可适当调小这些上限（代价是慢解码时更频繁触发关键帧恢复）。

## 测试说明

默认测试运行会跳过依赖远端环境的 4 项 go2rtc 集成测试；如需运行，可设置环境变量 `FRAMEFLUX_GO2RTC_URL` 指向可访问的含音视频 `stream.html?src=...` 地址。Windows D3D11 测试需要硬件解码环境，FFmpeg 解码器测试需要测试运行目录具备可加载的原生 FFmpeg 库。

完整配置与示例请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
