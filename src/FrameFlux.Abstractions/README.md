# FrameFlux.Abstractions

本包定义稳定、平台无关的多媒体播放核心契约，供所有播放引擎与 UI 控件共同遵循，包括 `IMediaPlayer`、`IMediaPlayerFactory`、多引擎协议路由器（`RoutingMediaPlayerFactory` / `MediaPlayerRoute`）、`MediaSource`、`MediaOpenOptions`（含硬件显存档位 `MediaHardwareMemoryProfile`、`MediaHardwareDeviceSharing`、`MediaCompositionScalingMode`，以及自定义 HTTP `UserAgent`/`Headers`、媒体解密 `MediaDecryptionOptions` 与后端透传 `AdditionalInputOptions`）、`MediaCapabilities`、流元数据（`MediaStreamInfo`）、视频旋转策略（`MediaVideoRotation`）、托管 CPU 帧（`MediaVideoFrame`）、零依赖快照编码与保存（`MediaSnapshot` / `MediaSnapshotEncoder` / `MediaSnapshotPolicy.OnDemand`）、流录制契约（`MediaRecordingOptions` / `MediaRecordingStatistics`）、诊断信息（`MediaDiagnostics`）、播放状态（`MediaPlaybackState`，含点播完成 `Completed`），以及基于租约的视频/音频输出契约（`IMediaVideoOutput`、`IMediaAudioOutput`）。

`IMediaFrameLease` 通过显式的 `TryGetCpuBuffer`、`TryGetD3D11Texture` 与 `TryGetDmaBuf` 描述符暴露帧存储，避免使用在多数帧上无效的平台字段。视频输出仅在 `TryPresent` 返回 `true` 时接管该帧租约的所有权；被拒绝或投递失败的帧由调用方负责释放。

请将本包与具体播放引擎（`FrameFlux.FFmpeg`、`FrameFlux.WebRtc`、`FrameFlux.Capture`）以及 UI 控件包（`FrameFlux.Wpf`、`FrameFlux.Avalonia`）配合使用；完整使用说明请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
