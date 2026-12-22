using System.Net.Http;
using Microsoft.Extensions.Logging;
using SIPSorcery.Net;

namespace FrameFlux.WebRtc;

/// <summary>
/// Configuration options for WebRTC media playback.
/// </summary>
public sealed class WebRtcPlayerOptions
{
    /// <summary>
    /// List of STUN/TURN ICE servers to use for WebRTC peer connections.
    /// Default includes public Google STUN server.
    /// </summary>
    public List<RTCIceServer> IceServers { get; init; } =
    [
        new RTCIceServer { urls = "stun:stun.l.google.com:19302" }
    ];

    /// <summary>
    /// HTTP client to use for WHEP / WHIP signaling requests. If null, a default client is used.
    /// </summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>
    /// Optional authorization header or Bearer token for WHEP / WHIP requests.
    /// </summary>
    public string? AuthToken { get; init; }

    /// <summary>
    /// Additional custom HTTP headers to attach to WHEP requests.
    /// </summary>
    public Dictionary<string, string> CustomHeaders { get; init; } = [];

    /// <summary>
    /// Timeout for WHEP/WHIP signaling exchange. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan SignalingTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum time to wait for out-of-order video RTP packets before treating a sequence gap as packet loss.
    /// Set to <see cref="TimeSpan.Zero"/> to disable reordering. Defaults to 80 milliseconds.
    /// </summary>
    public TimeSpan VideoRtpReorderTimeout { get; init; } = TimeSpan.FromMilliseconds(80);

    /// <summary>Maximum compressed video frames waiting for decode. Defaults to 64 to absorb network bursts.</summary>
    public int MaxPendingVideoFrames { get; init; } = 64;

    /// <summary>Maximum bytes of compressed video waiting for decode. Defaults to 16 MiB.</summary>
    public int MaxPendingVideoBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>
    /// Maximum time a compressed frame may wait for decode before key-frame recovery.
    /// This limits backlog, rather than adding a startup delay. Defaults to two seconds.
    /// </summary>
    public TimeSpan MaxPendingVideoAge { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Optional custom video decoder instance.
    /// </summary>
    public IWebRtcVideoDecoder? VideoDecoder { get; init; }

    /// <summary>
    /// Optional custom audio decoder instance (for example Opus).
    /// </summary>
    public IWebRtcAudioDecoder? AudioDecoder { get; init; }

    /// <summary>
    /// Optional custom audio output instance.
    /// </summary>
    public IWebRtcAudioOutput? AudioOutput { get; init; }

    /// <summary>
    /// Controls WebRTC audio track direction. Defaults to <see cref="WebRtcMediaDirection.ReceiveOnly"/>
    /// so receive-only playback allocates zero capture or encoding resources.
    /// Set to <see cref="WebRtcMediaDirection.SendReceive"/> for bidirectional intercom / push-to-talk,
    /// or <see cref="WebRtcMediaDirection.SendOnly"/> for WHIP audio publishing.
    /// </summary>
    public WebRtcMediaDirection AudioDirection { get; init; } = WebRtcMediaDirection.ReceiveOnly;

    /// <summary>
    /// Controls WebRTC video track direction. Defaults to <see cref="WebRtcMediaDirection.ReceiveOnly"/>.
    /// Automatically uses <see cref="WebRtcMediaDirection.SendOnly"/> for WHIP endpoints when left at default.
    /// </summary>
    public WebRtcMediaDirection VideoDirection { get; init; } = WebRtcMediaDirection.ReceiveOnly;

    /// <summary>
    /// Optional custom outbound audio encoder (defaults lazily to FFmpeg Opus / built-in G.711 when sending audio).
    /// </summary>
    public IWebRtcAudioEncoder? AudioEncoder { get; init; }

    /// <summary>
    /// Optional custom microphone / PCM audio input source used when <c>StartAudioTransmitAsync</c> is active.
    /// </summary>
    public IWebRtcAudioInput? AudioInput { get; init; }

    /// <summary>
    /// Optional microphone device ID or name substring when using the default platform audio input.
    /// </summary>
    public string? AudioInputDeviceId { get; init; }

    /// <summary>
    /// Target bitrate in bits per second for Opus outbound audio encoding. Defaults to 64000.
    /// </summary>
    public int OutboundAudioBitrate { get; init; } = 64000;

    /// <summary>
    /// Optional logger factory for WebRTC diagnostics and lifecycle warnings.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// Maximum buffer count for the unmanaged frame pool. Defaults to 8.
    /// </summary>
    public int MaxPoolBufferCount { get; init; } = WebRtcFrameBufferPool.DefaultMaximumBufferCount;

    /// <summary>
    /// Maximum retained bytes for the unmanaged frame pool. Defaults to 64 MB.
    /// </summary>
    public long MaxPoolRetainedBytes { get; init; } = WebRtcFrameBufferPool.DefaultMaximumRetainedBytes;
}
