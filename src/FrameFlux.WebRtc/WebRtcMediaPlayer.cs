using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// WebRTC media player implementing FrameFlux's <see cref="IMediaPlayer"/> contract.
/// Uses SIPSorcery for WebRTC networking (ICE, DTLS-SRTP, RTP, SDP) and connects directly
/// to FrameFlux's presentation and rendering pipeline.
/// </summary>
public sealed class WebRtcMediaPlayer : IMediaPlayer, ISharedWebRtcConsumer
{
    private readonly object _sync = new();
    private readonly object _disposeSync = new();
    private Task? _disposeTask;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly WebRtcPlayerOptions _webrtcOptions;
    private readonly WebRtcSessionPool _sessionPool;
    private readonly ILogger? _logger;
    private readonly WebRtcFrameBufferPool _framePool;
    private readonly WebRtcVideoSink _videoSink;
    private readonly WebRtcEncodedFrameGate _encodedFrameGate = new();
    private WebRtcVideoDecodeQueue? _videoDecodeQueue;
    private SharedWebRtcSessionLease? _sharedLease;

    private RTCPeerConnection? _peerConnection;
    private Uri? _sessionResourceUri;
    private WebRtcEndpointKind _endpointKind;
    private MediaSource? _source;
    private MediaOpenOptions _options = new();
    private MediaPlaybackState _state = MediaPlaybackState.Idle;
    private volatile bool _playbackActive;
    private bool _expectsInboundVideo = true;
    private bool _expectsInboundAudio;
    private bool _pendingReconnectRecovery;
    private IMediaVideoOutput? _videoOutput;
    private EventHandler<MediaVideoFrame>? _frameReceived;
    private MediaSnapshot? _latestSnapshot;
    private TaskCompletionSource<MediaSnapshot?>? _pendingSnapshotTcs;
    private string? _lastError;
    private double _decodeMilliseconds;
    private int _videoWidth;
    private int _videoHeight;
    private double _videoFrameRate;
    private long _lastPresentedFrameTimestamp;
    private long _lastPacedFrameTimestamp;
    private int _droppedVideoFrames;
    private string? _videoCodecName;
    private string? _audioCodecName;
    private int _audioSampleRate;
    private int _audioChannels;
    private int _reconnectConsecutiveFailures;
    private int _reconnectTotalAttempts;
    private int _reconnectRecoveryCount;
    private TimeSpan _reconnectNextDelay;
    private CancellationTokenSource? _reconnectCts;

    private readonly Stopwatch _playbackStopwatch = new();
    private double _volume = 1d;
    private bool _isMuted;
    private double _playbackRate = 1d;
    private readonly IWebRtcVideoDecoder _decoder;
    private readonly IWebRtcAudioDecoder? _audioDecoder;
    private readonly bool _ownsAudioDecoder;
    private readonly IWebRtcAudioOutput _audioOutput;
    private Go2RtcWebSocketSignaling? _wsSignaling;
    private long _frameSequence;
    private long _peerConnectionGeneration;
    private volatile uint _lastVideoSsrc;
    private volatile bool _hasReceivedKeyFrame;
    private volatile bool _decoderRefreshPending;
    private int _consecutiveD3D11Failures;
#if ANDROID
    private long _lastVideoRtpArrival;
#endif
    private CancellationTokenSource? _keyFrameRequestCts;
    private readonly WebRtcRtpLossDetector _lossDetector;
    private readonly object _recordingSync = new();
    private WebRtcStreamRecorder? _recorder;
    private MediaRecordingStatistics _lastRecordingStatistics = MediaRecordingStatistics.Empty;
    private readonly object _transmitSync = new();
    private IWebRtcAudioInput? _audioInput;
    private bool _ownsAudioInput;
    private IWebRtcAudioEncoder? _audioEncoder;
    private bool _ownsAudioEncoder;
    private volatile bool _isAudioTransmitting;
    private WebRtcMediaDirection _effectiveAudioDirection = WebRtcMediaDirection.ReceiveOnly;
    private WebRtcMediaDirection _effectiveVideoDirection = WebRtcMediaDirection.ReceiveOnly;
    private AudioFormat? _negotiatedOutboundAudioFormat;
    private VideoFormat? _negotiatedOutboundVideoFormat;
    private bool _disposed;

    /// <summary>
    /// Event raised when decoded 16-bit PCM audio samples are received.
    /// </summary>
    public event EventHandler<ReadOnlyMemory<short>>? AudioSamplesReceived;

    public WebRtcMediaPlayer(WebRtcPlayerOptions? options = null)
        : this(options, WebRtcSessionPool.Shared)
    {
    }

    internal WebRtcMediaPlayer(
        WebRtcPlayerOptions? options,
        WebRtcSessionPool sessionPool)
    {
        _webrtcOptions = options ?? new WebRtcPlayerOptions();
        _sessionPool = sessionPool ?? WebRtcSessionPool.Shared;
        _logger = _webrtcOptions.LoggerFactory?.CreateLogger<WebRtcMediaPlayer>();
#if ANDROID
        _decoder = _webrtcOptions.VideoDecoder ?? new AndroidWebRtcVideoDecoder();
#else
        _decoder = _webrtcOptions.VideoDecoder
            ?? (FfmpegWebRtcVideoDecoder.IsSupported ? new FfmpegWebRtcVideoDecoder() : new DefaultWebRtcVideoDecoder());
#endif
        if (_webrtcOptions.AudioDecoder is not null)
        {
            _audioDecoder = _webrtcOptions.AudioDecoder;
            _ownsAudioDecoder = false;
        }
        else if (FfmpegWebRtcOpusAudioDecoder.IsSupported)
        {
            _audioDecoder = new FfmpegWebRtcOpusAudioDecoder();
            _ownsAudioDecoder = true;
        }

        _audioOutput = _webrtcOptions.AudioOutput
#if ANDROID
            ?? new WebRtcAudioTrackOutput();
#else
            ?? (OperatingSystem.IsWindows() ? new WebRtcWaveOutAudioOutput()
                : OperatingSystem.IsLinux() ? new WebRtcAlsaAudioOutput()
                : NullWebRtcAudioOutput.Instance);
#endif
        _audioOutput.SetVolume(_volume, _isMuted);
        _framePool = new WebRtcFrameBufferPool(
            _webrtcOptions.MaxPoolBufferCount,
            _webrtcOptions.MaxPoolRetainedBytes);

        _lossDetector = new WebRtcRtpLossDetector(
            sendRtcpFeedback: feedback =>
            {
                RTCPeerConnection? peerConnection;
                lock (_sync)
                {
                    peerConnection = !_disposed && IsPlaybackPipelineActive
                        ? _peerConnection
                        : null;
                }

                peerConnection?.SendRtcpFeedback(SDPMediaTypesEnum.video, feedback);
            },
            requestKeyFrame: RequestKeyFrame);

        _videoSink = new WebRtcVideoSink(
            onRawImage: OnVideoSinkRawImage,
            onSample: OnVideoSinkSample,
            onFrame: OnVideoFrameReceived);

        if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
        {
            ffmpegDecoder.OneShotSnapshotCaptured += OnDecoderOneShotSnapshot;
        }

        if (_decoder is IWebRtcDirectSurfaceVideoDecoder directSurfaceDecoder)
        {
            directSurfaceDecoder.SurfaceVideoSizeChanged += OnDirectSurfaceVideoSizeChanged;
            directSurfaceDecoder.SurfaceFrameRendered += OnDirectSurfaceFrameRendered;
        }
    }

    private bool IsPlaybackPipelineActive =>
        _playbackActive || _state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering;

    public MediaSource? Source
    {
        get
        {
            lock (_sync)
            {
                return _source;
            }
        }
    }

    public MediaOpenOptions Options
    {
        get
        {
            lock (_sync)
            {
                return _options;
            }
        }
    }

    public MediaPlaybackState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public MediaCapabilities Capabilities { get; } = new(
        IsLive: true,
        CanPause: false,
        CanSeek: false,
        CanChangePlaybackRate: false,
        CanCaptureSnapshots: true)
    {
        CanRecord = true
    };

    public bool IsRecording
    {
        get
        {
            SharedWebRtcSessionLease? sharedLease;
            lock (_sync)
            {
                sharedLease = _sharedLease;
            }

            return sharedLease is not null
                ? sharedLease.Session.IsRecording
                : Volatile.Read(ref _recorder)?.IsActive == true;
        }
    }

    public MediaRecordingStatistics RecordingStatistics
    {
        get
        {
            SharedWebRtcSessionLease? sharedLease;
            lock (_sync)
            {
                sharedLease = _sharedLease;
            }

            if (sharedLease is not null)
            {
                return sharedLease.Session.RecordingStatistics;
            }

            lock (_recordingSync)
            {
                return _recorder is { IsActive: true } active
                    ? active.GetStatistics()
                    : _lastRecordingStatistics;
            }
        }
    }

    public MediaDiagnostics Diagnostics
    {
        get
        {
            SharedWebRtcSessionLease? sharedLease;
            lock (_sync)
            {
                sharedLease = _sharedLease;
            }

            if (sharedLease is not null)
            {
                var physical = sharedLease.Session.Diagnostics;
                return physical with
                {
                    VideoDecoderDiagnostics = $"{physical.VideoDecoderDiagnostics} [Shared]"
                };
            }

            lock (_sync)
            {
                var pcState = _peerConnection?.connectionState.ToString() ?? "None";
                var iceState = _peerConnection?.iceConnectionState.ToString() ?? "None";
                var hwActive = _decoder.IsHardwareAccelerated;
#if ANDROID
                var modeDesc = _decoder is AndroidWebRtcVideoDecoder androidDecoder
                    ? androidDecoder.DecoderDescription
                    : hwActive
                        ? $"{(_decoder is FfmpegWebRtcVideoDecoder fd ? fd.ActiveHardwareBackendName : "D3D11VA")} (GPU)"
                        : "FFmpeg CPU (SIMD)";
#else
                var modeDesc = hwActive
                    ? $"{(_decoder is FfmpegWebRtcVideoDecoder fd ? fd.ActiveHardwareBackendName : (OperatingSystem.IsLinux() ? "VAAPI" : "D3D11VA"))} (GPU)"
                    : "FFmpeg CPU (SIMD)";
#endif
                var audioDiag = _audioOutput is IMediaAudioOutput mediaAudioOutput
                    ? mediaAudioOutput.Diagnostics
#if !ANDROID
                    : _audioOutput is WebRtcWaveOutAudioOutput waveOut
                        ? waveOut.Diagnostics
#endif
                    : (_audioSampleRate > 0
                        ? new MediaAudioDiagnostics(
                            Backend: _audioOutput.GetType().Name,
                            OutputDeviceId: _options.Audio.OutputDeviceId,
                            OutputDeviceName: _options.Audio.OutputDeviceId ?? "Default",
                            SampleRate: _audioSampleRate,
                            Channels: _audioChannels,
                            ConfiguredBufferDuration: _options.Audio.BufferDuration,
                            QueuedDuration: TimeSpan.Zero,
                            IsOperational: _audioOutput.IsSupported && _options.Audio.IsEnabled,
                            RecoveryCount: 0,
                            LastError: null)
                        : MediaAudioDiagnostics.Empty);
                return new MediaDiagnostics(
                    IsHardwareVideoDecodingActive: hwActive,
                    VideoDecoderDiagnostics: $"WebRTC [{modeDesc}, Policy: {_decoder.DecodingPolicy}] (PC: {pcState}, ICE: {iceState})",
                    ReadMilliseconds: 0,
                    DecodeMilliseconds: _decodeMilliseconds,
                    PerformanceSampleCount: (int)Volatile.Read(ref _frameSequence),
                    LastError: _lastError)
                {
                    Audio = audioDiag,
                    Synchronization = new MediaSynchronizationDiagnostics(
                        AudioPosition: null,
                        VideoPosition: _playbackStopwatch.IsRunning ? _playbackStopwatch.Elapsed : null,
                        AudioVideoOffset: null,
                        DroppedVideoFrames: Volatile.Read(ref _droppedVideoFrames),
                        DelayedVideoFrames: 0,
                        ClockResetCount: 0),
                    Reconnect = new MediaReconnectDiagnostics(
                        _reconnectConsecutiveFailures,
                        _reconnectTotalAttempts,
                        _reconnectRecoveryCount,
                        _reconnectNextDelay)
                };
            }
        }
    }

