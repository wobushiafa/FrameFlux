using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// WebRTC media player implementing FrameFlux's <see cref="IMediaPlayer"/> contract.
/// Uses SIPSorcery for WebRTC networking (ICE, DTLS-SRTP, RTP, SDP) and connects directly
/// to FrameFlux's presentation and rendering pipeline.
/// </summary>
public sealed class WebRtcMediaPlayer : IMediaPlayer
{
    private readonly object _sync = new();
    private readonly object _disposeSync = new();
    private Task? _disposeTask;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly WebRtcPlayerOptions _webrtcOptions;
    private readonly WebRtcFrameBufferPool _framePool;
    private readonly WebRtcVideoSink _videoSink;
    private readonly WebRtcEncodedFrameGate _encodedFrameGate = new();
    private WebRtcVideoDecodeQueue? _videoDecodeQueue;

    private RTCPeerConnection? _peerConnection;
    private Uri? _sessionResourceUri;
    private MediaSource? _source;
    private MediaOpenOptions _options = new();
    private MediaPlaybackState _state = MediaPlaybackState.Idle;
    private IMediaVideoOutput? _videoOutput;
    private EventHandler<MediaVideoFrame>? _frameReceived;
    private MediaSnapshot? _latestSnapshot;
    private TaskCompletionSource<MediaSnapshot?>? _pendingSnapshotTcs;
    private string? _lastError;
    private double _decodeMilliseconds;

    private readonly Stopwatch _playbackStopwatch = new();
    private double _volume = 1d;
    private bool _isMuted;
    private double _playbackRate = 1d;
    private readonly IWebRtcVideoDecoder _decoder;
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
    private bool _disposed;

    /// <summary>
    /// Event raised when decoded 16-bit PCM audio samples are received.
    /// </summary>
    public event EventHandler<ReadOnlyMemory<short>>? AudioSamplesReceived;