    public MediaStreamInfo StreamInfo
    {
        get
        {
            SharedWebRtcSessionLease? sharedLease;
            lock (_sync)
            {
                sharedLease = _sharedLease;
            }

            if (sharedLease is not null)
            {
                return sharedLease.Session.StreamInfo;
            }

            lock (_sync)
            {
                return _videoWidth <= 0 && _audioSampleRate <= 0
                    ? MediaStreamInfo.Empty
                    : new MediaStreamInfo(
                        _videoWidth,
                        _videoHeight,
                        _videoFrameRate,
                        _videoCodecName,
                        _audioCodecName,
                        _audioSampleRate,
                        _audioChannels,
                        VideoRotationDegrees: 0);
            }
        }
    }

    /// <summary>
    /// Gets the underlying WebRTC <see cref="RTCPeerConnection"/>, or null if not open.
    /// </summary>
    public RTCPeerConnection? PeerConnection
    {
        get
        {
            lock (_sync)
            {
                return _sharedLease?.Session.PeerConnection ?? _peerConnection;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether hardware video decoding is actively in use.
    /// </summary>
    public bool IsHardwareAccelerated =>
        _sharedLease?.Session.IsHardwareAccelerated ?? _decoder.IsHardwareAccelerated;

    /// <summary>
    /// Gets a value indicating whether local microphone audio capture and outbound RTP transmission are active.
    /// </summary>
    public bool IsAudioTransmitting => _isAudioTransmitting;

    /// <summary>
    /// Gets the effective audio track direction negotiated for the current WebRTC session.
    /// </summary>
    public WebRtcMediaDirection EffectiveAudioDirection
    {
        get
        {
            lock (_sync)
            {
                return _effectiveAudioDirection;
            }
        }
    }

    /// <summary>
    /// Gets the effective video track direction negotiated for the current WebRTC session.
    /// </summary>
    public WebRtcMediaDirection EffectiveVideoDirection
    {
        get
        {
            lock (_sync)
            {
                return _effectiveVideoDirection;
            }
        }
    }

    /// <summary>
    /// Gets the negotiated outbound WebRTC audio format, if audio sending was negotiated.
    /// </summary>
    public AudioFormat? NegotiatedOutboundAudioFormat
    {
        get
        {
            lock (_sync)
            {
                return _negotiatedOutboundAudioFormat;
            }
        }
    }

    /// <summary>
    /// Gets the negotiated outbound WebRTC video format, if video sending was negotiated.
    /// </summary>
    public VideoFormat? NegotiatedOutboundVideoFormat
    {
        get
        {
            lock (_sync)
            {
                return _negotiatedOutboundVideoFormat;
            }
        }
    }

    public double PlaybackRate
    {
        get
        {
            lock (_sync)
            {
                return _playbackRate;
            }
        }
        set
        {
            if (value != 1d)
            {
                throw new NotSupportedException("WebRTC live streams do not support playback-rate changes.");
            }

            lock (_sync)
            {
                _playbackRate = value;
            }
        }
    }

    public double Volume
    {
        get
        {
            lock (_sync)
            {
                return _volume;
            }
        }
        set
        {
            if (value is < 0d or > 1d || double.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "Volume must be between 0.0 and 1.0.");
            }

            lock (_sync)
            {
                RuntimeCompat.NotDisposed(_disposed, this);
                _volume = value;
                _audioOutput.SetVolume(_volume, _isMuted);
                _sharedLease?.Session.SyncAudioControls(_volume, _isMuted);
            }
        }
    }

    public bool IsMuted
    {
        get
        {
            lock (_sync)
            {
                return _isMuted;
            }
        }
        set
        {
            lock (_sync)
            {
                _isMuted = value;
                _audioOutput.SetVolume(_volume, _isMuted);
                _sharedLease?.Session.SyncAudioControls(_volume, _isMuted);
            }
        }
    }

    public IMediaVideoOutput? VideoOutput
    {
        get => Volatile.Read(ref _videoOutput);
        set
        {
            lock (_sync)
            {
                Volatile.Write(ref _videoOutput, value);
                Volatile.Write(ref _consecutiveD3D11Failures, 0);
                UpdateDecoderOutputPreferences();
                _sharedLease?.Session.RefreshHardwareOutputPreference();
            }
        }
    }

    private void UpdateDecoderOutputPreferences()
    {
        if (_decoder is null)
        {
            return;
        }

        var output = _videoOutput;
        var wantsD3D11 = OperatingSystem.IsWindows() &&
            (output?.PreferredFrameStorage == MediaFrameStorageKind.D3D11Texture
            || (output?.Supports(MediaFrameStorageKind.D3D11Texture, MediaPixelFormat.Unknown) ?? false));
        _decoder.CanOutputD3D11Texture = wantsD3D11;
        if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
        {
            var wantsDmaBuf = OperatingSystem.IsLinux() &&
                (output?.PreferredFrameStorage == MediaFrameStorageKind.DmaBuf
                || (output?.Supports(MediaFrameStorageKind.DmaBuf, MediaPixelFormat.Unknown) ?? false));
            ffmpegDecoder.CanOutputDmaBuf = wantsDmaBuf;
        }
#if ANDROID
        if (_decoder is AndroidWebRtcVideoDecoder androidDecoder)
        {
            androidDecoder.SetVideoOutput(output);
        }
#endif
    }

    public TimeSpan Position => _playbackStopwatch.Elapsed;

    public TimeSpan? Duration => null;

    public bool CanSeek => false;

    public bool CanPause => false;

    /// <summary>
    /// The video sink bridging SIPSorcery's video pipeline to FrameFlux.
    /// </summary>
    public WebRtcVideoSink VideoSink => _videoSink;

    /// <summary>
    /// Direct access to the frame buffer pool.
    /// </summary>
    public WebRtcFrameBufferPool FrameBufferPool => _framePool;

    public MediaSnapshot? LatestSnapshot
    {
        get
        {
            lock (_sync)
            {
                return _latestSnapshot;
            }
        }
    }

    public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;

    public event EventHandler<MediaPlaybackErrorEventArgs>? Error;

    public event EventHandler<MediaVideoFrame>? FrameReceived
    {
        add
        {
            lock (_sync)
            {
                Volatile.Write(ref _frameReceived, _frameReceived + value);
            }
        }
        remove
        {
            lock (_sync)
            {
                Volatile.Write(ref _frameReceived, _frameReceived - value);
            }
        }
    }

    public async ValueTask OpenAsync(
        MediaSource source,
        MediaOpenOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(source, nameof(source));
        options?.Validate();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            await StopInternalAsync(cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                _source = source;
                _options = options ?? new MediaOpenOptions();
                _lastError = null;
                _decodeMilliseconds = 0d;
                _videoWidth = 0;
                _videoHeight = 0;
                _videoFrameRate = 0d;
                _lastPresentedFrameTimestamp = 0;
                _lastPacedFrameTimestamp = 0;
                _droppedVideoFrames = 0;
                _videoCodecName = null;
                _audioCodecName = null;
                _audioSampleRate = 0;
                _audioChannels = 0;
                _reconnectConsecutiveFailures = 0;
                _reconnectTotalAttempts = 0;
                _reconnectRecoveryCount = 0;
                _reconnectNextDelay = TimeSpan.Zero;
                _decoder.DecodingPolicy = _options.Video.DecodingPolicy;
                if (_decoder is FfmpegWebRtcVideoDecoder ffmpegVideoDecoder)
                {
                    ffmpegVideoDecoder.HardwareMemoryProfile = _options.Video.HardwareMemoryProfile;
                    ffmpegVideoDecoder.HardwareDeviceSharing = _options.Video.HardwareDeviceSharing;
                    ffmpegVideoDecoder.ExtraHardwareFrames = _options.Video.ExtraHardwareFrames;
                }
                UpdateDecoderOutputPreferences();
            }

            if (_options.SessionSharing == MediaSessionSharingMode.Shared)
            {
                SetState(MediaPlaybackState.Opening);
                var lease = await _sessionPool.AcquireAsync(
                    source,
                    _options,
                    _webrtcOptions,
                    opts => new WebRtcMediaPlayer(opts, _sessionPool),
                    cancellationToken).ConfigureAwait(false);
                lock (_sync)
                {
                    _sharedLease = lease;
                }

                lease.Session.SyncAudioControls(_volume, _isMuted);
                SetState(MediaPlaybackState.Ready);
                return;
            }

            await OpenDedicatedSessionCoreAsync(source, _options, cancellationToken).ConfigureAwait(false);
            SetState(MediaPlaybackState.Ready);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CleanupFailedOpenAsync().ConfigureAwait(false);
            SetState(MediaPlaybackState.Stopped);
            throw;
        }
        catch (Exception ex)
        {
            await CleanupFailedOpenAsync().ConfigureAwait(false);
            ReportError(new MediaPlaybackError(
                "OpenFailed",
                ex.Message,
                IsRecoverable: false,
                ex));
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task OpenDedicatedSessionCoreAsync(
        MediaSource source,
        MediaOpenOptions openOptions,
        CancellationToken cancellationToken)
    {
        var resolvedEndpoint = WebRtcEndpointResolver.Resolve(source, _webrtcOptions);
        var effectiveVideoDirection = _webrtcOptions.VideoDirection;
        var effectiveAudioDirection = _webrtcOptions.AudioDirection;
        if (resolvedEndpoint.Kind == WebRtcEndpointKind.Whip &&
            effectiveVideoDirection == WebRtcMediaDirection.ReceiveOnly &&
            effectiveAudioDirection == WebRtcMediaDirection.ReceiveOnly)
        {
            effectiveVideoDirection = WebRtcMediaDirection.SendOnly;
            effectiveAudioDirection = openOptions.Audio.IsEnabled
                ? WebRtcMediaDirection.SendOnly
                : WebRtcMediaDirection.ReceiveOnly;
        }

        if (effectiveVideoDirection != WebRtcMediaDirection.SendOnly)
        {
            if (openOptions.Video.DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired &&
                (_decoder is DefaultWebRtcVideoDecoder ||
                 _decoder is FfmpegWebRtcVideoDecoder && !OperatingSystem.IsWindows()))
            {
                throw new NotSupportedException("WebRTC hardware decoding is unavailable on this platform.");
            }

#if ANDROID
            if (openOptions.Video.DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired &&
                _decoder is AndroidWebRtcVideoDecoder androidDecoder && !androidDecoder.CanUseSurface)
            {
                throw new NotSupportedException(
                    "Android WebRTC hardware decoding requires a Surface video output.");
            }
#endif

            if (_decoder is DefaultWebRtcVideoDecoder)
            {
                throw new NotSupportedException(
                    "WebRTC video decoding requires loadable native FFmpeg libraries or a custom IWebRtcVideoDecoder.");
            }
        }

#if !ANDROID
        if (_audioOutput is WebRtcWaveOutAudioOutput waveOut)
        {
            waveOut.Configure(openOptions.Audio.OutputDeviceId, openOptions.Audio.BufferDuration);
        }
#endif

        SetState(MediaPlaybackState.Opening);

        lock (_sync)
        {
            _endpointKind = resolvedEndpoint.Kind;
            _effectiveVideoDirection = effectiveVideoDirection;
            _effectiveAudioDirection = effectiveAudioDirection;
            _negotiatedOutboundAudioFormat = null;
            _negotiatedOutboundVideoFormat = null;
        }

        var config = new RTCConfiguration
        {
            iceServers = resolvedEndpoint.IceServers
        };

        var pc = new RTCPeerConnection(config);
#if ANDROID && DEBUG
        pc.oniceconnectionstatechange += state => global::Android.Util.Log.Info("FrameFluxICE",
            $"ICE {state}; local candidates: {string.Join("; ", pc.GetRtpChannel().Candidates.Select(c => c.candidate))}");
#endif
        var connectionGeneration = Interlocked.Increment(ref _peerConnectionGeneration);
        Action? drainOutput = null;
#if ANDROID
        drainOutput = () =>
        {
            if (_decoder is AndroidWebRtcVideoDecoder androidDecoder) androidDecoder.DrainPendingOutput();
        };
#endif
        var decodeQueue = new WebRtcVideoDecodeQueue((frame, refresh) =>
        {
            if (connectionGeneration != Interlocked.Read(ref _peerConnectionGeneration)) return;
            if (refresh) _decoderRefreshPending = true;
            DecodeVideoFrame(frame.Endpoint, frame.Timestamp, frame.Payload, frame.Format);
        }, _lossDetector.RequestKeyFrameRateLimited, _webrtcOptions, drainOutput);
        _videoDecodeQueue = decodeQueue;
        lock (_sync)
        {
            _peerConnection = pc;
        }

        // Configure video track (RecvOnly by default; SendRecv / SendOnly when bidirectional or WHIP)
        var videoTrack = new MediaStreamTrack(
            _videoSink.GetVideoSinkFormats(),
            MapStreamDirection(effectiveVideoDirection));
        pc.addTrack(videoTrack);
        if (effectiveVideoDirection != WebRtcMediaDirection.SendOnly &&
            _webrtcOptions.VideoRtpReorderTimeout > TimeSpan.Zero)
        {
            pc.VideoStream?.AddBuffer(_webrtcOptions.VideoRtpReorderTimeout);
        }

        // Configure audio track if audio reception or outbound audio transmission is enabled
        if (openOptions.Audio.IsEnabled || effectiveAudioDirection != WebRtcMediaDirection.ReceiveOnly)
        {
            var audioFormats = new List<AudioFormat>();
            var canDecodeOpus = _audioDecoder is not null && _audioDecoder.CanDecode(AudioCodecsEnum.OPUS);
            var canEncodeOpus = effectiveAudioDirection != WebRtcMediaDirection.ReceiveOnly &&
                                ((_webrtcOptions.AudioEncoder?.CanEncode(AudioCodecsEnum.OPUS) ?? false) ||
                                 FfmpegWebRtcOpusAudioEncoder.IsSupported);
            if (canDecodeOpus || canEncodeOpus)
            {
                audioFormats.Add(new AudioFormat(
                    AudioCodecsEnum.OPUS,
                    111,
                    48000,
                    2,
                    "minptime=10;useinbandfec=1"));
            }

            audioFormats.Add(new AudioFormat(AudioCodecsEnum.PCMA, 8));
            audioFormats.Add(new AudioFormat(AudioCodecsEnum.PCMU, 0));

            var audioTrack = new MediaStreamTrack(
                audioFormats,
                MapStreamDirection(effectiveAudioDirection));
            pc.addTrack(audioTrack);
        }

        pc.OnAudioFormatsNegotiated += formats =>
        {
            if (connectionGeneration != Interlocked.Read(ref _peerConnectionGeneration) ||
                formats is null || formats.Count == 0)
            {
                return;
            }

            lock (_sync)
            {
                _negotiatedOutboundAudioFormat = formats[0];
            }
        };

        pc.OnVideoFormatsNegotiated += formats =>
        {
            if (connectionGeneration != Interlocked.Read(ref _peerConnectionGeneration) ||
                formats is null || formats.Count == 0)
            {
                return;
            }

            lock (_sync)
            {
                _negotiatedOutboundVideoFormat = formats[0];
            }
        };

        // Subscribe to PeerConnection events
        pc.OnVideoFrameReceived += (ep, ts, payload, fmt) =>
        {
            if (connectionGeneration != Interlocked.Read(ref _peerConnectionGeneration))
            {
                return;
            }

            _videoSink.GotVideoFrame(ep, ts, payload, fmt);
        };

        pc.OnAudioFrameReceived += frame =>
        {
            if (connectionGeneration == Interlocked.Read(ref _peerConnectionGeneration))
            {
                OnAudioFrameReceived(frame);
            }
        };

        pc.OnRtpPacketReceived += (ep, mediaType, rtpPacket) =>
        {
            if (connectionGeneration != Interlocked.Read(ref _peerConnectionGeneration))
            {
                return;
            }

            if (mediaType == SDPMediaTypesEnum.video)
            {
#if ANDROID
                var arrival = System.Diagnostics.Stopwatch.GetTimestamp();
                var previousArrival = Interlocked.Exchange(ref _lastVideoRtpArrival, arrival);
                if (previousArrival != 0 &&
                    RuntimeCompat.Elapsed(previousArrival, arrival).TotalMilliseconds > 500)
                {
                    global::Android.Util.Log.Warn("FrameFluxTiming",
                        $"RTP gap {RuntimeCompat.Elapsed(previousArrival, arrival).TotalMilliseconds:F0} ms");
                }
#endif
                var remoteSsrc = rtpPacket.Header.SyncSource;
                var previousSsrc = _lastVideoSsrc;
                var isFirstPacket = previousSsrc == 0;
                var streamChanged = previousSsrc != 0 && previousSsrc != remoteSsrc;
                _lastVideoSsrc = remoteSsrc;

                if (streamChanged)
                {
                    _encodedFrameGate.Reset();
                    decodeQueue.RequestRecovery();
                }

                var localSsrc = pc.VideoLocalTrack?.Ssrc ?? 12345678u;
                var packetLossDetected = _lossDetector.ProcessRtpPacket(
                    localSsrc,
                    remoteSsrc,
                    (ushort)rtpPacket.Header.SequenceNumber);

                if (packetLossDetected) decodeQueue.RequestRecovery();

                var completedFrame = _encodedFrameGate.CompletePacket(
                    rtpPacket.Header.Timestamp,
                    rtpPacket.Header.MarkerBit == 1,
                    packetLossDetected);
                if (completedFrame is { } frame)
                {
                    decodeQueue.Enqueue(frame);
                }

                if ((isFirstPacket || streamChanged) && !_hasReceivedKeyFrame)
                {
                    RequestKeyFrame();
                }
            }
        };

        pc.onconnectionstatechange += state =>
        {
            if (connectionGeneration != Interlocked.Read(ref _peerConnectionGeneration))
            {
                return;
            }

            if (state == RTCPeerConnectionState.connected)
            {
                OnPeerConnectionConnected();
                return;
            }

            // SIPSorcery can report peer "failed" for a transient ICE
            // disconnect during DTLS negotiation, then recover on the next
            // consent check. Faulting here would disable decode permanently.
            if (state == RTCPeerConnectionState.failed &&
                pc.iceConnectionState != RTCIceConnectionState.disconnected)
            {
                HandlePeerConnectionFailed(connectionGeneration, pc.iceConnectionState);
            }
        };

        // Negotiate SDP
        await NegotiateSdpAsync(pc, resolvedEndpoint, cancellationToken).ConfigureAwait(false);
        CaptureNegotiatedOutboundFormats(pc);
    }

    private void CaptureNegotiatedOutboundFormats(RTCPeerConnection pc)
    {
        try
        {
            var audioFormat = pc.AudioStream?.GetSendingFormat();
            var videoFormat = pc.VideoStream?.GetSendingFormat();
            var expectsInboundVideo = HasInboundTrack(pc.VideoRemoteTrack, _effectiveVideoDirection);
            var expectsInboundAudio = _options.Audio.IsEnabled &&
                HasInboundTrack(pc.AudioRemoteTrack, _effectiveAudioDirection);
            lock (_sync)
            {
                _expectsInboundVideo = expectsInboundVideo;
                _expectsInboundAudio = expectsInboundAudio;
                if (audioFormat is { } af && !af.IsEmpty())
                {
                    _negotiatedOutboundAudioFormat ??= af.ToAudioFormat();
                }

                if (videoFormat is { } vf && !vf.IsEmpty())
                {
                    _negotiatedOutboundVideoFormat ??= vf.ToVideoFormat();
                }
            }
        }
        catch
        {
            // Negotiated format may still arrive asynchronously on ICE/SDP answer completion.
        }
    }

    private static bool HasInboundTrack(
        MediaStreamTrack? remoteTrack,
        WebRtcMediaDirection localDirection) =>
        localDirection != WebRtcMediaDirection.SendOnly &&
        remoteTrack is not null &&
        remoteTrack.StreamStatus is MediaStreamStatusEnum.SendOnly or MediaStreamStatusEnum.SendRecv;

    private static MediaStreamStatusEnum MapStreamDirection(WebRtcMediaDirection direction) =>
        direction switch
        {
            WebRtcMediaDirection.SendReceive => MediaStreamStatusEnum.SendRecv,
            WebRtcMediaDirection.SendOnly => MediaStreamStatusEnum.SendOnly,
            _ => MediaStreamStatusEnum.RecvOnly
        };

    /// <summary>
    /// Starts local microphone capture and outbound RTP audio transmission (push-to-talk / intercom / WHIP audio).
    /// Capture hardware and encoders are acquired lazily only while transmission is active.
    /// </summary>
    public ValueTask StartAudioTransmitAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_sharedLease is not null)
            {
                return RuntimeCompat.Failure(
                    new NotSupportedException("Outbound audio transmission requires a dedicated WebRTC session."));
            }

            if (_peerConnection is null || _state is MediaPlaybackState.Idle or MediaPlaybackState.Stopped or MediaPlaybackState.Faulted)
            {
                return RuntimeCompat.Failure(
                    new InvalidOperationException("Open a WebRTC session before starting audio transmission."));
            }

            if (_effectiveAudioDirection == WebRtcMediaDirection.ReceiveOnly)
            {
                return RuntimeCompat.Failure(
                    new InvalidOperationException(
                        "Audio transmission is disabled in ReceiveOnly mode. Configure WebRtcPlayerOptions.AudioDirection to SendReceive or SendOnly."));
            }
        }

        lock (_transmitSync)
        {
            if (_isAudioTransmitting)
            {
                return default;
            }

            var input = EnsureAudioInputLocked();
            input.SamplesCaptured += OnLocalAudioInputSamples;
            try
            {
                input.Start();
                _isAudioTransmitting = true;
            }
            catch
            {
                input.SamplesCaptured -= OnLocalAudioInputSamples;
                throw;
            }
        }

        return default;
    }