    public WebRtcMediaPlayer(WebRtcPlayerOptions? options = null)
    {
        _webrtcOptions = options ?? new WebRtcPlayerOptions();
#if ANDROID
        _decoder = _webrtcOptions.VideoDecoder ?? new AndroidWebRtcVideoDecoder();
#else
        _decoder = _webrtcOptions.VideoDecoder
            ?? (FfmpegWebRtcVideoDecoder.IsSupported ? new FfmpegWebRtcVideoDecoder() : new DefaultWebRtcVideoDecoder());
#endif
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
                    peerConnection = !_disposed && _state == MediaPlaybackState.Playing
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
    }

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
        CanCaptureSnapshots: true);

    public MediaDiagnostics Diagnostics
    {
        get
        {
            lock (_sync)
            {
                var pcState = _peerConnection?.connectionState.ToString() ?? "None";
                var iceState = _peerConnection?.iceConnectionState.ToString() ?? "None";
                var hwActive = _decoder.IsHardwareAccelerated;
#if ANDROID
                var modeDesc = _decoder is AndroidWebRtcVideoDecoder androidDecoder
                    ? androidDecoder.DecoderDescription
                    : hwActive ? "D3D11VA (GPU)" : "FFmpeg CPU (SIMD)";
#else
                var modeDesc = hwActive ? "D3D11VA (GPU)" : "FFmpeg CPU (SIMD)";
#endif
                var sharingNote = _options.SessionSharing == MediaSessionSharingMode.Shared
                    ? ", Sharing: Dedicated (WebRTC sessions are not pooled)"
                    : string.Empty;
                return new MediaDiagnostics(
                    IsHardwareVideoDecodingActive: hwActive,
                    VideoDecoderDiagnostics: $"WebRTC [{modeDesc}, Policy: {_decoder.DecodingPolicy}{sharingNote}] (PC: {pcState}, ICE: {iceState})",
                    ReadMilliseconds: 0,
                    DecodeMilliseconds: _decodeMilliseconds,
                    PerformanceSampleCount: (int)Volatile.Read(ref _frameSequence),
                    LastError: _lastError)
                {
                    Audio = _audioOutput is IMediaAudioOutput audioOutput
                        ? audioOutput.Diagnostics
                        : MediaAudioDiagnostics.Empty
                };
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
                return _peerConnection;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether hardware video decoding is actively in use.
    /// </summary>
    public bool IsHardwareAccelerated => _decoder.IsHardwareAccelerated;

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
        var wantsD3D11 = output?.PreferredFrameStorage == MediaFrameStorageKind.D3D11Texture
            || (output?.Supports(MediaFrameStorageKind.D3D11Texture, MediaPixelFormat.Unknown) ?? false);
        _decoder.CanOutputD3D11Texture = wantsD3D11;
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
                _decoder.DecodingPolicy = _options.Video.DecodingPolicy;
                UpdateDecoderOutputPreferences();
            }

            if (_options.SessionSharing == MediaSessionSharingMode.Shared)
            {
                Trace.TraceWarning(
                    "WebRtcMediaPlayer does not pool shared peer connections; continuing with a dedicated WebRTC session.");
            }

            if (_options.Video.DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired &&
                (_decoder is DefaultWebRtcVideoDecoder ||
                 _decoder is FfmpegWebRtcVideoDecoder && !OperatingSystem.IsWindows()))
            {
                throw new NotSupportedException("WebRTC hardware decoding is unavailable on this platform.");
            }

#if ANDROID
            if (_options.Video.DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired &&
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

            SetState(MediaPlaybackState.Opening);

            var resolvedEndpoint = WebRtcEndpointResolver.Resolve(source, _webrtcOptions);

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

            // Configure video receive track
            var videoTrack = new MediaStreamTrack(
                _videoSink.GetVideoSinkFormats(),
                MediaStreamStatusEnum.RecvOnly);
            pc.addTrack(videoTrack);
            if (_webrtcOptions.VideoRtpReorderTimeout > TimeSpan.Zero)
            {
                pc.VideoStream?.AddBuffer(_webrtcOptions.VideoRtpReorderTimeout);
            }

            // Configure audio receive track if audio enabled
            if (_options.Audio.IsEnabled)
            {
                var audioTrack = new MediaStreamTrack(
                    new List<AudioFormat>
                    {
                        new(AudioCodecsEnum.PCMA, 8),
                        new(AudioCodecsEnum.PCMU, 0)
                    },
                    MediaStreamStatusEnum.RecvOnly);
                pc.addTrack(audioTrack);
            }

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

                // SIPSorcery can report peer "failed" for a transient ICE
                // disconnect during DTLS negotiation, then recover on the next
                // consent check. Faulting here would disable decode permanently.
                if (state == RTCPeerConnectionState.failed &&
                    pc.iceConnectionState != RTCIceConnectionState.disconnected)
                {
                    ReportError(new MediaPlaybackError(
                        "ConnectionFailed",
                        $"WebRTC peer connection failed (ICE: {pc.iceConnectionState}).",
                        IsRecoverable: false));
                }
            };

            // Negotiate SDP
            await NegotiateSdpAsync(pc, resolvedEndpoint, cancellationToken).ConfigureAwait(false);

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

    public async ValueTask PlayAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_state != MediaPlaybackState.Ready && _state != MediaPlaybackState.Paused)
            {
                if (_state == MediaPlaybackState.Playing)
                {
                    return;
                }

                throw new InvalidOperationException($"Cannot play in state '{_state}'. Call OpenAsync first.");
            }

            _playbackStopwatch.Restart();
            await _videoSink.StartVideoSink().ConfigureAwait(false);
            _audioOutput.Resume();
            _framePool.StartAcceptingReturns();
            SetState(MediaPlaybackState.Playing);
            StartKeyFrameRequester();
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
        Task<MediaSnapshot?>? waitTask = null;
        lock (_sync)
        {
            if (_latestSnapshot is { } cached)
            {
                return cached with { Data = cached.Data.ToArray() };
            }

            if (_disposed || _state != MediaPlaybackState.Playing)
            {
                return null;
            }

            _pendingSnapshotTcs ??= new TaskCompletionSource<MediaSnapshot?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _pendingSnapshotTcs.Task;
        }

        if (_decoder is FfmpegWebRtcVideoDecoder ffmpegDecoder)
        {
            ffmpegDecoder.RequestSingleSnapshot();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            var captured = await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return captured is null ? null : captured with { Data = captured.Data.ToArray() };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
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
            await StopInternalAsync(CancellationToken.None).ConfigureAwait(false);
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

        if (_disposed || _state != MediaPlaybackState.Playing)
        {
            frameLease.Dispose();
            return;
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
        if (output is null)
        {
            frameLease.Dispose();
            return;
        }

        // Case 1: D3D11 hardware texture frame
        if (frameLease.StorageKind == MediaFrameStorageKind.D3D11Texture)
        {
            if (!output.Supports(MediaFrameStorageKind.D3D11Texture, frameLease.PixelFormat))
            {
                frameLease.Dispose();
                _decoder.CanOutputD3D11Texture = false;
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
                _decoder.CanOutputD3D11Texture = false;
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

            if (!output.TryPresent(bgraLease))
            {
                bgraLease.Dispose();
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
        if (_disposed || _state != MediaPlaybackState.Playing || rawImage.Sample == IntPtr.Zero)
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
        if (_disposed || _state != MediaPlaybackState.Playing || sample.Length == 0)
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
        if (_disposed || _state != MediaPlaybackState.Playing)
        {
            return;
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
                if (decoded && decodedFrame is not null)
                {
                    var elapsedMs = RuntimeCompat.Elapsed(decodeStart).TotalMilliseconds;
                    lock (_sync)
                    {
                        _decodeMilliseconds = _decodeMilliseconds <= 0d
                            ? elapsedMs
                            : (_decodeMilliseconds * 0.8d) + (elapsedMs * 0.2d);
                    }

                    DeliverFrame(decodedFrame);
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
        using var negotiationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        negotiationCts.CancelAfter(_webrtcOptions.SignalingTimeout);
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
            if (_disposed || _peerConnection is null || _state != MediaPlaybackState.Playing)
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

    private async Task StopInternalAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _peerConnectionGeneration);
        var decodeQueue = Interlocked.Exchange(ref _videoDecodeQueue, null);
        if (decodeQueue is not null) await decodeQueue.DisposeAsync().ConfigureAwait(false);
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
        if (_disposed || _state != MediaPlaybackState.Playing || !_options.Audio.IsEnabled)
        {
            return;
        }

        var format = frame.AudioFormat;
        var encoded = frame.EncodedAudio;
        if (encoded is null || encoded.Length == 0)
        {
            return;
        }

        if (format.Codec == AudioCodecsEnum.PCMA)
        {
            var sampleRate = format.ClockRate > 0 ? format.ClockRate : 8000;
            _audioOutput.EnsureFormat(sampleRate, 1);

            Span<short> pcm = stackalloc short[Math.Min(encoded.Length, 2048)];
            var remaining = encoded.AsSpan();
            while (!remaining.IsEmpty)
            {
                var chunk = Math.Min(remaining.Length, pcm.Length);
                G711Decoder.DecodeAlaw(remaining[..chunk], pcm[..chunk]);
                var pcmSpan = pcm[..chunk];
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
            var sampleRate = format.ClockRate > 0 ? format.ClockRate : 8000;
            _audioOutput.EnsureFormat(sampleRate, 1);

            Span<short> pcm = stackalloc short[Math.Min(encoded.Length, 2048)];
            var remaining = encoded.AsSpan();
            while (!remaining.IsEmpty)
            {
                var chunk = Math.Min(remaining.Length, pcm.Length);
                G711Decoder.DecodeUlaw(remaining[..chunk], pcm[..chunk]);
                var pcmSpan = pcm[..chunk];
                _audioOutput.WriteSamples(pcmSpan);

                var audioSamplesReceived = AudioSamplesReceived;
                if (audioSamplesReceived is not null)
                {
                    PublishAudioSamples(audioSamplesReceived, pcmSpan.ToArray());
                }

                remaining = remaining[chunk..];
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