    /// <summary>
    /// Immediately stops microphone capture and outbound RTP audio transmission, releasing the capture device.
    /// </summary>
    public ValueTask StopAudioTransmitAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StopAudioTransmitCore(releaseOwnedResources: false);
        return default;
    }

    /// <summary>
    /// Encodes 16-bit interleaved PCM audio samples to the negotiated outbound WebRTC codec (Opus, PCMA, or PCMU)
    /// and transmits the resulting RTP audio packet.
    /// </summary>
    public bool SendAudioSamples(
        ReadOnlySpan<short> pcmSamples,
        int sampleRate = 48000,
        int channels = 1)
    {
        if (pcmSamples.IsEmpty || sampleRate <= 0 || channels <= 0)
        {
            return false;
        }

        RTCPeerConnection? pc;
        AudioFormat targetFormat;
        lock (_sync)
        {
            if (_disposed || _peerConnection is null || _effectiveAudioDirection == WebRtcMediaDirection.ReceiveOnly)
            {
                return false;
            }

            pc = _peerConnection;
            targetFormat = ResolveOutboundAudioFormatLocked(pc);
        }

        byte[] payload;
        uint durationRtpUnits;
        lock (_transmitSync)
        {
            if (_disposed)
            {
                return false;
            }

            var encoder = EnsureAudioEncoderLocked(targetFormat.Codec);
            if (!encoder.TryEncode(pcmSamples, sampleRate, channels, targetFormat, out payload, out durationRtpUnits) ||
                payload.Length == 0)
            {
                return false;
            }
        }

        try
        {
            pc.SendAudio(durationRtpUnits, payload);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sends an already-encoded RTP audio payload (matching the negotiated outbound audio codec) directly over WebRTC.
    /// </summary>
    public bool SendEncodedAudioFrame(uint durationRtpUnits, byte[] encodedPayload)
    {
        RuntimeCompat.NotNull(encodedPayload, nameof(encodedPayload));
        if (encodedPayload.Length == 0)
        {
            return false;
        }

        RTCPeerConnection? pc;
        lock (_sync)
        {
            if (_disposed || _peerConnection is null || _effectiveAudioDirection == WebRtcMediaDirection.ReceiveOnly)
            {
                return false;
            }

            pc = _peerConnection;
        }

        try
        {
            pc.SendAudio(durationRtpUnits, encodedPayload);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sends an encoded video frame (for example Annex-B H.264 / H.265 / VP8) over the outbound WebRTC video track
    /// (for WHIP publishing or bidirectional video).
    /// </summary>
    public bool SendEncodedVideoFrame(uint durationRtpUnits, byte[] encodedFrame)
    {
        RuntimeCompat.NotNull(encodedFrame, nameof(encodedFrame));
        if (encodedFrame.Length == 0)
        {
            return false;
        }

        RTCPeerConnection? pc;
        lock (_sync)
        {
            if (_disposed || _peerConnection is null || _effectiveVideoDirection == WebRtcMediaDirection.ReceiveOnly)
            {
                return false;
            }

            pc = _peerConnection;
        }

        try
        {
            pc.SendVideo(durationRtpUnits, encodedFrame);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnLocalAudioInputSamples(object? sender, ReadOnlyMemory<short> samples)
    {
        if (!_isAudioTransmitting || _disposed || samples.IsEmpty)
        {
            return;
        }

        var input = sender as IWebRtcAudioInput;
        var sampleRate = input?.SampleRate ?? 48000;
        var channels = input?.Channels ?? 1;
        _ = SendAudioSamples(samples.Span, sampleRate, channels);
    }

    private AudioFormat ResolveOutboundAudioFormatLocked(RTCPeerConnection pc)
    {
        if (_negotiatedOutboundAudioFormat is { } negotiated)
        {
            return negotiated;
        }

        var sending = pc.AudioStream?.GetSendingFormat();
        if (sending is { } sdpFormat && !sdpFormat.IsEmpty())
        {
            var resolved = sdpFormat.ToAudioFormat();
            _negotiatedOutboundAudioFormat = resolved;
            return resolved;
        }

        return new AudioFormat(AudioCodecsEnum.PCMA, 8);
    }

    private IWebRtcAudioInput EnsureAudioInputLocked()
    {
        if (_audioInput is not null)
        {
            return _audioInput;
        }

        if (_webrtcOptions.AudioInput is not null)
        {
            _audioInput = _webrtcOptions.AudioInput;
            _ownsAudioInput = false;
            return _audioInput;
        }

#if ANDROID
        _audioInput = new WebRtcAudioRecordInput(sampleRate: 48000, channels: 1);
        _ownsAudioInput = true;
#else
        if (OperatingSystem.IsWindows())
        {
            _audioInput = new WebRtcWaveInAudioInput(
                sampleRate: 48000,
                channels: 1,
                deviceId: _webrtcOptions.AudioInputDeviceId);
            _ownsAudioInput = true;
        }
        else if (OperatingSystem.IsLinux())
        {
            _audioInput = new WebRtcAlsaAudioInput(
                sampleRate: 48000,
                channels: 1,
                deviceId: _webrtcOptions.AudioInputDeviceId);
            _ownsAudioInput = true;
        }
        else
        {
            _audioInput = NullWebRtcAudioInput.Instance;
            _ownsAudioInput = false;
        }
#endif
        return _audioInput;
    }

    private IWebRtcAudioEncoder EnsureAudioEncoderLocked(AudioCodecsEnum codec)
    {
        if (_audioEncoder is not null && _audioEncoder.CanEncode(codec))
        {
            return _audioEncoder;
        }

        if (_webrtcOptions.AudioEncoder is not null && _webrtcOptions.AudioEncoder.CanEncode(codec))
        {
            if (_ownsAudioEncoder)
            {
                _audioEncoder?.Dispose();
            }

            _audioEncoder = _webrtcOptions.AudioEncoder;
            _ownsAudioEncoder = false;
            return _audioEncoder;
        }

        if (_ownsAudioEncoder)
        {
            _audioEncoder?.Dispose();
        }

        if (codec == AudioCodecsEnum.OPUS && FfmpegWebRtcOpusAudioEncoder.IsSupported)
        {
            _audioEncoder = new FfmpegWebRtcOpusAudioEncoder(_webrtcOptions.OutboundAudioBitrate);
            _ownsAudioEncoder = true;
            return _audioEncoder;
        }

        _audioEncoder = new G711WebRtcAudioEncoder();
        _ownsAudioEncoder = true;
        return _audioEncoder;
    }

    private void StopAudioTransmitCore(bool releaseOwnedResources)
    {
        IWebRtcAudioInput? inputToStop = null;
        IWebRtcAudioInput? inputToDispose = null;
        IWebRtcAudioEncoder? encoderToDispose = null;

        lock (_transmitSync)
        {
            _isAudioTransmitting = false;
            if (_audioInput is not null)
            {
                _audioInput.SamplesCaptured -= OnLocalAudioInputSamples;
                inputToStop = _audioInput;
                if (releaseOwnedResources)
                {
                    if (_ownsAudioInput)
                    {
                        inputToDispose = _audioInput;
                    }

                    _audioInput = null;
                    _ownsAudioInput = false;
                }
            }

            if (_audioEncoder is not null)
            {
                _audioEncoder.Reset();
                if (releaseOwnedResources)
                {
                    if (_ownsAudioEncoder)
                    {
                        encoderToDispose = _audioEncoder;
                    }

                    _audioEncoder = null;
                    _ownsAudioEncoder = false;
                }
            }
        }

        try
        {
            inputToStop?.Stop();
        }
        catch
        {
        }

        try
        {
            inputToDispose?.Dispose();
        }
        catch
        {
        }

        try
        {
            encoderToDispose?.Dispose();
        }
        catch
        {
        }
    }

    public async ValueTask PlayAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_state != MediaPlaybackState.Ready && _state != MediaPlaybackState.Paused)
            {
                if (_state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering)
                {
                    return;
                }

                throw new InvalidOperationException($"Cannot play in state '{_state}'. Call OpenAsync first.");
            }

            SharedWebRtcSessionLease? sharedLease;
            lock (_sync)
            {
                sharedLease = _sharedLease;
            }

            if (sharedLease is not null)
            {
                _playbackStopwatch.Restart();
                _playbackActive = true;
                await sharedLease.Session.AttachConsumerAsync(this, cancellationToken).ConfigureAwait(false);
                var sharedState = sharedLease.Session.State;
                SetState(sharedState is MediaPlaybackState.Idle or MediaPlaybackState.Ready
                    ? MediaPlaybackState.Buffering
                    : sharedState);
                return;
            }

            _playbackStopwatch.Restart();
            await _videoSink.StartVideoSink().ConfigureAwait(false);
            _audioOutput.Resume();
            _framePool.StartAcceptingReturns();
            MediaPlaybackState initialPlayState;
            lock (_sync)
            {
                _playbackActive = true;
                initialPlayState = !_expectsInboundVideo &&
                                   !_expectsInboundAudio &&
                                   _peerConnection?.connectionState == RTCPeerConnectionState.connected
                    ? MediaPlaybackState.Playing
                    : MediaPlaybackState.Buffering;
            }

            SetState(initialPlayState);
            if (_effectiveVideoDirection != WebRtcMediaDirection.SendOnly)
            {
                StartKeyFrameRequester();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("WebRTC live streams do not support pause.");
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _state == MediaPlaybackState.Stopped || _state == MediaPlaybackState.Idle)
            {
                return;
            }

            SetState(MediaPlaybackState.Stopping);
            await StopInternalAsync(cancellationToken).ConfigureAwait(false);
            SetState(MediaPlaybackState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("WebRTC live streams do not support seeking.");
    }

    public async ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SharedWebRtcSessionLease? sharedLease;
        lock (_sync)
        {
            sharedLease = _sharedLease;
        }

        if (sharedLease is not null)
        {
            return await sharedLease.Session.CaptureSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }

        TaskCompletionSource<MediaSnapshot?>? waitTcs = null;
        lock (_sync)
        {
            if (_options.Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame &&
                _latestSnapshot is { } cached)
            {
                return cached with { Data = cached.Data.ToArray() };
            }

            if (_disposed || _state is not (MediaPlaybackState.Playing or MediaPlaybackState.Buffering))
            {
                return null;
            }

            _pendingSnapshotTcs ??= new TaskCompletionSource<MediaSnapshot?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            waitTcs = _pendingSnapshotTcs;
        }

        if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
        {
            ffmpegDecoder.RequestSingleSnapshot();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            var captured = await waitTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return captured is null ? null : captured with { Data = captured.Data.ToArray() };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pendingSnapshotTcs, waitTcs))
                {
                    _pendingSnapshotTcs = null;
                }
            }

            return null;
        }
    }

    public ValueTask StartRecordingAsync(
        MediaRecordingOptions options,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(options, nameof(options));
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        SharedWebRtcSessionLease? sharedLease;
        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            sharedLease = _sharedLease;
            if (sharedLease is null &&
                _state is not (MediaPlaybackState.Playing or MediaPlaybackState.Buffering or MediaPlaybackState.Ready))
            {
                return RuntimeCompat.Failure(
                    new InvalidOperationException("Open and play a WebRTC stream before recording."));
            }
        }

        if (sharedLease is not null)
        {
            return sharedLease.Session.StartRecordingAsync(options, cancellationToken);
        }

        lock (_recordingSync)
        {
            if (_recorder is { IsActive: true })
            {
                return RuntimeCompat.Failure(
                    new InvalidOperationException("Recording is already active for this player."));
            }

            if (_recorder is { } stale)
            {
                Volatile.Write(ref _recorder, null);
                stale.Dispose();
            }

            var recorder = new WebRtcStreamRecorder(options, () =>
            {
                lock (_sync)
                {
                    return (_videoWidth, _videoHeight);
                }
            });
            Volatile.Write(ref _recorder, recorder);
            _lastRecordingStatistics = recorder.GetStatistics();
        }

        RequestKeyFrame();
        return default;
    }

    public ValueTask<MediaRecordingStatistics> StopRecordingAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SharedWebRtcSessionLease? sharedLease;
        lock (_sync)
        {
            sharedLease = _sharedLease;
        }

        if (sharedLease is not null)
        {
            return sharedLease.Session.StopRecordingAsync(cancellationToken);
        }

        return RuntimeCompat.Result(StopRecordingCore());
    }

    private MediaRecordingStatistics StopRecordingCore()
    {
        WebRtcStreamRecorder? recorder;
        lock (_recordingSync)
        {
            recorder = Interlocked.Exchange(ref _recorder, null);
            if (recorder is null)
            {
                return _lastRecordingStatistics;
            }
        }

        var stats = recorder.Stop();
        lock (_recordingSync)
        {
            _lastRecordingStatistics = stats;
        }

        return stats;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync) return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
            {
                ffmpegDecoder.OneShotSnapshotCaptured -= OnDecoderOneShotSnapshot;
            }
            if (_decoder is IWebRtcDirectSurfaceVideoDecoder directSurfaceDecoder)
            {
                directSurfaceDecoder.SurfaceVideoSizeChanged -= OnDirectSurfaceVideoSizeChanged;
                directSurfaceDecoder.SurfaceFrameRendered -= OnDirectSurfaceFrameRendered;
            }
            await StopInternalAsync(CancellationToken.None).ConfigureAwait(false);
            if (_ownsAudioDecoder)
            {
                _audioDecoder?.Dispose();
            }
            StopAudioTransmitCore(releaseOwnedResources: true);
            _audioOutput.Dispose();
            _decoder.Dispose();
            _framePool.Dispose();
            _videoSink.Dispose();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    /// <summary>
    /// Manually delivers an already prepared <see cref="IMediaFrameLease"/> into the playback pipeline.
    /// Useful for custom decoders or external frame feeds.
    /// </summary>
    public void DeliverFrame(IMediaFrameLease frameLease)
    {
        RuntimeCompat.NotNull(frameLease, nameof(frameLease));

        if (_disposed || !IsPlaybackPipelineActive)
        {
            frameLease.Dispose();
            return;
        }

        var nowTicks = Stopwatch.GetTimestamp();
        if (_options.Video.MaximumFrameRate is { } maxFps && maxFps > 0d)
        {
            var minIntervalSeconds = 1d / maxFps;
            var prevPaced = Interlocked.Read(ref _lastPacedFrameTimestamp);
            if (prevPaced != 0 &&
                RuntimeCompat.Elapsed(prevPaced, nowTicks).TotalSeconds < minIntervalSeconds)
            {
                Interlocked.Increment(ref _droppedVideoFrames);
                frameLease.Dispose();
                return;
            }

            Interlocked.Exchange(ref _lastPacedFrameTimestamp, nowTicks);
        }

        var prevPresented = Interlocked.Exchange(ref _lastPresentedFrameTimestamp, nowTicks);
        var measuredFps = prevPresented != 0
            ? 1d / Math.Max(0.0001d, RuntimeCompat.Elapsed(prevPresented, nowTicks).TotalSeconds)
            : 0d;
        lock (_sync)
        {
            _videoWidth = frameLease.Width;
            _videoHeight = frameLease.Height;
            if (measuredFps is > 0.1d and < 500d)
            {
                _videoFrameRate = _videoFrameRate <= 0d
                    ? measuredFps
                    : (_videoFrameRate * 0.85d) + (measuredFps * 0.15d);
            }
        }

        var output = Volatile.Read(ref _videoOutput);
        var frameReceived = Volatile.Read(ref _frameReceived);

        var seq = Interlocked.Increment(ref _frameSequence);
        var now = DateTimeOffset.UtcNow;
        var keepLatestFrame = _options.Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame;
        var snapshotRequested = Volatile.Read(ref _pendingSnapshotTcs) is not null;

        // Create snapshot or MediaVideoFrame if needed
        if (frameReceived is not null || keepLatestFrame || snapshotRequested)
        {
            if (frameLease.TryGetCpuBuffer(out var cpuBuf) &&
                TryCopyCpuFrameBytes(frameLease, cpuBuf, out var data, out var snapshotStride))
            {
                if (keepLatestFrame || snapshotRequested)
                {
                    var snapshot = new MediaSnapshot(
                        data,
                        frameLease.Width,
                        frameLease.Height,
                        snapshotStride,
                        frameLease.PixelFormat,
                        now);
                    TaskCompletionSource<MediaSnapshot?>? pendingTcs;
                    lock (_sync)
                    {
                        if (keepLatestFrame)
                        {
                            _latestSnapshot = snapshot;
                        }

                        pendingTcs = _pendingSnapshotTcs;
                        _pendingSnapshotTcs = null;
                    }

                    pendingTcs?.TrySetResult(snapshot);
                }

                PublishFrameReceived(frameReceived, new MediaVideoFrame(
                    data,
                    frameLease.Width,
                    frameLease.Height,
                    snapshotStride,
                    frameLease.PixelFormat,
                    seq,
                    now));
            }
        }

        // Present to video output
        PresentFrameToOutput(frameLease, output);
        MarkMediaFlowActive(isVideo: true);
    }

    private void PresentFrameToOutput(IMediaFrameLease frameLease, IMediaVideoOutput? output)
    {
        if (output is null)
        {
            frameLease.Dispose();
            return;
        }

        // Case 1: Hardware texture frame (Windows D3D11Texture / Linux DmaBuf)
        if (frameLease.StorageKind is MediaFrameStorageKind.D3D11Texture or MediaFrameStorageKind.DmaBuf)
        {
            var isDmaBuf = frameLease.StorageKind == MediaFrameStorageKind.DmaBuf;
            if (!output.Supports(frameLease.StorageKind, frameLease.PixelFormat))
            {
                frameLease.Dispose();
                if (isDmaBuf)
                {
                    if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
                    {
                        ffmpegDecoder.CanOutputDmaBuf = false;
                    }
                }
                else
                {
                    _decoder.CanOutputD3D11Texture = false;
                }
                return;
            }

            if (output.TryPresent(frameLease))
            {
                Volatile.Write(ref _consecutiveD3D11Failures, 0);
                // Directly presented on GPU (GpuComposition / NativeSurface)
                return;
            }

            // Require consecutive failures before permanently falling back to CPU decoding
            frameLease.Dispose();
            if (Interlocked.Increment(ref _consecutiveD3D11Failures) >= 3)
            {
                if (isDmaBuf)
                {
                    if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
                    {
                        ffmpegDecoder.CanOutputDmaBuf = false;
                    }
                }
                else
                {
                    _decoder.CanOutputD3D11Texture = false;
                }
            }
            return;
        }

        // Case 2: Check if output supports the frame directly
        if (output.Supports(frameLease.StorageKind, frameLease.PixelFormat))
        {
            if (!output.TryPresent(frameLease))
            {
                frameLease.Dispose();
            }
            return;
        }

        // If output only supports BGRA32 and we have YUV420P or NV12, convert to BGRA32
        if (output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Bgra32) &&
            frameLease.TryGetCpuBuffer(out var srcBuf))
        {
            if (frameLease.Width <= 0 || frameLease.Height <= 0)
            {
                frameLease.Dispose();
                return;
            }

            var bgraStride = frameLease.Width * 4;
            var requiredSize = bgraStride * frameLease.Height;
            if (requiredSize <= 0)
            {
                frameLease.Dispose();
                return;
            }

            var bgraBuffer = _framePool.Rent(requiredSize);
            var bgraLease = new WebRtcMediaFrameLease(bgraBuffer, requiredSize, _framePool);
            bgraLease.ResetBgra(frameLease.Width, frameLease.Height, bgraStride);

            if (frameLease.PixelFormat == MediaPixelFormat.Yuv420P)
            {
                var isFullRange = (frameLease as WebRtcMediaFrameLease)?.IsFullRange ?? false;
                WebRtcPixelConverter.Yuv420PToBgra32(
                    srcBuf.Plane0,
                    srcBuf.Plane0Stride,
                    srcBuf.Plane1,
                    srcBuf.Plane1Stride,
                    srcBuf.Plane2,
                    srcBuf.Plane2Stride,
                    bgraBuffer,
                    frameLease.Width,
                    frameLease.Height,
                    bgraStride,
                    isFullRange);
            }
            else if (frameLease.PixelFormat == MediaPixelFormat.Nv12)
            {
                WebRtcPixelConverter.Nv12ToBgra32(
                    srcBuf.Plane0,
                    srcBuf.Plane0Stride,
                    srcBuf.Plane1,
                    srcBuf.Plane1Stride,
                    bgraBuffer,
                    frameLease.Width,
                    frameLease.Height,
                    bgraStride);
            }

            frameLease.Dispose();

            var presentedLease = MaybeDownscaleBgraLease(bgraLease, _options.Video.MaximumWidth, _options.Video.MaximumHeight);
            if (!output.TryPresent(presentedLease))
            {
                presentedLease.Dispose();
            }
            return;
        }

        // Unsupported format
        frameLease.Dispose();
    }

    private static unsafe bool TryCopyCpuFrameBytes(
        IMediaFrameLease frameLease,
        MediaCpuFrameBuffer cpuBuf,
        out byte[] data,
        out int stride)
    {
        if (cpuBuf.Buffer != IntPtr.Zero && cpuBuf.Size > 0)
        {
            data = RuntimeCompat.AllocateBytes(cpuBuf.Size);
            Marshal.Copy(cpuBuf.Buffer, data, 0, cpuBuf.Size);
            stride = cpuBuf.Plane0Stride;
            return true;
        }

        var height = frameLease.Height;
        if (height <= 0 || cpuBuf.Plane0 == IntPtr.Zero || cpuBuf.Plane0Stride <= 0)
        {
            data = [];
            stride = 0;
            return false;
        }

        var uvHeight = (height + 1) / 2;
        if (frameLease.PixelFormat == MediaPixelFormat.Yuv420P &&
            cpuBuf.Plane1 != IntPtr.Zero && cpuBuf.Plane2 != IntPtr.Zero &&
            cpuBuf.Plane1Stride > 0 && cpuBuf.Plane2Stride > 0)
        {
            var ySize = cpuBuf.Plane0Stride * height;
            var uSize = cpuBuf.Plane1Stride * uvHeight;
            var vSize = cpuBuf.Plane2Stride * uvHeight;
            data = RuntimeCompat.AllocateBytes(ySize + uSize + vSize);
            Marshal.Copy(cpuBuf.Plane0, data, 0, ySize);
            Marshal.Copy(cpuBuf.Plane1, data, ySize, uSize);
            Marshal.Copy(cpuBuf.Plane2, data, ySize + uSize, vSize);
            stride = cpuBuf.Plane0Stride;
            return true;
        }

        if (frameLease.PixelFormat == MediaPixelFormat.Nv12 &&
            cpuBuf.Plane1 != IntPtr.Zero && cpuBuf.Plane1Stride > 0)
        {
            var ySize = cpuBuf.Plane0Stride * height;
            var uvSize = cpuBuf.Plane1Stride * uvHeight;
            data = RuntimeCompat.AllocateBytes(ySize + uvSize);
            Marshal.Copy(cpuBuf.Plane0, data, 0, ySize);
            Marshal.Copy(cpuBuf.Plane1, data, ySize, uvSize);
            stride = cpuBuf.Plane0Stride;
            return true;
        }

        var plane0Size = cpuBuf.Plane0Stride * height;
        data = RuntimeCompat.AllocateBytes(plane0Size);
        Marshal.Copy(cpuBuf.Plane0, data, 0, plane0Size);
        stride = cpuBuf.Plane0Stride;
        return true;
    }

    private void OnVideoSinkRawImage(RawImage rawImage)
    {
        if (_disposed || !IsPlaybackPipelineActive || rawImage.Sample == IntPtr.Zero)
        {
            return;
        }

        var width = (int)rawImage.Width;
        var height = (int)rawImage.Height;
        var stride = rawImage.Stride;

        var pixelFormat = rawImage.PixelFormat switch
        {
            VideoPixelFormatsEnum.Bgra => MediaPixelFormat.Bgra32,
            VideoPixelFormatsEnum.I420 => MediaPixelFormat.Yuv420P,
            VideoPixelFormatsEnum.NV12 => MediaPixelFormat.Nv12,
            _ => MediaPixelFormat.Bgra32
        };

        var size = stride * height;
        if (pixelFormat == MediaPixelFormat.Yuv420P || pixelFormat == MediaPixelFormat.Nv12)
        {
            size = stride * height * 3 / 2;
        }

        var buffer = _framePool.Rent(size);
        unsafe
        {
            Buffer.MemoryCopy((void*)rawImage.Sample, (void*)buffer, size, size);
        }

        var lease = new WebRtcMediaFrameLease(buffer, size, _framePool);
        if (pixelFormat == MediaPixelFormat.Bgra32)
        {
            lease.ResetBgra(width, height, stride);
        }
        else if (pixelFormat == MediaPixelFormat.Yuv420P)
        {
            lease.ResetYuv420P(width, height, stride, stride / 2);
        }
        else if (pixelFormat == MediaPixelFormat.Nv12)
        {
            lease.ResetNv12(width, height, stride, stride);
        }

        DeliverFrame(lease);
    }

    private void OnVideoSinkSample(byte[] sample, uint width, uint height, int stride, VideoPixelFormatsEnum format)
    {
        if (_disposed || !IsPlaybackPipelineActive || sample.Length == 0)
        {
            return;
        }

        var w = (int)width;
        var h = (int)height;
        var pixelFormat = format switch
        {
            VideoPixelFormatsEnum.Bgra => MediaPixelFormat.Bgra32,
            VideoPixelFormatsEnum.I420 => MediaPixelFormat.Yuv420P,
            VideoPixelFormatsEnum.NV12 => MediaPixelFormat.Nv12,
            _ => MediaPixelFormat.Bgra32
        };

        var buffer = _framePool.Rent(sample.Length);
        Marshal.Copy(sample, 0, buffer, sample.Length);

        var lease = new WebRtcMediaFrameLease(buffer, sample.Length, _framePool);
        if (pixelFormat == MediaPixelFormat.Bgra32)
        {
            lease.ResetBgra(w, h, stride);
        }
        else if (pixelFormat == MediaPixelFormat.Yuv420P)
        {
            lease.ResetYuv420P(w, h, stride, stride / 2);
        }
        else if (pixelFormat == MediaPixelFormat.Nv12)
        {
            lease.ResetNv12(w, h, stride, stride);
        }

        DeliverFrame(lease);
    }

    private void OnVideoFrameReceived(IPEndPoint endpoint, uint timestamp, byte[] payload, VideoFormat format)
    {
        bool deferUntilRtpValidation;
        lock (_sync)
        {
            deferUntilRtpValidation = _peerConnection is not null;
        }

        if (deferUntilRtpValidation)
        {
            _encodedFrameGate.Queue(new WebRtcEncodedFrame(endpoint, timestamp, payload, format));
            return;
        }

        DecodeVideoFrame(endpoint, timestamp, payload, format);
    }

    private void DecodeVideoFrame(IPEndPoint endpoint, uint timestamp, byte[] payload, VideoFormat format)
    {
        if (_disposed || !IsPlaybackPipelineActive)
        {
            return;
        }

        var activeRecorder = Volatile.Read(ref _recorder);
        if (activeRecorder is not null)
        {
            activeRecorder.TryEnqueueVideoFrame(timestamp, payload, format);
        }

        var requiresKeyFrameRecovery = format.Codec is VideoCodecsEnum.H264 or VideoCodecsEnum.H265;
        if (requiresKeyFrameRecovery && (!_hasReceivedKeyFrame || _decoderRefreshPending))
        {
            if (!IsKeyFrame(payload, format.Codec))
            {
                return;
            }

            if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
            {
                ffmpegDecoder.Flush();
            }
#if ANDROID
            if (_decoder is AndroidWebRtcVideoDecoder androidDecoder)
            {
                androidDecoder.Flush();
            }
#endif

            _decoderRefreshPending = false;
            _hasReceivedKeyFrame = true;
        }

        try
        {
            if (_decoder.CanDecode(format))
            {
                var decodeStart = Stopwatch.GetTimestamp();
                var decoded = _decoder.TryDecode(payload, format, _framePool, out var decodedFrame);
                if (decoded)
                {
                    var elapsedMs = RuntimeCompat.Elapsed(decodeStart).TotalMilliseconds;
                    lock (_sync)
                    {
                        _videoCodecName = format.Codec.ToString();
                        _decodeMilliseconds = _decodeMilliseconds <= 0d
                            ? elapsedMs
                            : (_decodeMilliseconds * 0.8d) + (elapsedMs * 0.2d);
                    }

                    if (decodedFrame is not null)
                    {
                        DeliverFrame(decodedFrame);
                    }
                }
            }
        }
        catch (WebRtcDecoderInputDroppedException)
        {
            _decoderRefreshPending = true;
            _videoDecodeQueue?.RequestRecovery();
            _lossDetector.RequestKeyFrameRateLimited();
        }
        catch (Exception exception)
        {
            ReportError(new MediaPlaybackError(
                "VideoDecodeFailed", exception.Message,
                IsRecoverable: false, exception));
        }
    }

    private async Task NegotiateSdpAsync(
        RTCPeerConnection pc,
        WebRtcResolvedEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        var effectiveTimeout = _options.Network.OpenTimeout is { } openTimeout &&
                               openTimeout != TimeSpan.FromSeconds(5)
            ? openTimeout
            : _webrtcOptions.SignalingTimeout;
        using var negotiationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        negotiationCts.CancelAfter(effectiveTimeout);
        cancellationToken = negotiationCts.Token;
        if (endpoint.Kind == WebRtcEndpointKind.Go2RtcWebSocket)
        {
            var offer = pc.createOffer();
            var enhancedOfferSdp = EnhanceSdpOffer(offer.sdp);
            var enhancedOffer = new RTCSessionDescriptionInit
            {
                type = RTCSdpType.offer,
                sdp = enhancedOfferSdp
            };
            await pc.setLocalDescription(enhancedOffer).ConfigureAwait(false);

            var signaling = await Go2RtcWebSocketSignaling.ConnectAndExchangeAsync(
                endpoint.EndpointUri!,
                pc,
                enhancedOfferSdp,
                cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                _wsSignaling = signaling;
            }

            var answerSdp = await signaling.WaitForAnswerAsync(cancellationToken).ConfigureAwait(false);

            var answer = new RTCSessionDescriptionInit
            {
                type = RTCSdpType.answer,
                sdp = answerSdp
            };

            var setResult = pc.setRemoteDescription(answer);
            if (setResult != SetDescriptionResultEnum.OK)
            {
                throw new InvalidOperationException($"Failed to set remote SDP description from WebSocket: {setResult}.");
            }

            signaling.OnRemoteDescriptionSet();
        }
        else if (endpoint.Kind is WebRtcEndpointKind.Whep or WebRtcEndpointKind.Whip)
        {
            var offer = pc.createOffer();
            var enhancedOfferSdp = EnhanceSdpOffer(offer.sdp);
            var enhancedOffer = new RTCSessionDescriptionInit
            {
                type = RTCSdpType.offer,
                sdp = enhancedOfferSdp
            };
            await pc.setLocalDescription(enhancedOffer).ConfigureAwait(false);

            var (answerSdp, sessionResourceUri) = await WebRtcEndpointResolver.ExchangeWhepOfferAsync(
                endpoint.EndpointUri!,
                enhancedOfferSdp,
                _webrtcOptions,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                _sessionResourceUri = sessionResourceUri;
            }

            var answer = new RTCSessionDescriptionInit
            {
                type = RTCSdpType.answer,
                sdp = answerSdp
            };

            var setResult = pc.setRemoteDescription(answer);
            if (setResult != SetDescriptionResultEnum.OK)
            {
                throw new InvalidOperationException($"Failed to set remote SDP description: {setResult}.");
            }
        }
        else if (endpoint.Kind == WebRtcEndpointKind.DirectSdp || endpoint.Kind == WebRtcEndpointKind.JsonConfig)
        {
            if (!string.IsNullOrWhiteSpace(endpoint.RawSdp))
            {
                var isOffer = endpoint.SdpType.Equals("offer", StringComparison.OrdinalIgnoreCase);
                if (isOffer)
                {
                    var remoteOffer = new RTCSessionDescriptionInit
                    {
                        type = RTCSdpType.offer,
                        sdp = endpoint.RawSdp
                    };
                    var setResult = pc.setRemoteDescription(remoteOffer);
                    if (setResult != SetDescriptionResultEnum.OK)
                    {
                        throw new InvalidOperationException($"Failed to set remote SDP offer: {setResult}.");
                    }
                    var answer = pc.createAnswer();
                    await pc.setLocalDescription(answer).ConfigureAwait(false);
                }
                else
                {
                    var offer = pc.createOffer();
                    var enhancedOfferSdp = EnhanceSdpOffer(offer.sdp);
                    var enhancedOffer = new RTCSessionDescriptionInit
                    {
                        type = RTCSdpType.offer,
                        sdp = enhancedOfferSdp
                    };
                    await pc.setLocalDescription(enhancedOffer).ConfigureAwait(false);
                    var remoteAnswer = new RTCSessionDescriptionInit
                    {
                        type = RTCSdpType.answer,
                        sdp = endpoint.RawSdp
                    };
                    var setResult = pc.setRemoteDescription(remoteAnswer);
                    if (setResult != SetDescriptionResultEnum.OK)
                    {
                        throw new InvalidOperationException($"Failed to set remote SDP answer: {setResult}.");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Requests an immediate IDR keyframe (Full Intra Refresh) from the remote WebRTC peer via RTCP PLI.
    /// </summary>
    public void RequestKeyFrame()
    {
        RTCPeerConnection peerConnection;
        uint localSsrc;
        uint remoteSsrc;

        lock (_sync)
        {
            if (_disposed || _peerConnection is null || !IsPlaybackPipelineActive)
            {
                return;
            }

            peerConnection = _peerConnection;
            localSsrc = peerConnection.VideoLocalTrack?.Ssrc ?? 0;
            if (localSsrc == 0)
            {
                localSsrc = 12345678u;
            }

            remoteSsrc = peerConnection.VideoRemoteTrack?.Ssrc ?? 0;
            if (remoteSsrc == 0)
            {
                remoteSsrc = _lastVideoSsrc;
            }
        }

        try
        {
            var pli = new RTCPFeedback(localSsrc, remoteSsrc, PSFBFeedbackTypesEnum.PLI);
            peerConnection.SendRtcpFeedback(SDPMediaTypesEnum.video, pli);
        }
        catch
        {
            // Socket may not be ready yet or can close after the state snapshot.
        }
    }

    private void StartKeyFrameRequester()
    {
        _hasReceivedKeyFrame = false;
        _decoderRefreshPending = false;
        _encodedFrameGate.Reset();
        _keyFrameRequestCts?.Cancel();
        _keyFrameRequestCts?.Dispose();
        var cts = new CancellationTokenSource();
        _keyFrameRequestCts = cts;

        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 10 && !cts.IsCancellationRequested && !_hasReceivedKeyFrame; i++)
            {
                RequestKeyFrame();
                try
                {
                    await Task.Delay(300, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });
    }

    private static ReadOnlySpan<byte> AnnexBStartCode3 => [0, 0, 1];

    internal static bool IsKeyFrame(ReadOnlySpan<byte> payload, VideoCodecsEnum codec)
    {
        if (payload.Length == 0)
        {
            return false;
        }

        if (codec is not (VideoCodecsEnum.H264 or VideoCodecsEnum.H265))
        {
            return true;
        }

        var foundStartCode = false;
        var searchOffset = 0;
        while (searchOffset + 3 < payload.Length)
        {
            var relativeIndex = payload.Slice(searchOffset).IndexOf(AnnexBStartCode3);
            if (relativeIndex < 0)
            {
                break;
            }

            foundStartCode = true;
            var nalIndex = searchOffset + relativeIndex + 3;
            if (nalIndex < payload.Length)
            {
                var nalHeader = payload[nalIndex];
                if (IsRecoveryNal(nalHeader, codec))
                {
                    return true;
                }

                if (IsNonRecoveryVclNal(nalHeader, codec))
                {
                    return false;
                }
            }

            searchOffset = nalIndex + 1;
        }

        if (foundStartCode)
        {
            return false;
        }

        var offset = 0;
        while (offset + 4 < payload.Length)
        {
            var nalLength = (payload[offset] << 24) |
                (payload[offset + 1] << 16) |
                (payload[offset + 2] << 8) |
                payload[offset + 3];
            if (nalLength <= 0 || nalLength > payload.Length - offset - 4)
            {
                break;
            }

            var nalHeader = payload[offset + 4];
            if (IsRecoveryNal(nalHeader, codec))
            {
                return true;
            }

            if (IsNonRecoveryVclNal(nalHeader, codec))
            {
                return false;
            }

            offset += 4 + nalLength;
        }

        return IsRecoveryNal(payload[0], codec);
    }

    private static bool IsNonRecoveryVclNal(byte nalHeader, VideoCodecsEnum codec)
    {
        if (codec == VideoCodecsEnum.H265)
        {
            var nalType = (nalHeader >> 1) & 0x3F;
            return nalType <= 15;
        }

        var h264Type = nalHeader & 0x1F;
        return h264Type is >= 1 and <= 4;
    }

    private static bool IsRecoveryNal(byte nalHeader, VideoCodecsEnum codec)
    {
        if (codec == VideoCodecsEnum.H265)
        {
            var nalType = (nalHeader >> 1) & 0x3F;
            return nalType is >= 16 and <= 21;
        }

        return (nalHeader & 0x1F) == 5;
    }

    private static string EnhanceSdpOffer(string sdp)
    {
        var lines = sdp.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        var enhanced = new List<string>(lines.Length + 16);

        foreach (var line in lines)
        {
            enhanced.Add(line);
            if (line.StartsWith("a=rtpmap:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line["a=rtpmap:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1 && int.TryParse(parts[0], out var pt))
                {
                    var codecName = parts[1].Split('/')[0];
                    if (codecName.Equals("H264", StringComparison.OrdinalIgnoreCase) ||
                        codecName.Equals("H265", StringComparison.OrdinalIgnoreCase) ||
                        codecName.Equals("VP8", StringComparison.OrdinalIgnoreCase) ||
                        codecName.Equals("VP9", StringComparison.OrdinalIgnoreCase) ||
                        codecName.Equals("AV1", StringComparison.OrdinalIgnoreCase))
                    {
                        enhanced.Add($"a=rtcp-fb:{pt} nack");
                        enhanced.Add($"a=rtcp-fb:{pt} nack pli");
                        enhanced.Add($"a=rtcp-fb:{pt} ccm fir");
                        enhanced.Add($"a=rtcp-fb:{pt} goog-remb");
                    }
                }
            }
        }

        return string.Join("\r\n", enhanced);
    }

    private async Task CleanupFailedOpenAsync()
    {
        try
        {
            await StopInternalAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Keep the negotiation error as the failure reported by OpenAsync.
        }
    }

    private async Task StopInternalAsync(
        CancellationToken cancellationToken,
        bool preserveReconnectLoop = false)
    {
        Interlocked.Increment(ref _peerConnectionGeneration);
        if (!preserveReconnectLoop)
        {
            CancelReconnectLoop();
        }

        SharedWebRtcSessionLease? sharedLease;
        lock (_sync)
        {
            _playbackActive = false;
            _pendingReconnectRecovery = false;
            sharedLease = _sharedLease;
            _sharedLease = null;
        }

        if (sharedLease is not null)
        {
            sharedLease.Session.DetachConsumer(this);
            await sharedLease.DisposeAsync().ConfigureAwait(false);
        }

        var decodeQueue = Interlocked.Exchange(ref _videoDecodeQueue, null);
        if (decodeQueue is not null) await decodeQueue.DisposeAsync().ConfigureAwait(false);
        if (!preserveReconnectLoop)
        {
            _ = StopRecordingCore();
        }
        StopAudioTransmitCore(releaseOwnedResources: !preserveReconnectLoop);
        _playbackStopwatch.Stop();
        _playbackStopwatch.Reset();
        var keyFrameRequestCts = _keyFrameRequestCts;
        _keyFrameRequestCts = null;
        keyFrameRequestCts?.Cancel();
        keyFrameRequestCts?.Dispose();
        _hasReceivedKeyFrame = false;
        _decoderRefreshPending = false;
        _lossDetector.Reset();
        _encodedFrameGate.Reset();
        _audioDecoder?.Reset();
        await _videoSink.CloseVideoSink().ConfigureAwait(false);

        Go2RtcWebSocketSignaling? wsSignaling;
        RTCPeerConnection? pc;
        Uri? sessionUri;
        lock (_sync)
        {
            wsSignaling = _wsSignaling;
            _wsSignaling = null;
            pc = _peerConnection;
            _peerConnection = null;
            _lastVideoSsrc = 0;
            sessionUri = _sessionResourceUri;
            _sessionResourceUri = null;
            _negotiatedOutboundAudioFormat = null;
            _negotiatedOutboundVideoFormat = null;
            _latestSnapshot = null;
            _pendingSnapshotTcs?.TrySetResult(null);
            _pendingSnapshotTcs = null;
        }

        try
        {
            if (wsSignaling is not null)
            {
                await wsSignaling.DisposeAsync().ConfigureAwait(false);
            }

            if (sessionUri is not null)
            {
                await WebRtcEndpointResolver.TerminateWhepSessionAsync(
                    sessionUri,
                    _webrtcOptions,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (pc is not null)
            {
                try
                {
                    pc.close();
                }
                catch
                {
                    // Ignore errors closing peer connection
                }
            }

            _audioOutput.Reset();
            _framePool.StopAcceptingReturns();
        }
    }

    private void OnAudioFrameReceived(EncodedAudioFrame frame)
    {
        if (_disposed || !IsPlaybackPipelineActive || !_options.Audio.IsEnabled)
        {
            return;
        }

        var format = frame.AudioFormat;
        var encoded = frame.EncodedAudio;
        if (encoded is null || encoded.Length == 0)
        {
            return;
        }

        var activeRecorder = Volatile.Read(ref _recorder);
        if (activeRecorder is not null)
        {
            activeRecorder.TryEnqueueAudioFrame(frame);
        }

        var decodedAudio = false;
        if (format.Codec == AudioCodecsEnum.OPUS && _audioDecoder is not null)
        {
            if (_audioDecoder.TryDecode(encoded, format, out var opusPcm, out var sampleRate, out var channels) &&
                opusPcm.Length > 0)
            {
                decodedAudio = true;
                RecordAudioStreamInfo("opus", sampleRate, channels);
                WebRtcAudioGain.Apply(opusPcm, _options.Audio.GainDecibels);
                _audioOutput.EnsureFormat(sampleRate, channels);
                _audioOutput.WriteSamples(opusPcm);

                var audioSamplesReceived = AudioSamplesReceived;
                if (audioSamplesReceived is not null)
                {
                    PublishAudioSamples(audioSamplesReceived, opusPcm);
                }
            }
        }
        else if (format.Codec == AudioCodecsEnum.PCMA)
        {
            decodedAudio = true;
            var sampleRate = format.ClockRate > 0 ? format.ClockRate : 8000;
            RecordAudioStreamInfo("pcma", sampleRate, 1);
            _audioOutput.EnsureFormat(sampleRate, 1);

            Span<short> pcm = stackalloc short[Math.Min(encoded.Length, 2048)];
            var remaining = encoded.AsSpan();
            while (!remaining.IsEmpty)
            {
                var chunk = Math.Min(remaining.Length, pcm.Length);
                G711Decoder.DecodeAlaw(remaining[..chunk], pcm[..chunk]);
                var pcmSpan = pcm[..chunk];
                WebRtcAudioGain.Apply(pcmSpan, _options.Audio.GainDecibels);
                _audioOutput.WriteSamples(pcmSpan);

                var audioSamplesReceived = AudioSamplesReceived;
                if (audioSamplesReceived is not null)
                {
                    PublishAudioSamples(audioSamplesReceived, pcmSpan.ToArray());
                }

                remaining = remaining[chunk..];
            }
        }
        else if (format.Codec == AudioCodecsEnum.PCMU)
        {
            decodedAudio = true;
            var sampleRate = format.ClockRate > 0 ? format.ClockRate : 8000;
            RecordAudioStreamInfo("pcmu", sampleRate, 1);
            _audioOutput.EnsureFormat(sampleRate, 1);

            Span<short> pcm = stackalloc short[Math.Min(encoded.Length, 2048)];
            var remaining = encoded.AsSpan();
            while (!remaining.IsEmpty)
            {
                var chunk = Math.Min(remaining.Length, pcm.Length);
                G711Decoder.DecodeUlaw(remaining[..chunk], pcm[..chunk]);
                var pcmSpan = pcm[..chunk];
                WebRtcAudioGain.Apply(pcmSpan, _options.Audio.GainDecibels);
                _audioOutput.WriteSamples(pcmSpan);

                var audioSamplesReceived = AudioSamplesReceived;
                if (audioSamplesReceived is not null)
                {
                    PublishAudioSamples(audioSamplesReceived, pcmSpan.ToArray());
                }

                remaining = remaining[chunk..];
            }
        }

        if (decodedAudio)
        {
            MarkMediaFlowActive(isVideo: false);
        }
    }

    private void RecordAudioStreamInfo(string codec, int sampleRate, int channels)
    {
        if (_audioSampleRate == sampleRate &&
            _audioChannels == channels &&
            string.Equals(_audioCodecName, codec, StringComparison.Ordinal))
        {
            return;
        }

        lock (_sync)
        {
            _audioCodecName = codec;
            _audioSampleRate = sampleRate;
            _audioChannels = channels;
        }
    }

    private unsafe WebRtcMediaFrameLease MaybeDownscaleBgraLease(
        WebRtcMediaFrameLease sourceLease,
        int? maxWidth,
        int? maxHeight)
    {
        if ((maxWidth is null && maxHeight is null) ||
            !sourceLease.TryGetCpuBuffer(out var srcBuf) ||
            srcBuf.Buffer == IntPtr.Zero)
        {
            return sourceLease;
        }

        var srcW = sourceLease.Width;
        var srcH = sourceLease.Height;
        var scale = 1d;
        if (maxWidth is > 0 && srcW > maxWidth.Value)
        {
            scale = Math.Min(scale, (double)maxWidth.Value / srcW);
        }

        if (maxHeight is > 0 && srcH > maxHeight.Value)
        {
            scale = Math.Min(scale, (double)maxHeight.Value / srcH);
        }

        if (scale >= 0.999d)
        {
            return sourceLease;
        }

        var dstW = Math.Max(1, (int)Math.Round(srcW * scale));
        var dstH = Math.Max(1, (int)Math.Round(srcH * scale));
        var dstStride = dstW * 4;
        var dstSize = dstStride * dstH;
        var dstBuffer = _framePool.Rent(dstSize);
        var dstLease = new WebRtcMediaFrameLease(dstBuffer, dstSize, _framePool);
        dstLease.ResetBgra(dstW, dstH, dstStride);

        var srcBase = (byte*)srcBuf.Buffer;
        var dstBase = (byte*)dstBuffer;
        var srcStride = srcBuf.Plane0Stride;
        for (var y = 0; y < dstH; y++)
        {
            var srcY = (int)((long)y * srcH / dstH);
            var srcRow = (uint*)(srcBase + srcY * srcStride);
            var dstRow = (uint*)(dstBase + y * dstStride);
            for (var x = 0; x < dstW; x++)
            {
                var srcX = (int)((long)x * srcW / dstW);
                dstRow[x] = srcRow[srcX];
            }
        }

        sourceLease.Dispose();
        return dstLease;
    }

    private void HandlePeerConnectionFailed(long failedGeneration, RTCIceConnectionState iceState)
    {
        MediaReconnectOptions reconnect;
        int attemptNumber;
        TimeSpan delay;
        bool shouldReconnect;
        lock (_sync)
        {
            if (_disposed || _state is MediaPlaybackState.Stopping or MediaPlaybackState.Stopped or MediaPlaybackState.Idle)
            {
                return;
            }

            reconnect = _options.Network.Reconnect;
            var canReconnectEndpoint = _endpointKind is
                WebRtcEndpointKind.Whep or
                WebRtcEndpointKind.Whip or
                WebRtcEndpointKind.Go2RtcWebSocket;
            var nextFailures = _reconnectConsecutiveFailures + 1;
            shouldReconnect = canReconnectEndpoint &&
                              reconnect.IsEnabled &&
                              (reconnect.MaximumAttempts is null || nextFailures <= reconnect.MaximumAttempts.Value);
            if (shouldReconnect)
            {
                _reconnectConsecutiveFailures = nextFailures;
                _reconnectTotalAttempts++;
                attemptNumber = nextFailures;
                var multiplier = Math.Pow(2d, Math.Min(nextFailures - 1, 10));
                var computedMs = reconnect.InitialDelay.TotalMilliseconds * multiplier;
                delay = TimeSpan.FromMilliseconds(Math.Min(computedMs, reconnect.MaximumDelay.TotalMilliseconds));
                _reconnectNextDelay = delay;
            }
            else
            {
                attemptNumber = nextFailures;
                delay = TimeSpan.Zero;
            }
        }

        var message = $"WebRTC peer connection failed (ICE: {iceState}).";
        if (!shouldReconnect)
        {
            ReportError(new MediaPlaybackError(
                "ConnectionFailed",
                message,
                IsRecoverable: false));
            return;
        }

        LogWarning($"WebRTC peer connection failed (attempt {attemptNumber}); reconnecting in {delay.TotalMilliseconds:F0} ms.");
        ReportError(new MediaPlaybackError(
            "ConnectionFailed",
            $"{message} Reconnecting in {delay.TotalSeconds:F1}s...",
            IsRecoverable: true));
        _playbackActive = false;
        SetState(MediaPlaybackState.Reconnecting);
        StartReconnectAttempt(failedGeneration, delay);
    }

    private void StartReconnectAttempt(long failedGeneration, TimeSpan delay)
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _reconnectCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        _ = Task.Run(async () =>
        {
            var token = cts.Token;
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }

                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_disposed || token.IsCancellationRequested ||
                        failedGeneration != Interlocked.Read(ref _peerConnectionGeneration))
                    {
                        return;
                    }

                    MediaSource? source;
                    MediaOpenOptions openOptions;
                    lock (_sync)
                    {
                        source = _source;
                        openOptions = _options;
                    }

                    if (source is null)
                    {
                        return;
                    }

                    await StopInternalAsync(token, preserveReconnectLoop: true).ConfigureAwait(false);
                    await OpenDedicatedSessionCoreAsync(source, openOptions, token).ConfigureAwait(false);
                    _playbackStopwatch.Restart();
                    await _videoSink.StartVideoSink().ConfigureAwait(false);
                    _audioOutput.Resume();
                    _framePool.StartAcceptingReturns();
                    MediaPlaybackState reconnectedState;
                    lock (_sync)
                    {
                        _playbackActive = true;
                        var sendOnlyConnected = !_expectsInboundVideo &&
                                                !_expectsInboundAudio &&
                                                _peerConnection?.connectionState == RTCPeerConnectionState.connected;
                        if (sendOnlyConnected)
                        {
                            _pendingReconnectRecovery = false;
                            _reconnectConsecutiveFailures = 0;
                            _reconnectNextDelay = TimeSpan.Zero;
                            _reconnectRecoveryCount++;
                            reconnectedState = MediaPlaybackState.Playing;
                        }
                        else
                        {
                            _pendingReconnectRecovery = true;
                            reconnectedState = MediaPlaybackState.Buffering;
                        }
                    }

                    SetState(reconnectedState);
                    if (_effectiveVideoDirection != WebRtcMediaDirection.SendOnly)
                    {
                        StartKeyFrameRequester();
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                LogWarning("WebRTC reconnect attempt failed.", ex);
                if (!_disposed && !token.IsCancellationRequested)
                {
                    HandlePeerConnectionFailed(Interlocked.Read(ref _peerConnectionGeneration), RTCIceConnectionState.failed);
                }
            }
        });
    }

    private void CancelReconnectLoop()
    {
        var previous = Interlocked.Exchange(ref _reconnectCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            finally
            {
                previous.Dispose();
            }
        }
    }

    private void LogWarning(string message, Exception? exception = null)
    {
        if (_logger is not null)
        {
            _logger.LogWarning(exception, "{Message}", message);
        }
        else if (exception is not null)
        {
            Trace.TraceWarning("{0}: {1}", message, exception);
        }
        else
        {
            Trace.TraceWarning("{0}", message);
        }
    }

    bool ISharedWebRtcConsumer.SupportsD3D11Texture =>
        Volatile.Read(ref _videoOutput)?.Supports(MediaFrameStorageKind.D3D11Texture, MediaPixelFormat.Unknown) == true;

    bool ISharedWebRtcConsumer.SupportsDmaBuf =>
        Volatile.Read(ref _videoOutput)?.Supports(MediaFrameStorageKind.DmaBuf, MediaPixelFormat.Unknown) == true;

    void ISharedWebRtcConsumer.DeliverSharedFrame(IMediaFrameLease frameLease) =>
        DeliverFrame(frameLease);

    void ISharedWebRtcConsumer.OnSharedStateChanged(MediaPlaybackState state) =>
        SetState(state);

    void ISharedWebRtcConsumer.OnSharedError(MediaPlaybackError error) =>
        ReportError(error);

    void ISharedWebRtcConsumer.OnSharedAudioSamples(ReadOnlyMemory<short> samples)
    {
        var handlers = AudioSamplesReceived;
        if (handlers is not null)
        {
            PublishAudioSamples(handlers, samples);
        }
    }

    internal void SetHardwareTextureOutputAllowed(bool allowed)
    {
        lock (_sync)
        {
            _decoder.CanOutputD3D11Texture = allowed && OperatingSystem.IsWindows();
            if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
            {
                ffmpegDecoder.CanOutputDmaBuf = allowed && OperatingSystem.IsLinux();
            }
        }
    }

    private void OnDecoderOneShotSnapshot(MediaSnapshot snapshot)
    {
        TaskCompletionSource<MediaSnapshot?>? pendingTcs;
        lock (_sync)
        {
            if (_options.Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame)
            {
                _latestSnapshot = snapshot;
            }

            pendingTcs = _pendingSnapshotTcs;
            _pendingSnapshotTcs = null;
        }

        pendingTcs?.TrySetResult(snapshot);
    }

    private void PublishFrameReceived(
        EventHandler<MediaVideoFrame>? handlers,
        MediaVideoFrame frame)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<MediaVideoFrame> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(this, frame);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning(
                    "WebRtcMediaPlayer FrameReceived subscriber failed: {0}",
                    exception);
            }
        }
    }

    private void PublishAudioSamples(
        EventHandler<ReadOnlyMemory<short>> handlers,
        ReadOnlyMemory<short> samples)
    {
        foreach (EventHandler<ReadOnlyMemory<short>> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(this, samples);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning(
                    "WebRtcMediaPlayer AudioSamplesReceived subscriber failed: {0}",
                    exception);
            }
        }
    }

    private void OnDirectSurfaceVideoSizeChanged(int width, int height)
    {
        if (_disposed || width <= 0 || height <= 0)
        {
            return;
        }

        lock (_sync)
        {
            _videoWidth = width;
            _videoHeight = height;
        }
    }

    private void OnDirectSurfaceFrameRendered(int width, int height, VideoCodecsEnum? codec)
    {
        if (_disposed || !IsPlaybackPipelineActive)
        {
            return;
        }

        var nowTicks = Stopwatch.GetTimestamp();
        var prevPresented = Interlocked.Exchange(ref _lastPresentedFrameTimestamp, nowTicks);
        var measuredFps = prevPresented != 0
            ? 1d / Math.Max(0.0001d, RuntimeCompat.Elapsed(prevPresented, nowTicks).TotalSeconds)
            : 0d;

        lock (_sync)
        {
            if (width > 0 && height > 0)
            {
                _videoWidth = width;
                _videoHeight = height;
            }

            if (codec is { } videoCodec)
            {
                _videoCodecName = videoCodec.ToString();
            }

            if (measuredFps is > 0.1d and < 500d)
            {
                _videoFrameRate = _videoFrameRate <= 0d
                    ? measuredFps
                    : (_videoFrameRate * 0.85d) + (measuredFps * 0.15d);
            }
        }

        Interlocked.Increment(ref _frameSequence);
        MarkMediaFlowActive(isVideo: true);
    }

    private void OnPeerConnectionConnected()
    {
        var shouldTransitionSendOnly = false;
        var shouldRequestKeyFrame = false;
        lock (_sync)
        {
            if (_disposed || !_playbackActive)
            {
                return;
            }

            if (!_expectsInboundVideo && !_expectsInboundAudio)
            {
                if (_pendingReconnectRecovery)
                {
                    _pendingReconnectRecovery = false;
                    _reconnectConsecutiveFailures = 0;
                    _reconnectNextDelay = TimeSpan.Zero;
                    _reconnectRecoveryCount++;
                }

                if (_state == MediaPlaybackState.Buffering)
                {
                    shouldTransitionSendOnly = true;
                }
            }
            else if (_effectiveVideoDirection != WebRtcMediaDirection.SendOnly && !_hasReceivedKeyFrame)
            {
                shouldRequestKeyFrame = true;
            }
        }

        if (shouldTransitionSendOnly)
        {
            SetState(MediaPlaybackState.Playing);
        }
        else if (shouldRequestKeyFrame)
        {
            StartKeyFrameRequester();
        }
    }

    private void MarkMediaFlowActive(bool isVideo)
    {
        var shouldTransitionToPlaying = false;
        lock (_sync)
        {
            if (_disposed || !_playbackActive)
            {
                return;
            }

            if (!isVideo && _expectsInboundVideo)
            {
                return;
            }

            if (_pendingReconnectRecovery)
            {
                _pendingReconnectRecovery = false;
                _reconnectConsecutiveFailures = 0;
                _reconnectNextDelay = TimeSpan.Zero;
                _reconnectRecoveryCount++;
            }

            if (_state == MediaPlaybackState.Buffering)
            {
                shouldTransitionToPlaying = true;
            }
        }

        if (shouldTransitionToPlaying)
        {
            SetState(MediaPlaybackState.Playing);
        }
    }

    private void SetState(MediaPlaybackState newState)
    {
        MediaPlaybackState oldState;
        lock (_sync)
        {
            oldState = _state;
            if (oldState == newState)
            {
                return;
            }

            _state = newState;
        }

        var handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        var args = new MediaPlaybackStateChangedEventArgs(oldState, newState);
        foreach (EventHandler<MediaPlaybackStateChangedEventArgs> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(this, args);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning(
                    "WebRtcMediaPlayer StateChanged subscriber failed: {0}",
                    exception);
            }
        }
    }

    private void ReportError(MediaPlaybackError error)
    {
        lock (_sync)
        {
            _lastError = error.Message;
            if (!error.IsRecoverable)
            {
                _playbackActive = false;
            }
        }

        if (!error.IsRecoverable)
        {
            SetState(MediaPlaybackState.Faulted);
        }

        var handlers = Error;
        if (handlers is null)
        {
            return;
        }

        var args = new MediaPlaybackErrorEventArgs(error);
        foreach (EventHandler<MediaPlaybackErrorEventArgs> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(this, args);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning(
                    "WebRtcMediaPlayer Error subscriber failed: {0}",
                    exception);
            }
        }
    }
}

internal sealed class WebRtcEncodedFrameGate
{
    private const int MaximumTrackedDamagedFrames = 32;

    private readonly object _sync = new();
    private readonly Dictionary<uint, LinkedListNode<uint>> _damagedTimestamps = [];
    private readonly LinkedList<uint> _damageOrder = [];
    private WebRtcEncodedFrame? _pendingFrame;

    public void Queue(WebRtcEncodedFrame frame)
    {
        lock (_sync)
        {
            _pendingFrame = frame;
        }
    }

    public WebRtcEncodedFrame? CompletePacket(uint timestamp, bool isMarker, bool packetLossDetected)
    {
        lock (_sync)
        {
            if (packetLossDetected)
            {
                if (!_damagedTimestamps.ContainsKey(timestamp))
                {
                    var node = _damageOrder.AddLast(timestamp);
                    _damagedTimestamps.Add(timestamp, node);
                }

                TrimDamagedTimestamps();
            }

            if (!isMarker)
            {
                return null;
            }

            var isDamaged = _damagedTimestamps.Remove(timestamp, out var damageNode);
            if (damageNode is not null)
            {
                _damageOrder.Remove(damageNode);
            }

            if (_pendingFrame is not { } frame || frame.Timestamp != timestamp)
            {
                return null;
            }

            _pendingFrame = null;
            return isDamaged ? null : frame;
        }
    }

    private void TrimDamagedTimestamps()
    {
        while (_damagedTimestamps.Count > MaximumTrackedDamagedFrames)
        {
            var node = _damageOrder.First;
            if (node is null)
            {
                return;
            }

            if (_pendingFrame is { } pendingFrame && node.Value == pendingFrame.Timestamp)
            {
                node = node.Next;
                if (node is null)
                {
                    return;
                }
            }

            _damageOrder.Remove(node);
            _damagedTimestamps.Remove(node.Value);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _pendingFrame = null;
            _damagedTimestamps.Clear();
            _damageOrder.Clear();
        }
    }
}

internal readonly record struct WebRtcEncodedFrame(
    IPEndPoint Endpoint,
    uint Timestamp,
    byte[] Payload,
    VideoFormat Format);
